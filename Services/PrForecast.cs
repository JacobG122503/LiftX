using LiftX.Models;

namespace LiftX.Services;

/// <summary>A spot on the forecast chart: days from today, and est. 1RM (or reps for bodyweight).</summary>
public sealed record ForecastPoint(double Day, double Value);

/// <summary>Where a lift is heading: the expected best set that day, and the range a bad or good day would land in.</summary>
public sealed record ForecastBand(double Day, double Mid, double Low, double High);

/// <summary>When the next PR on a lift should land.</summary>
/// <param name="Bar">The number to beat (est. 1RM, or reps for bodyweight).</param>
/// <param name="Target">A set that would beat it.</param>
/// <param name="Sessions">Sessions from now until it's more likely than not (1 = next time).</param>
/// <param name="Early">1 in 5 chance it's fallen by now.</param>
/// <param name="Likely">Better than even chance it's fallen by now.</param>
/// <param name="Late">4 in 5 chance it's fallen by now; null = further out than the forecast goes.</param>
public sealed record PrForecastItem(string Exercise, ExerciseType Type, string Best, double Bar, string Target, int Sessions,
    DateTime Early, DateTime Likely, DateTime? Late, List<ForecastPoint> Past, List<ForecastBand> Ahead);

/// <summary>
/// Close PRs asks "could you beat it next time?". This asks "when will it fall?". For each lift you're doing now:
/// 1. Fit a line through the last few months of sessions: your level, your pace, and how much you bounce around it.
///    Thin or jumpy data leans the pace toward flat, so three good days don't promise the moon.
/// 2. Step forward one session at a time at your usual gap. Each session has some chance of beating the PR
///    (counted in whole reps, since you can't do half of one).
/// 3. Add those chances up until a PR is more likely than not: that's the date. The 20% and 80% points are the range.
/// It does that for a spread of "maybe you're a bit stronger / weaker / faster / slower than it looks" and averages,
/// so a lift with little data gets an honestly wide range.
/// Tuned on simulated lifters so that about half of PRs land by the likely date and about 80% by the late one.
/// </summary>
public static class PrForecast
{
    public const int Horizon = 120;        // days; past this it's a guess, not a forecast
    private const int PaceDays = 180;      // history the longer-run pace is fit on
    private const int PaceSessions = 24;   // ...and at most this many of them

    // 5-point Gauss–Hermite: a normal spread boiled down to five weighted cases
    private static readonly (double Z, double W)[] Spread =
        { (-2.857, 0.01126), (-1.3556, 0.22208), (0, 0.53333), (1.3556, 0.22208), (2.857, 0.01126) };

    /// <summary>Forecasts for every lift on pace for a PR (soonest first), and the names of current lifts too far out to call.</summary>
    public static (List<PrForecastItem> OnPace, List<string> TooFar) Build(StatsSnapshot stats, IReadOnlyDictionary<string, PrTarget> odds, DateTime today)
    {
        var items = new List<PrForecastItem>();
        var tooFar = new List<string>();
        foreach (var t in odds.Values)
        {
            var item = One(stats.Summaries[t.Exercise], t, today.Date);
            if (item != null) items.Add(item); else tooFar.Add(t.Exercise);
        }
        return (items.OrderBy(i => i.Likely).ThenBy(i => i.Early).ThenBy(i => i.Exercise).ToList(), tooFar.OrderBy(n => n).ToList());
    }

