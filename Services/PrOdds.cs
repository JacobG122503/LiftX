using LiftX.Models;

namespace LiftX.Services;

/// <summary>A PR you're likely to beat soon: the odds and the set that would do it.</summary>
/// <param name="Chance">Chance of beating the PR next session (0–1).</param>
/// <param name="Closeness">Where your recent form is vs the PR (1 = level with it).</param>
/// <param name="Recent">Your last few best sets, oldest first.</param>
public sealed record PrTarget(string Exercise, ExerciseType Type, string Best, DateTime? LastPr, double Chance, double Closeness,
    string Recent, string First, string? Second);

/// <summary>
/// Works out which PRs you can actually beat soon. For each lift you're doing now:
/// 1. Fit a line through your last ~6 sessions (by date) to get your current level and which way it's moving.
/// 2. Measure how much your sessions bounce around that line (everyone has good and bad days).
/// 3. Project your next session and turn "level + momentum vs. the PR, given your bounce" into a chance (normal curve).
/// 4. Pick the set that beats the PR at weights and reps you really use, closest to what your recent sets say you can do.
/// Uses the same PR rule as the gold sets (<see cref="PrBar"/>): est. 1RM for weights, more reps for bodyweight.
/// </summary>
public static class PrOdds
{
    private const int Window = 6;          // sessions the trend is fit on
    private const int MaxDaysBack = 120;   // ...as long as they're this recent
    private const int CurrentDays = 30;    // last done within this many days = "doing it now"

