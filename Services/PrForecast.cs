using LiftX.Models;

namespace LiftX.Services;

/// <summary>A spot on the forecast chart: days from today, and est. 1RM (or reps for bodyweight).</summary>
public sealed record ForecastPoint(double Day, double Value);

/// <summary>When the next PR on a lift should land, and where the PR should be 3 months out.</summary>
/// <param name="Best">The set that holds the PR now.</param>
/// <param name="Target">The next set that would beat it.</param>
/// <param name="Later">The set your PR should be up to by <see cref="PrForecast.Ahead"/> days from now.</param>
/// <param name="Likely">First day a PR is more likely than not to have happened.</param>
/// <param name="NextChance">Chance of a PR next session (0–1); the others are in 30 days and in 3 months.</param>
/// <param name="Past">Best set of each session, oldest first.</param>
public sealed record PrForecastItem(string Exercise, ExerciseType Type, string Best, double BestValue, string Target, double TargetValue,
    string Later, double LaterValue, DateTime Likely, double NextChance, double MonthChance, double EndChance,
    DateTime LastPr, List<ForecastPoint> Past);

/// <summary>
/// "When will the next PR fall?", learned from your own history instead of a formula about lifters in general.
/// 1. Every past session of every lift is a lesson: what the lift looked like then (<see cref="Look"/>), and how long the
///    next PR really took, including lifts that stalled or got dropped.
/// 2. Two small logistic models learn from those lessons, recent ones counting most: the chance of a PR next session, and
///    the chance of one in each week ahead given there hasn't been one yet. Adding up the weeks gives the chance by any date.
/// 3. The date is the first day that chance passes 50%.
/// It relearns whenever you log a lift. Checked by replaying a real 22-month log, forecasting each date from only what
/// came before it. Over the later part of that log, for the lifts shown: 50% said vs 46% happened by the forecast date,
/// 38% vs 31% in 30 days, 66% vs 63% in 3 months, 12% vs 16% next session.
/// More signals (trend, lift age, days since PR...) were tried and only memorized the past, so keep this small.
/// Same PR rule as the gold sets (<see cref="PrBar"/>): est. 1RM for weights, more reps for bodyweight.
/// </summary>
public static class PrForecast
{
    public const int Ahead = 90;           // days forecast; past this it's a guess
    private const int Weeks = 13;          // the same, in the model's steps
    private const int MinSessions = 5;     // this many in the last RecentDays, or there's nothing to go on
    private const int RecentDays = 90;
    private const int CurrentDays = 28;    // last done within this many days = "doing it now"
    private const int MinLessons = 100;    // below this there isn't enough history to learn from
    private const double HalfLife = 200;   // days until a lesson counts half as much
    private const int OldestLesson = 730;  // days; older ones barely count and would only slow the phone down
    private const double Ridge = 15;       // pull toward "no effect" until the history shows one
    private const int Signals = 4;

    /// <summary>Every lift with a PR more likely than not inside the forecast, soonest first.</summary>
    public static List<PrForecastItem> Build(StatsSnapshot stats, DateTime today)
    {
        today = today.Date;
        var lifts = stats.ExerciseNames.Where(n => stats.Types[n] is ExerciseType.Weight or ExerciseType.Reps)
            .Select(n => new Lift(n, stats.Types[n], stats.Summaries[n].Where(s => s.Date <= today).ToList()))
            .Where(l => l.Days.Count > MinSessions).ToList();
        if (Learn(lifts, today) is not { } model) return new();
        return lifts.Select(l => One(l, today, model)).OfType<PrForecastItem>()
            .OrderBy(i => i.Likely).ThenByDescending(i => i.EndChance).ToList();
    }

    /// <summary>One exercise's sessions, with the running best going into each.</summary>
    private sealed class Lift
    {
        public string Name { get; }
        public bool Reps { get; }
        public List<ExerciseSummary> Days { get; }
        public double[] Values { get; }
        /// <summary>Index of the session that held the PR after session i.</summary>
        public int[] Holder { get; }

        public Lift(string name, ExerciseType type, List<ExerciseSummary> all)
        {
            Name = name;
            Reps = type == ExerciseType.Reps;
            Days = all.Where(s => Reps ? s.MaxReps > 0 : s.MaxEstimated1RM > 0 && s.BestSet1RMWeight > 0).ToList();
            Values = Days.Select(s => Reps ? s.MaxReps : s.MaxEstimated1RM).ToArray();
            Holder = new int[Values.Length];
            for (int i = 1; i < Values.Length; i++)
                Holder[i] = Values[i] > Values[Holder[i - 1]] + 0.05 ? i : Holder[i - 1];
        }

        public double BestBefore(int n) => Values[Holder[n - 1]];
    }

