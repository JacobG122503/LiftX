using LiftX.Models;

namespace LiftX.Services;

/// <summary>One logged set, flattened (same shape as a row of the old Liftoff CSV).</summary>
public record FlatSet(DateTime Date, int? DurationSeconds, string WorkoutName, string Exercise, int SetOrder,
    double Weight, int Reps, double Distance, int Seconds, ExerciseType Type);

/// <summary>Per exercise, per day (ported from LiftoffVisualizer).</summary>
public class ExerciseSummary
{
    public string ExerciseName { get; set; } = "";
    public DateTime Date { get; set; }
    public double MaxWeight { get; set; }
    public double MinWeight { get; set; }
    public double TotalVolume { get; set; }
    public int TotalReps { get; set; }
    public int MaxReps { get; set; }
    public int TotalSets { get; set; }
    public double AvgWeight { get; set; }
    public double MaxEstimated1RM { get; set; }
    public double BestSet1RMWeight { get; set; }
    public int BestSet1RMReps { get; set; }
    public int TotalSeconds { get; set; }
    public int MaxSeconds { get; set; }
    public double TotalDistance { get; set; }

    /// <summary>Every set of this exercise that day, in the order they were done.</summary>
    public List<FlatSet> Sets { get; } = new();
    /// <summary>Working sets: weighted sets at 80%+ of the day's heaviest weight (warm-ups left out).</summary>
    public int WorkingSets { get; set; }
    /// <summary>Average est. 1RM across the working sets: the whole session, not just its best set.</summary>
    public double WorkingE1RM { get; set; }
    public double WorkingVolume { get; set; }
}

public class StatsSnapshot
{
    public int Version { get; init; }
    public List<FlatSet> Records { get; init; } = new();
    public List<string> ExerciseNames { get; init; } = new();
    public Dictionary<string, List<ExerciseSummary>> Summaries { get; init; } = new();
    public Dictionary<string, ExerciseType> Types { get; init; } = new();
    public Dictionary<string, int> MuscleGroups { get; init; } = new();

    public int TotalWorkouts;
    public double TotalVolume;
    public int TotalSets;
    public DateTime FirstDate;

    public int LongestStreak;
    public int LongestBreak;
    public string FavoriteExercise = "";
    public string MostImprovedExercise = "";
    public double MostImprovedGain;
    public string MostActiveWeekday = "";
    public double AvgWorkoutsPerWeek;
    public double HeaviestLift;
    public string HeaviestExercise = "";
    public double MaxVolumeInSession;
    public DateTime MaxVolumeDate;
    public int TotalRepsAllTime;
}

public static class StatsEngine
{
    public static StatsSnapshot Build(IReadOnlyList<Workout> workouts, Func<string, ExerciseType> typeOf, int version)
    {
        var records = new List<FlatSet>();
        var types = new Dictionary<string, ExerciseType>();
        foreach (var w in workouts)
            foreach (var e in w.Exercises)
            {
                if (!types.TryGetValue(e.Name, out var t)) types[e.Name] = t = typeOf(e.Name);
                for (int i = 0; i < e.Sets.Count; i++)
                {
                    var s = e.Sets[i];
                    records.Add(new FlatSet(w.Date, w.DurationSeconds, w.Name ?? "", e.Name, i,
                        s.Weight ?? 0, s.Reps ?? 0, s.Distance ?? 0, s.Seconds ?? 0, t));
                }
            }

        var names = records.Select(r => r.Exercise).Distinct().OrderBy(n => n).ToList();
        var summaries = new Dictionary<string, List<ExerciseSummary>>();
        var byName = records.GroupBy(r => r.Exercise).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var name in names)
            summaries[name] = Summarize(name, byName[name]);

        var snap = new StatsSnapshot
        {
            Version = version,
            Records = records,
            ExerciseNames = names,
            Summaries = summaries,
            Types = types,
            MuscleGroups = names.GroupBy(ExerciseInfo.MuscleGroup).ToDictionary(g => g.Key, g => g.Count()),
        };
        if (records.Count == 0) return snap;

        // Lifting-only records: cardio/assisted weights don't count as "lbs lifted"
        var lifts = records.Where(r => r.Type == ExerciseType.Weight).ToList();

        snap.TotalWorkouts = records.Select(r => r.Date.Date).Distinct().Count();
        snap.TotalVolume = lifts.Sum(r => r.Weight * r.Reps);
        snap.TotalSets = records.Count;
        snap.FirstDate = records.Min(r => r.Date);

        var workoutDays = records.Select(r => r.Date.Date).Distinct().OrderBy(d => d).ToList();