    public static Dictionary<string, PrTarget> Find(StatsSnapshot stats, IReadOnlyDictionary<string, DateTime> lastPr, DateTime end)
    {
        var result = new Dictionary<string, PrTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in stats.ExerciseNames)
        {
            var type = stats.Types[name];
            var ses = stats.Summaries[name].Where(s => s.Date <= end).ToList();
            DateTime? lp = lastPr.TryGetValue(name, out var d) ? d : null;
            var t = type switch
            {
                ExerciseType.Weight => Weight(name, ses, end, lp),
                ExerciseType.Reps => Reps(name, ses, end, lp),
                _ => null
            };
            if (t != null) result[name] = t;
        }
        return result;
    }

    /// <summary>The ones worth showing: a real shot soon, best odds first.</summary>
    public static IEnumerable<PrTarget> Shortlist(Dictionary<string, PrTarget> all, int take) => all.Values
        .Where(t => t.Chance >= 0.15 || (t.Closeness >= 0.97 && t.Chance >= 0.05))
        .OrderByDescending(t => t.Chance).ThenByDescending(t => t.Closeness)
        .Take(take);

    // ── Weighted lifts (est. 1RM) ────────────────────────────────────────

    private static PrTarget? Weight(string name, List<ExerciseSummary> all, DateTime end, DateTime? lastPr)
    {
        var ses = all.Where(s => s.MaxEstimated1RM > 0 && s.BestSet1RMWeight > 0).ToList();
        if (ses.Count < 3 || ses[^1].Date < end.AddDays(-CurrentDays)) return null;

        // The PR, by the same running-best rule as the gold sets
        double best = 0; int prIdx = 0;
        for (int i = 0; i < ses.Count; i++)
            if (ses[i].MaxEstimated1RM > best + 0.05) { best = ses[i].MaxEstimated1RM; prIdx = i; }
        var prS = ses[prIdx];

        var recent = Recent(ses, end);
        if (recent.Count < 2) return null;
        var m = Model(recent, s => s.MaxEstimated1RM, best, floorShare: 0.025, floorAbs: 0);
        double bar = best + 0.05;
        double chance = Chance(m, bar, 1);

        // Sets that beat it, at weights you actually use, in your usual rep range
        var last3 = recent.TakeLast(3).ToList();
        var workReps = last3.SelectMany(s => s.Sets.Where(x => StatsEngine.IsWorkingSet(x, s.MaxWeight)).Select(x => x.Reps)).ToList();
        if (workReps.Count == 0) workReps = last3.Select(s => s.BestSet1RMReps).ToList();
        int repLo = Math.Max(1, workReps.Min() - 2), repHi = Math.Min(20, workReps.Max() + 3);
        double topNow = recent[^1].MaxWeight;
        var weights = new[]
        {
            topNow, PrBar.NextStep(topNow), prS.BestSet1RMWeight,
            last3.SelectMany(s => s.Sets).Where(x => x.Weight > 0).GroupBy(x => x.Weight).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
        }.Where(w => w > 0).Distinct();
        double pred = m.Predict(1);
        var options = weights
            .Select(w => (W: w, Need: PrBar.RepsToBeat(best, w), Can: 30 * (pred / w - 1)))
            .Where(o => o.Need >= repLo && o.Need <= repHi)
            .OrderBy(o => o.Need - o.Can).ThenBy(o => Math.Abs(o.W - topNow))
            .ToList();
        string first, second;
        if (options.Count > 0)
        {
            first = $"{ExerciseInfo.Num(options[0].W)} × {options[0].Need}";
            second = options.Count > 1 ? $"{ExerciseInfo.Num(options[1].W)} × {options[1].Need}" : "";
        }
        else
        {
            var need = PrBar.RepsToBeat(best, prS.BestSet1RMWeight);
            first = $"{ExerciseInfo.Num(prS.BestSet1RMWeight)} × {need}";
            second = "";
        }

        return new PrTarget(name, ExerciseType.Weight, $"{ExerciseInfo.Num(prS.BestSet1RMWeight)} × {prS.BestSet1RMReps}", lastPr,
            chance, Math.Min(1.1, pred / best),
            string.Join(" · ", recent.TakeLast(3).Select(s => $"{ExerciseInfo.Num(s.BestSet1RMWeight)}×{s.BestSet1RMReps}")),
            first, second == "" ? null : second);
    }

    // ── Bodyweight (most reps in a set) ──────────────────────────────────

    private static PrTarget? Reps(string name, List<ExerciseSummary> all, DateTime end, DateTime? lastPr)
    {
        var ses = all.Where(s => s.MaxReps > 0).ToList();
        if (ses.Count < 3 || ses[^1].Date < end.AddDays(-CurrentDays)) return null;
        int best = ses.Max(s => s.MaxReps);
        int prIdx = ses.FindLastIndex(s => s.MaxReps == best);
        var recent = Recent(ses, end);
        if (recent.Count < 2) return null;
        var m = Model(recent, s => s.MaxReps, best, floorShare: 0.08, floorAbs: 1);
        double bar = best + 0.5; // one more rep than ever
        double chance = Chance(m, bar, 1);

        return new PrTarget(name, ExerciseType.Reps, $"{best} reps", lastPr, chance, Math.Min(1.1, m.Predict(1) / best),
            string.Join(" · ", recent.TakeLast(3).Select(s => $"{s.MaxReps}")) + " reps",
            $"{best + 1} reps", null);
    }

    // ── The math ─────────────────────────────────────────────────────────

    /// <summary>Recent form: level (avg of the last 3), momentum (slope per day) and day-to-day bounce (sd).</summary>
    internal sealed record FormModel(double Level, double LevelX, double LastX, double Gap, double Slope, double Sd)
    {
        /// <summary>Expected best set <paramref name="k"/> sessions from now.</summary>
        public double Predict(int k) => Level + Slope * (LastX + k * Gap - LevelX);
    }

    internal static List<ExerciseSummary> Recent(List<ExerciseSummary> ses, DateTime end) =>
        ses.Where(s => s.Date >= end.AddDays(-MaxDaysBack)).TakeLast(Window).ToList();

    internal static FormModel Model(List<ExerciseSummary> recent, Func<ExerciseSummary, double> value, double best, double floorShare, double floorAbs)
    {
        var xs = recent.Select(s => (s.Date - recent[0].Date).TotalDays).ToArray();
        var ys = recent.Select(value).ToArray();
        int n = ys.Length;

        // Typical days between sessions (median), so "next session" lands where it usually would
        var gaps = xs.Zip(xs.Skip(1), (a, b) => b - a).Where(g => g > 0).OrderBy(g => g).ToList();
        double gap = gaps.Count == 0 ? 4 : Math.Clamp(gaps[gaps.Count / 2], 2, 14);

        double slope = 0, sd = 0;
        if (n >= 3)
        {
            var (a, b) = Fit(xs, ys);
            slope = b;
            if (n >= 4) sd = Math.Sqrt(ys.Select((y, i) => Math.Pow(y - (a + b * xs[i]), 2)).Sum() / (n - 2));
        }
        // Don't let a short streak promise the moon: momentum is capped at 2.5% of the PR per session
        double maxStep = best * 0.025 / gap;
        slope = Math.Clamp(slope, -maxStep, maxStep);
        // Bounce: at least the usual day-to-day swing, at most a sane amount
        sd = Math.Clamp(sd, Math.Max(floorAbs, best * floorShare), Math.Max(floorAbs, best * 0.08));

        int k = Math.Min(3, n);
        double level = ys.TakeLast(k).Average(), levelX = xs.TakeLast(k).Average();
        return new FormModel(level, levelX, xs[^1], gap, slope, sd);
    }

    /// <summary>Chance the best set <paramref name="k"/> sessions out clears <paramref name="bar"/>.</summary>
    private static double Chance(FormModel m, double bar, int k) => 1 - Phi((bar - m.Predict(k)) / m.Sd);

    /// <summary>Intercept and slope of the least-squares line.</summary>
    internal static (double A, double B) Fit(double[] xs, double[] ys)
    {
        double mx = xs.Average(), my = ys.Average(), sxy = 0, sxx = 0;
        for (int i = 0; i < xs.Length; i++) { sxy += (xs[i] - mx) * (ys[i] - my); sxx += (xs[i] - mx) * (xs[i] - mx); }
        double b = sxx == 0 ? 0 : sxy / sxx;
        return (my - b * mx, b);
    }

    /// <summary>Standard normal CDF (Abramowitz–Stegun erf, error &lt; 1.5e-7).</summary>
    public static double Phi(double z)
    {
        double x = Math.Abs(z) / Math.Sqrt(2);
        double t = 1 / (1 + 0.3275911 * x);
        double erf = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return z >= 0 ? 0.5 * (1 + erf) : 0.5 * (1 - erf);
    }
}
