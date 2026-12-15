using LiftX.Models;

namespace LiftX.Services;

/// <summary>One session of one exercise, as the Progress section shows it.</summary>
public sealed record ProgressSession(DateTime Date, double Score, string Sets, int WorkSets, double Volume, double? Delta, bool Best);

/// <summary>How one exercise is going across whole sessions (every working set), over the range you picked.</summary>
public sealed class ExerciseProgress
{
    /// <summary>The metric each session is scored on (see <see cref="StatsEngine.Values"/>).</summary>
    public string Metric { get; init; } = "";
    public string Unit { get; init; } = "";
    /// <summary>Oldest first.</summary>
    public List<ProgressSession> Sessions { get; } = new();

    public bool EnoughData => Sessions.Count >= 3;
    /// <summary>Change along the trend line from the first to the last session, as a fraction.</summary>
    public double Change { get; set; }
    /// <summary>Trend slope per 30 days, in <see cref="Unit"/>.</summary>
    public double PerMonth { get; set; }
    /// <summary>Weighted lifts: working-set volume, recent half vs earlier half.</summary>
    public double? VolumeChange { get; set; }
    public double AvgWorkSets { get; set; }
    public double PerWeek { get; set; }
    /// <summary>"up", "down" or "flat".</summary>
    public string Direction { get; set; } = "flat";
    public string Verdict { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>Session-to-session wobble around the trend, as a fraction of the average (lower = steadier).</summary>
    public double Spread { get; set; }
    public double[] Trend { get; set; } = Array.Empty<double>();
}

/// <summary>
/// Reads every set of every session of one exercise (not just the best set) and says whether it's moving.
/// Weighted lifts score each session by the average est. 1RM of its working sets, so a session where every
/// set went up counts for more than one lucky top set. Other lifts use the session's total reps / time / distance.
/// </summary>
public static class ProgressEngine
{
    public static ExerciseProgress? Analyze(List<ExerciseSummary> data, ExerciseType type)
    {
        if (data.Count == 0) return null;
        var metric = StatsEngine.EffectiveMetric(type, "progress", data);
        var vals = StatsEngine.Values(data, metric);
        var p = new ExerciseProgress { Metric = metric, Unit = UnitOf(metric, type) };

        int bestIdx = 0;
        for (int i = 1; i < vals.Length; i++) if (vals[i] > vals[bestIdx]) bestIdx = i;
        for (int i = 0; i < data.Count; i++)
        {
            var d = data[i];
            double? delta = i > 0 && vals[i - 1] > 0 ? vals[i] / vals[i - 1] - 1 : null;
            p.Sessions.Add(new ProgressSession(d.Date, vals[i], SetsText(d, type), d.WorkingSets,
                type == ExerciseType.Weight ? d.WorkingVolume : 0, delta, i == bestIdx && data.Count > 1));
        }

        var weeks = Math.Max(1, ((DateTime.Today - data[0].Date).TotalDays + 1) / 7.0);
        p.PerWeek = Math.Round(data.Count / weeks, 1);
        if (type == ExerciseType.Weight) p.AvgWorkSets = Math.Round(data.Average(d => d.WorkingSets), 1);

        if (data.Count < 2)
        {
            p.Verdict = "Just started";
            p.Summary = "Do it a couple more times in this range and your trend shows up here.";
            return p;
        }

        // Least squares on real dates, so a two-week gap counts as two weeks
        var xs = data.Select(d => (d.Date - data[0].Date).TotalDays).ToArray();
        var (a, b) = Fit(xs, vals);
        p.Trend = xs.Select(x => Math.Round(a + b * x, 1)).ToArray();
        double start = a, end = a + b * xs[^1], avg = vals.Average();
        p.Change = start > 0 ? end / start - 1 : 0;
        p.PerMonth = b * 30;
        p.Spread = avg > 0 ? Math.Sqrt(vals.Select((v, i) => Math.Pow(v - (a + b * xs[i]), 2)).Sum() / vals.Length) / avg : 0;

        if (type == ExerciseType.Weight && data.Count >= 4)
        {
            int half = data.Count / 2;
            double early = data.Take(half).Average(d => d.WorkingVolume), late = data.Skip(data.Count - half).Average(d => d.WorkingVolume);
            if (early > 0) p.VolumeChange = late / early - 1;
        }

        // Direction by monthly rate, so a 15-day range and an all-time range are judged the same way
        double monthlyRel = avg > 0 ? p.PerMonth / avg : 0;
        p.Direction = !p.EnoughData ? "flat" : monthlyRel > 0.01 ? "up" : monthlyRel < -0.01 ? "down" : "flat";
        p.Verdict = !p.EnoughData ? "Too early to tell" : p.Direction switch
        {
            "up" => "Progressing",
            "down" => "Slipping",
            _ => "Holding steady"
        };
        p.Summary = Summary(p, data, type);
        return p;
    }