        // Streak (up to 2 rest days between lifts) & longest break
        int streak = 1, maxStreak = 1, maxBreak = 0;
        for (int i = 1; i < workoutDays.Count; i++)
        {
            var gap = (workoutDays[i] - workoutDays[i - 1]).Days;
            if (gap <= 3) { streak++; maxStreak = Math.Max(maxStreak, streak); }
            else streak = 1;
            if (gap > 1) maxBreak = Math.Max(maxBreak, gap - 1);
        }
        snap.LongestStreak = maxStreak;
        snap.LongestBreak = maxBreak;

        snap.FavoriteExercise = summaries.OrderByDescending(kv => kv.Value.Count).Select(kv => kv.Key).FirstOrDefault() ?? "";

        var improved = summaries
            .Where(kv => types[kv.Key] == ExerciseType.Weight && kv.Value.Any(s => s.MaxWeight > 0))
            .Select(kv => new { Name = kv.Key, Gain = kv.Value.Max(s => s.MaxWeight) - kv.Value.First(s => s.MaxWeight > 0).MaxWeight })
            .OrderByDescending(x => x.Gain).FirstOrDefault();
        snap.MostImprovedExercise = improved?.Name ?? "-";
        snap.MostImprovedGain = improved?.Gain ?? 0;

        snap.MostActiveWeekday = workoutDays.GroupBy(d => d.DayOfWeek).OrderByDescending(g => g.Count())
            .Select(g => g.Key + "s").FirstOrDefault() ?? "";

        var totalWeeks = Math.Max(1, (DateTime.Now - snap.FirstDate).TotalDays / 7.0);
        snap.AvgWorkoutsPerWeek = Math.Round(snap.TotalWorkouts / totalWeeks, 1);

        var byDay = records.GroupBy(r => r.Date.Date).ToList();

        var heaviest = lifts.Where(r => r.Weight > 0).OrderByDescending(r => r.Weight).FirstOrDefault();
        snap.HeaviestLift = heaviest?.Weight ?? 0;
        snap.HeaviestExercise = heaviest?.Exercise ?? "-";

        foreach (var g in byDay)
        {
            var vol = g.Where(r => r.Type == ExerciseType.Weight).Sum(r => r.Weight * r.Reps);
            if (vol > snap.MaxVolumeInSession) { snap.MaxVolumeInSession = vol; snap.MaxVolumeDate = g.Key; }
        }

        snap.TotalRepsAllTime = records.Sum(r => r.Reps);