    private static PrForecastItem? One(List<ExerciseSummary> all, PrTarget t, DateTime today)
    {
        bool reps = t.Type == ExerciseType.Reps;
        Func<ExerciseSummary, double> value = reps ? s => s.MaxReps : s => s.MaxEstimated1RM;
        var ses = all.Where(s => s.Date <= today && value(s) > 0).ToList();
        double best = ses.Max(value), bar = best + (reps ? 0.5 : 0.05);

        // Recent form (the Close PRs model): used on its own until there are enough sessions for a longer line
        var recent = PrOdds.Recent(ses, today);
        var m = PrOdds.Model(recent, value, best, floorShare: reps ? 0.08 : 0.025, floorAbs: reps ? 1 : 0);

        // Longer-run form over the last few months: pace per session, how sure the data is about it, and the usual bounce
        var hist = ses.Where(s => s.Date >= today.AddDays(-PaceDays)).TakeLast(PaceSessions).ToList();
        var xs = Enumerable.Range(0, hist.Count).Select(i => (double)i).ToArray();
        var ys = hist.Select(value).ToArray();
        var (intercept, slope) = PrOdds.Fit(xs, ys);
        double mx = xs.Average(), sxx = xs.Sum(x => (x - mx) * (x - mx));
        double sd = m.Sd;
        if (hist.Count >= 6)
        {
            double spread = Math.Sqrt(ys.Select((y, i) => Math.Pow(y - (intercept + slope * xs[i]), 2)).Sum() / (hist.Count - 2));
            sd = Math.Clamp(spread, Math.Max(reps ? 0.7 : 0, best * 0.015), Math.Max(m.Sd, best * 0.08));
        }
        double cap = best * 0.01;
        double pace = Math.Clamp(slope, -cap / 2, cap);
        double paceSe = sd / Math.Sqrt(Math.Max(1, sxx));
        // Little or jumpy data: lean toward "about flat", which is what most lifts do from one session to the next
        double prior = best * 0.003, trust = prior * prior / (prior * prior + paceSe * paceSe);
        pace *= trust;
        paceSe *= Math.Sqrt(trust);
        double levelSe = sd / Math.Sqrt(Math.Min(4, hist.Count));

        // Expected best set next session
        double next = hist.Count >= 6 ? intercept + slope * hist.Count : m.Predict(1);

        // You can't do half a rep: the number to clear is the easiest whole-rep set that beats the PR, not a hair over it
        if (!reps)
        {
            var weights = recent.TakeLast(3).Select(s => s.BestSet1RMWeight).Append(recent[^1].MaxWeight).Where(w => w > 0).Distinct();
            bar = Math.Max(bar, weights.Min(w => ExerciseInfo.Est1RM(w, PrBar.RepsToBeat(best, w)) - w / 60));
        }

        // Your real gap between sessions decides the dates
        var gaps = hist.Zip(hist.Skip(1), (a, b) => (b.Date - a.Date).TotalDays).OrderBy(g => g).ToList();
        double gap = gaps.Count == 0 ? 7 : Math.Clamp(gaps[gaps.Count / 2], 1, 30);
        double firstDay = Math.Max(ses[^1].Date.Date == today ? 1 : 0, (ses[^1].Date.Date - today).TotalDays + gap);
        double DayOf(int k) => firstDay + (k - 1) * gap;
        int count = Math.Max(1, (int)Math.Floor((Horizon - firstDay) / gap) + 1);

        // Chance the PR has fallen by each session
        var fallen = new double[count];
        foreach (var (zl, wl) in Spread)
            foreach (var (zp, wp) in Spread)
            {
                double standing = 1;
                for (int k = 0; k < count; k++)
                {
                    double expect = next + pace * k + zl * levelSe + zp * paceSe * k;
                    standing *= PrOdds.Phi((bar - expect) / sd);
                    fallen[k] += wl * wp * (1 - standing);
                }
            }

        int At(double chance) => Array.FindIndex(fallen, f => f >= chance);
        int likely = At(0.5);
        if (likely < 0) return null;
        int early = At(0.2), late = At(0.8);
        DateTime DateOf(int k) => today.AddDays(Math.Round(DayOf(k + 1)));

        // Chart: about as much history as forecast, and enough road after the PR to see where it's going
        double endDay = Math.Clamp(DayOf(likely + 1) * 1.35, 28, Horizon);
        double startDay = -Math.Clamp(endDay * 1.2, 45, Horizon);
        var past = ses.Select(s => new ForecastPoint((s.Date.Date - today).TotalDays, value(s))).Where(p => p.Day >= startDay).ToList();
        if (past.Count < 3) past = ses.TakeLast(3).Select(s => new ForecastPoint((s.Date.Date - today).TotalDays, value(s))).ToList();
        var ahead = new List<ForecastBand>();
        for (int k = 0; k < count && (k <= likely || DayOf(k + 1) <= endDay); k++)
        {
            double mid = next + pace * k;
            double swing = Math.Sqrt(sd * sd + levelSe * levelSe + Math.Pow(paceSe * k, 2));
            ahead.Add(new ForecastBand(DayOf(k + 1), mid, mid - swing, mid + swing));
        }

        return new PrForecastItem(t.Exercise, t.Type, t.Best, best, t.First, likely + 1,
            DateOf(early), DateOf(likely), late < 0 ? null : DateOf(late), past, ahead);
    }
}