    // ── What a lift looks like on a given day ────────────────────────────

    /// <summary>
    /// The signals, from only the first <paramref name="n"/> sessions: how far recent form is from a PR (in your usual
    /// day-to-day bounces, and as a plain share), how often you've been doing the lift, and how often it's been giving PRs.
    /// Null = not doing it enough lately to say anything. Level = recent form as a share of the PR.
    /// </summary>
    private static (double[] X, double Level)? Look(Lift l, int n, DateTime asOf)
    {
        if (n <= MinSessions || l.Days[n - 1].Date < asOf.AddDays(-CurrentDays)) return null;
        int recent = 0, often = 0, tries = 0, prs = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            var d = l.Days[i].Date;
            if (d < asOf.AddDays(-120)) break;
            if (d >= asOf.AddDays(-RecentDays)) recent++;
            if (d >= asOf.AddDays(-42)) often++;
            if (i == 0) break;
            tries++;
            if (l.Holder[i] == i) prs++;
        }
        if (recent < MinSessions) return null;

        // Recent form: newest sessions count most
        double best = l.BestBefore(n), sum = 0, weights = 0, miss = 0;
        int from = Math.Max(0, n - 12);
        for (int i = from; i < n; i++) { var w = Math.Pow(0.75, n - 1 - i); sum += w * l.Values[i] / best; weights += w; }
        double level = sum / weights;
        for (int i = from; i < n; i++) miss += Math.Pow(0.75, n - 1 - i) * Math.Pow(l.Values[i] / best - level, 2);
        double bounce = Math.Sqrt((miss + 2 * 0.035 * 0.035) / (weights + 2));