    private static string Summary(ExerciseProgress p, List<ExerciseSummary> data, ExerciseType type)
    {
        var since = data[0].Date.ToString(data[0].Date.Year == DateTime.Today.Year ? "MMM d" : "MMM d, yyyy");
        if (!p.EnoughData)
            return $"Two sessions since {since}. One more and the trend means something.";
        var pct = Math.Abs(Math.Round(p.Change * 100, 1));
        var rate = $"{Signed(p.PerMonth, 1)} {p.Unit} a month";
        var body = type == ExerciseType.Weight
            ? p.Direction switch
            {
                "up" => $"Across all your working sets, you're up {pct}% since {since} (about {rate}).",
                "down" => $"Across all your working sets, you're down {pct}% since {since} (about {rate}).",
                _ => $"Across all your working sets, you've held about level since {since} ({Signed(p.Change * 100, 1)}%)."
            }
            : p.Direction switch
            {
                "up" => $"Your session totals are up {pct}% since {since} (about {rate}).",
                "down" => $"Your session totals are down {pct}% since {since} (about {rate}).",
                _ => $"Your session totals have held about level since {since} ({Signed(p.Change * 100, 1)}%)."
            };
        if (type == ExerciseType.Weight && p.VolumeChange is { } v && Math.Abs(v) >= 0.05)
            body += v > 0 ? $" You're also doing {Math.Round(v * 100)}% more work per session." : $" Work per session is down {Math.Round(-v * 100)}%.";
        if (p.Spread >= 0.06)
            body += " Sessions swing a lot, so watch the trend line more than any one day.";
        return body;
    }

    /// <summary>Slope and intercept of the least-squares line.</summary>
    public static (double A, double B) Fit(double[] xs, double[] ys)
    {
        int n = xs.Length;
        double mx = xs.Average(), my = ys.Average(), sxy = 0, sxx = 0;
        for (int i = 0; i < n; i++) { sxy += (xs[i] - mx) * (ys[i] - my); sxx += (xs[i] - mx) * (xs[i] - mx); }
        double b = sxx == 0 ? 0 : sxy / sxx;
        return (my - b * mx, b);
    }

    public static string UnitOf(string metric, ExerciseType t) => metric switch
    {
        "progress" or "est1rm" or "weight" or "volume" => "lbs",
        "reps" or "maxreps" => "reps",
        "time" => "min",
        "maxtime" => "sec",
        "distance" => t == ExerciseType.Stairs ? "floors" : "mi",
        _ => ""
    };

    public static string Signed(double v, int decimals)
    {
        var r = Math.Round(v, decimals);
        var s = Math.Abs(r).ToString(decimals == 0 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture);
        return r > 0 ? $"+{s}" : r < 0 ? $"−{s}" : "0";
    }

    /// <summary>All of a session's sets, compact: "135×8 · 155×6, 6, 5" (same weight in a row is grouped).</summary>
    public static string SetsText(ExerciseSummary d, ExerciseType type)
    {
        var sets = d.Sets;
        switch (type)
        {
            case ExerciseType.Weight:
            case ExerciseType.Assisted:
            {
                var parts = new List<string>();
                int i = 0;
                while (i < sets.Count)
                {
                    var w = sets[i].Weight;
                    var reps = new List<string>();
                    while (i < sets.Count && sets[i].Weight == w) { reps.Add(sets[i].Reps.ToString()); i++; }
                    var wTxt = type == ExerciseType.Assisted ? $"−{ExerciseInfo.Num(w)}" : ExerciseInfo.Num(w);
                    parts.Add(w > 0 ? $"{wTxt}×{string.Join(", ", reps)}" : $"{string.Join(", ", reps)} reps");
                }
                return string.Join(" · ", parts);
            }
            case ExerciseType.Reps:
                return string.Join(", ", sets.Select(s => s.Reps)) + " reps";
            case ExerciseType.Duration:
                return string.Join(", ", sets.Select(s => ExerciseInfo.FormatTime(s.Seconds)));
            default:
                return string.Join(" · ", sets.Select(s =>
                {
                    var t = ExerciseInfo.FormatTime(s.Seconds);
                    if (s.Distance <= 0) return t;
                    var dist = type == ExerciseType.Stairs ? $"{ExerciseInfo.Num(s.Distance)} fl" : $"{s.Distance:0.##} mi";
                    return $"{t}, {dist}";
                }));
        }
    }

    public static string FormatScore(double v, string metric) => metric switch
    {
        "time" => $"{v:0.#} min",
        "maxtime" => ExerciseInfo.FormatTime((int)v),
        "distance" => ExerciseInfo.Num(Math.Round(v, 2)),
        "reps" or "maxreps" => $"{v:0} reps",
        _ => $"{v:0} lbs"
    };
}