        return snap;
    }

    /// <summary>One row per day for an exercise. Plain loops: this runs for every exercise whenever the data changes.</summary>
    private static List<ExerciseSummary> Summarize(string name, List<FlatSet> sets)
    {
        var byDay = new Dictionary<DateTime, ExerciseSummary>();
        var weightSum = new Dictionary<DateTime, double>();
        var best1Rm = new Dictionary<DateTime, double>();
        foreach (var r in sets)
        {
            var day = r.Date.Date;
            var e1 = ExerciseInfo.Est1RM(r.Weight, r.Reps);
            if (!byDay.TryGetValue(day, out var d))
            {
                byDay[day] = d = new ExerciseSummary
                {
                    ExerciseName = name, Date = day, MaxWeight = r.Weight, MaxReps = r.Reps, MaxSeconds = r.Seconds,
                    MaxEstimated1RM = e1, BestSet1RMWeight = r.Weight, BestSet1RMReps = r.Reps
                };
                weightSum[day] = 0;
                best1Rm[day] = e1;
            }
            d.MaxWeight = Math.Max(d.MaxWeight, r.Weight);
            if (r.Weight > 0) d.MinWeight = d.MinWeight == 0 ? r.Weight : Math.Min(d.MinWeight, r.Weight);
            d.TotalVolume += r.Weight * r.Reps;
            d.TotalReps += r.Reps;
            d.MaxReps = Math.Max(d.MaxReps, r.Reps);
            d.TotalSets++;
            weightSum[day] += r.Weight;
            // Best set = highest est. 1RM, first one wins a tie (same as before)
            if (e1 > best1Rm[day]) { best1Rm[day] = e1; d.BestSet1RMWeight = r.Weight; d.BestSet1RMReps = r.Reps; }
            d.MaxEstimated1RM = Math.Max(d.MaxEstimated1RM, e1);
            d.TotalSeconds += r.Seconds;
            d.MaxSeconds = Math.Max(d.MaxSeconds, r.Seconds);
            d.TotalDistance += r.Distance;
            d.Sets.Add(r);
        }
        var list = byDay.Values.ToList();
        foreach (var d in list)
        {
            d.AvgWeight = weightSum[d.Date] / d.TotalSets;
            WorkingSets(d);
        }
        list.Sort((x, y) => x.Date.CompareTo(y.Date));
        return list;
    }

    /// <summary>Share of the day's top weight a set needs to count as a working set (below it is a warm-up).</summary>
    public const double WorkingShare = 0.8;

    public static bool IsWorkingSet(FlatSet s, double topWeight) =>
        s.Weight > 0 && s.Reps > 0 && s.Weight >= topWeight * WorkingShare;

    private static void WorkingSets(ExerciseSummary d)
    {
        int n = 0; double e1Sum = 0, vol = 0;
        foreach (var s in d.Sets)
        {
            if (!IsWorkingSet(s, d.MaxWeight)) continue;
            n++;
            e1Sum += ExerciseInfo.Est1RM(s.Weight, s.Reps);
            vol += s.Weight * s.Reps;
        }
        d.WorkingSets = n;
        d.WorkingE1RM = n == 0 ? 0 : e1Sum / n;
        d.WorkingVolume = vol;
    }

    // ── Metrics ──────────────────────────────────────────────────────────
    // The global selector offers Est. 1RM / Max Weight / Volume / Total Reps. For exercises where
    // those don't make sense (cardio, planks, bodyweight) we chart the closest useful thing instead.

    public static string EffectiveMetric(ExerciseType t, string metric, List<ExerciseSummary> data)
    {
        // "progress" = the whole session; for non-weight lifts that's the session's total reps / time / distance
        bool totals = metric is "volume" or "reps" or "progress";
        return t switch
        {
            ExerciseType.Weight => metric,
            ExerciseType.Assisted => totals ? "reps" : "assist",
            ExerciseType.Reps => totals ? "reps" : "maxreps",
            ExerciseType.Duration => totals ? "time" : "maxtime",
            ExerciseType.Cardio or ExerciseType.Stairs => totals || !data.Any(d => d.TotalDistance > 0) ? "time" : "distance",
            _ => metric
        };
    }

    public static double[] Values(List<ExerciseSummary> data, string metric) => metric switch
    {
        "volume" => data.Select(d => d.TotalVolume).ToArray(),
        "reps" => data.Select(d => (double)d.TotalReps).ToArray(),
        "maxreps" => data.Select(d => (double)d.MaxReps).ToArray(),
        "est1rm" => data.Select(d => Math.Round(d.MaxEstimated1RM, 1)).ToArray(),
        "progress" => data.Select(d => Math.Round(d.WorkingE1RM, 1)).ToArray(),
        "assist" => data.Select(d => -d.MinWeight).ToArray(),
        "time" => data.Select(d => Math.Round(d.TotalSeconds / 60.0, 1)).ToArray(),
        "maxtime" => data.Select(d => (double)d.MaxSeconds).ToArray(),
        "distance" => data.Select(d => Math.Round(d.TotalDistance, 2)).ToArray(),
        _ => data.Select(d => d.MaxWeight).ToArray()
    };

    public static string MetricLabel(string metric, ExerciseType t) => metric switch
    {
        "volume" => "Total Volume (lbs)",
        "reps" => "Total Reps",
        "maxreps" => "Best Set (reps)",
        "est1rm" => "Est. 1RM (lbs)",
        "progress" => "Working sets, avg est. 1RM (lbs)",
        "assist" => "Assistance (−lbs, higher = less help)",
        "time" => "Time (min)",
        "maxtime" => "Best Hold (sec)",
        "distance" => t == ExerciseType.Stairs ? "Floors" : "Distance (mi)",
        _ => "Max Weight (lbs)"
    };

    public static double[] TrendLine(double[] values)
    {
        int n = values.Length;
        double sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0;
        for (int i = 0; i < n; i++) { sumX += i; sumY += values[i]; sumXY += i * values[i]; sumX2 += (double)i * i; }
        double denom = n * sumX2 - sumX * sumX;
        if (denom == 0) return values.Select(_ => Math.Round(sumY / Math.Max(1, n), 1)).ToArray();
        double slope = (n * sumXY - sumX * sumY) / denom;
        double intercept = (sumY - slope * sumX) / n;
        return Enumerable.Range(0, n).Select(i => Math.Round(intercept + slope * i, 1)).ToArray();
    }

    /// <summary>"up" / "down" / "neutral" using a 1% threshold (same as the Visualizer).</summary>
    public static string TrendDirection(double[] values)
    {
        if (values.Length < 2) return "neutral";
        var trend = TrendLine(values);
        double change = trend[^1] - trend[0];
        double avg = Math.Abs(values.Average());
        if (avg == 0) return "neutral";
        double rel = change / avg;
        if (rel > 0.01) return "up";
        if (rel < -0.01) return "down";
        return "neutral";
    }
}