        double gap = Bar(l, n) / best - level;
        return (new[] { gap / bounce, gap * 20, Math.Log(often + 0.5), Math.Log((prs + 1) / (tries + 8.0)) }, level);
    }

    /// <summary>The number to clear going into session n: the easiest whole-rep set that beats the PR at weights you use.</summary>
    private static double Bar(Lift l, int n)
    {
        double best = l.BestBefore(n);
        if (l.Reps) return best + 0.5;
        double easiest = double.MaxValue;
        for (int i = Math.Max(0, n - 3); i < n; i++)
        {
            var w = l.Days[i].BestSet1RMWeight;
            easiest = Math.Min(easiest, ExerciseInfo.Est1RM(w, PrBar.RepsToBeat(best, w)) - w / 60);
        }
        return Math.Max(best + 0.05, easiest);
    }

    // ── Learning from your history ───────────────────────────────────────

    private sealed record Lesson(double[] X, double Weight, int DaysKnown, bool? NextHit, int? HitDay, double? Gain);

    private sealed class Model
    {
        public double[] Mean = new double[Signals], Sd = new double[Signals];
        /// <summary>Weights: intercept, signals (and for weeks: log of the week number, and "is it the first week").</summary>
        public double[] Next = [], Week = [];
        /// <summary>Past moments: their 3-month chance, how much the PR really grew in 3 months, and how much it counts.</summary>
        public List<(double Chance, double Gain, double Weight)> Growth = new();

        public double[] Scale(double[] x) => x.Select((v, i) => (v - Mean[i]) / Sd[i]).ToArray();
        public double NextChance(double[] z) => Sigmoid(Next[0] + Dot(Next, z));

        /// <summary>Chance of a PR by the end of each week ahead.</summary>
        public double[] Curve(double[] z)
        {
            var by = new double[Weeks];
            double not = 1, b = Week[0] + Dot(Week, z);
            for (int j = 0; j < Weeks; j++)
            {
                not *= 1 - Sigmoid(b + Week[Signals + 1] * Math.Log(j + 1) + (j == 0 ? Week[Signals + 2] : 0));
                by[j] = 1 - not;
            }
            return by;
        }
    }

    private static Model? Learn(List<Lift> lifts, DateTime today)
    {
        var lessons = new List<Lesson>();
        foreach (var l in lifts)
            for (int n = MinSessions + 1; n <= l.Values.Length; n++)
            {
                var asOf = l.Days[n - 1].Date.Date.AddDays(1);
                if (asOf >= today || asOf < today.AddDays(-OldestLesson) || Look(l, n, asOf) is not { } look) continue;
                double best = l.BestBefore(n), top = best;
                int hit = n;
                while (hit < l.Values.Length && l.Values[hit] <= best + 0.05) hit++;
                int known = (today - asOf).Days;
                for (int i = n; i < l.Values.Length && l.Days[i].Date < asOf.AddDays(Ahead); i++) top = Math.Max(top, l.Values[i]);
                lessons.Add(new Lesson(look.X, Math.Pow(0.5, known / HalfLife), known,
                    n < l.Values.Length ? hit == n : null,
                    hit < l.Values.Length ? (l.Days[hit].Date.Date - asOf).Days : null,
                    known >= Ahead ? top / best - 1 : null));
            }
        if (lessons.Count < MinLessons) return null;

        var m = new Model();
        for (int k = 0; k < Signals; k++)
        {
            m.Mean[k] = lessons.Average(x => x.X[k]);
            m.Sd[k] = Math.Sqrt(lessons.Average(x => Math.Pow(x.X[k] - m.Mean[k], 2))) + 1e-6;
        }

        var next = new List<(double[] X, bool Y, double W)>();
        var week = new List<(double[] X, bool Y, double W)>();
        foreach (var x in lessons)
        {
            var z = m.Scale(x.X);
            if (x.NextHit is { } nh) next.Add(([1, .. z], nh, x.Weight));
            for (int j = 0; j < Weeks && 7 * (j + 1) <= x.DaysKnown; j++)
            {
                bool hit = x.HitDay < 7 * (j + 1);
                // One session teaches up to 13 weeks that overlap its neighbours', so each counts for less
                week.Add(([1, .. z, Math.Log(j + 1), j == 0 ? 1 : 0], hit, x.Weight * 0.3));
                if (hit) break;
            }
        }
        m.Next = Logistic(next);
        m.Week = Logistic(week);
        foreach (var x in lessons)
            if (x.Gain is { } g) m.Growth.Add((m.Curve(m.Scale(x.X))[^1], g, x.Weight));
        return m;
    }

    /// <summary>Ridge logistic regression by Newton's method. Column 0 is the intercept (barely held back).</summary>
    private static double[] Logistic(List<(double[] X, bool Y, double W)> rows)
    {
        int d = rows[0].X.Length;
        var b = new double[d];
        for (int pass = 0; pass < 10; pass++)
        {
            var g = new double[d];
            var h = new double[d, d];
            for (int i = 0; i < d; i++) { var hold = i == 0 ? 0.01 : Ridge; g[i] = -hold * b[i]; h[i, i] = hold; }
            foreach (var (x, y, w) in rows)
            {
                double s = 0;
                for (int i = 0; i < d; i++) s += b[i] * x[i];
                double p = Sigmoid(s), e = w * ((y ? 1 : 0) - p), c = w * p * (1 - p);
                for (int i = 0; i < d; i++)
                {
                    g[i] += e * x[i];
                    double cx = c * x[i];
                    for (int j = 0; j <= i; j++) h[i, j] += cx * x[j];
                }
            }
            for (int i = 0; i < d; i++) for (int j = i + 1; j < d; j++) h[i, j] = h[j, i];
            var step = Solve(h, g);
            double most = 0;
            for (int i = 0; i < d; i++) { b[i] += step[i]; most = Math.Max(most, Math.Abs(step[i])); }
            if (most < 1e-5) break;
        }
        return b;
    }

    /// <summary>Gaussian elimination; the ridge keeps the matrix well behaved, so no pivoting.</summary>
    private static double[] Solve(double[,] a, double[] v)
    {
        int d = v.Length;
        for (int i = 0; i < d; i++)
            for (int r = i + 1; r < d; r++)
            {
                double f = a[r, i] / a[i, i];
                for (int c = i; c < d; c++) a[r, c] -= f * a[i, c];
                v[r] -= f * v[i];
            }
        for (int i = d - 1; i >= 0; i--)
        {
            for (int c = i + 1; c < d; c++) v[i] -= a[i, c] * v[c];
            v[i] /= a[i, i];
        }
        return v;
    }

    private static double Sigmoid(double x) => 1 / (1 + Math.Exp(-x));
    private static double Dot(double[] b, double[] z) { double s = 0; for (int i = 0; i < z.Length; i++) s += b[i + 1] * z[i]; return s; }

    // ── One lift's forecast ──────────────────────────────────────────────

    private static PrForecastItem? One(Lift l, DateTime today, Model model)
    {
        int n = l.Values.Length;
        if (Look(l, n, today) is not { } look) return null;
        var z = model.Scale(look.X);
        double next = model.NextChance(z);
        var curve = model.Curve(z);
        double By(double day)
        {
            double w = day / 7;
            int i = (int)w;
            if (i >= Weeks) return curve[^1];
            double a = i > 0 ? curve[i - 1] : 0;
            return a + (curve[i] - a) * (w - i);
        }

        // Your next session on it, at your usual gap
        var gaps = Enumerable.Range(Math.Max(1, n - 8), Math.Min(8, n - 1)).Select(i => (l.Days[i].Date - l.Days[i - 1].Date).TotalDays).OrderBy(g => g).ToList();
        var last = l.Days[^1].Date.Date;
        int nextDay = Math.Max(last == today ? 1 : 0, (last - today).Days + (int)Math.Round(gaps[gaps.Count / 2]));

        int day = nextDay;
        if (next < 0.5)
            while (day <= Ahead && By(day) < 0.5) day++;
        if (day > Ahead) return null;
        double month = Math.Max(By(30), next), end = Math.Max(By(Ahead), month);

        double best = l.BestBefore(n);
        var (target, targetValue) = NextSet(l, best, look.Level * best);
        var (later, laterValue) = LaterSet(l, best * (1 + Growth(model, curve[^1])));
        if (laterValue <= targetValue) (later, laterValue) = (target, targetValue);

        var holder = l.Days[l.Holder[^1]];
        return new PrForecastItem(l.Name, l.Reps ? ExerciseType.Reps : ExerciseType.Weight,
            l.Reps ? $"{best} reps" : SetText(holder.BestSet1RMWeight, holder.BestSet1RMReps), best, target, targetValue, later, laterValue,
            today.AddDays(day), next, month, end, holder.Date,
            l.Days.Select((s, i) => new ForecastPoint((s.Date.Date - today).TotalDays, l.Values[i])).ToList());
    }

    /// <summary>How much the PR grew in 3 months at past moments with about the same odds (the middle one).</summary>
    private static double Growth(Model model, double chance)
    {
        var like = model.Growth.OrderBy(g => Math.Abs(g.Chance - chance)).Take(Math.Max(60, model.Growth.Count / 4)).OrderBy(g => g.Gain).ToList();
        double half = like.Sum(g => g.Weight) / 2;
        foreach (var g in like)
            if ((half -= g.Weight) <= 0) return g.Gain;
        return 0;
    }

    // ── Turning numbers into sets ────────────────────────────────────────

    private static string SetText(double w, int reps) => $"{ExerciseInfo.Num(w)} × {reps}";

    /// <summary>The set that beats the PR at weights and reps you really use, closest to what you can do now.</summary>
    private static (string Text, double Value) NextSet(Lift l, double best, double can)
    {
        if (l.Reps) return ($"{best + 1} reps", best + 1);
        var recent = l.Days.TakeLast(3).ToList();
        var work = recent.SelectMany(s => s.Sets.Where(x => StatsEngine.IsWorkingSet(x, s.MaxWeight)).Select(x => x.Reps)).ToList();
        if (work.Count == 0) work = recent.Select(s => s.BestSet1RMReps).ToList();
        work.Sort();
        int usual = work[work.Count / 2], lo = Math.Max(1, (int)Math.Ceiling(usual * 0.6)), hi = Math.Min(20, usual + 4);
        double top = recent[^1].MaxWeight, held = l.Days[l.Holder[^1]].BestSet1RMWeight;
        var options = recent.SelectMany(s => s.Sets).Select(x => x.Weight).Append(PrBar.NextStep(top)).Append(held).Where(w => w > 0).Distinct()
            .Select(w => (W: w, Need: PrBar.RepsToBeat(best, w))).ToList();
        var pick = options.Where(o => o.Need >= lo && o.Need <= hi).DefaultIfEmpty((W: held, Need: PrBar.RepsToBeat(best, held)))
            .OrderBy(o => o.Need - 30 * (can / o.W - 1)).ThenBy(o => Math.Abs(o.W - top)).First();
        return (SetText(pick.W, pick.Need), ExerciseInfo.Est1RM(pick.W, pick.Need));
    }

    /// <summary>A strength number as a set you'd recognize: your usual reps, at the weight that takes.</summary>
    private static (string Text, double Value) LaterSet(Lift l, double value)
    {
        if (l.Reps) return ($"{Math.Floor(value + 0.001)} reps", Math.Floor(value + 0.001));
        var reps = l.Days.TakeLast(5).Select(s => s.BestSet1RMReps).OrderBy(r => r).ToList();
        int usual = Math.Clamp(reps[reps.Count / 2], 1, 15);
        var weights = l.Days.TakeLast(5).Select(s => s.BestSet1RMWeight).ToHashSet();
        for (double w = PrBar.NextStep(weights.Max()); w <= value; w += 5) weights.Add(w);
        var pick = weights.Select(w => (W: w, Reps: (int)Math.Floor(30 * (value / w - 1) + 0.001))).Where(o => o.Reps >= 1)
            .OrderBy(o => Math.Abs(o.Reps - usual)).ThenByDescending(o => o.W).FirstOrDefault();
        return pick.W <= 0 ? ("", 0) : (SetText(pick.W, pick.Reps), ExerciseInfo.Est1RM(pick.W, pick.Reps));
    }
}
