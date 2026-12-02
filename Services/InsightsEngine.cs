using LiftX.Models;

namespace LiftX.Services;

/// <summary>How an insight card is colored: good news, neutral, worth a look, needs attention, PR-related.</summary>
public enum Tone { Good, Info, Warn, Alert, Gold }

/// <summary>One "area to work on" card. Higher <see cref="Priority"/> shows first.</summary>
public sealed record Insight(string Icon, Tone Tone, string Tag, string Title, string Body, int Priority, string? Exercise = null);

public sealed record ScorePart(string Name, int Value, string Note);

/// <summary>Days since a muscle group was trained, as a status.</summary>
public enum Readiness { Recovering, Ready, Due, Overdue, Never }

public sealed record MuscleStat(string Group, int Sets30, int SetsPrev30, int? DaysSince, Readiness Status);

public sealed record WeekBar(DateTime Start, int Lifts, int Sets, bool IsCurrent);

/// <summary>A lift that's moving: e1RM (or best reps for bodyweight) over the last 90 days.</summary>
public sealed record Mover(string Exercise, ExerciseType Type, double ChangePct, string From, string To, string Unit, double[] Spark);

/// <summary>What it takes to beat a PR on an exercise you're doing now.</summary>
public sealed record PrTarget(string Exercise, ExerciseType Type, string Best, double Closeness, string First, string? Second, DateTime? LastPr, string LastLabel);

/// <summary>One week of the overall strength line (100 = where you started).</summary>
public sealed record StrengthPoint(DateTime Week, double Index);

public sealed record Milestone(string Icon, string Title, string Detail, double Progress, bool Earned);

public sealed record Split(string LeftName, int Left, string RightName, int Right);


public sealed class InsightsSnapshot
{
    public int Version { get; init; }
    public DateTime Today { get; init; }
    public bool Empty { get; init; }

    /// <summary>No lift in 3+ weeks: windows end at the last lift instead of today, so there's still something to read.</summary>
    public bool Away { get; set; }
    public int DaysSinceLast { get; set; }
    public DateTime WindowEnd { get; set; }
    public bool FewLifts { get; set; }

    public int Score { get; set; }
    public string Headline { get; set; } = "";
    public string Subline { get; set; } = "";
    public List<ScorePart> Parts { get; } = new();

    public List<(string Icon, string Text)> Chips { get; } = new();
    public List<Insight> Tips { get; } = new();

    public List<MuscleStat> Muscles { get; } = new();
    public Split? PushPull { get; set; }
    public Split? UpperLower { get; set; }

    public List<PrTarget> PrTargets { get; } = new();
    public List<Mover> Rising { get; } = new();
    public List<Mover> Slipping { get; } = new();

    public List<StrengthPoint> Strength { get; } = new();
    public int StrengthLifts { get; set; }

    public List<WeekBar> Weeks { get; } = new();
    public double WeeklyAvg { get; set; }
    public int BestWeek { get; set; }
    public int WeekStreak { get; set; }
    public int BestWeekStreak { get; set; }
    public int[] Weekdays { get; } = new int[7];
    public List<(string Name, string Icon, int Count)> TimesOfDay { get; } = new();

    public int RepStrength { get; set; }
    public int RepHypertrophy { get; set; }
    public int RepEndurance { get; set; }

    public List<Milestone> Upcoming { get; } = new();
    public List<Milestone> Earned { get; } = new();

    public (string Title, string Body) TipOfDay { get; set; }
}

/// <summary>
/// Reads your whole history and turns it into things worth doing: muscles you've let slide, lifts that stalled,
/// weights you're ready to raise, PRs within reach, balance, rhythm, milestones.
/// Everything is worked out from the data, so it's always in step with edits and imports.
/// </summary>
public static class InsightsEngine
{
    /// <summary>Always shown in readiness, even before you've trained them (that's the point).</summary>
    public static readonly string[] MajorGroups = { "Chest", "Back", "Shoulders", "Legs", "Biceps", "Triceps", "Abs" };
    private static readonly HashSet<string> PushGroups = new() { "Chest", "Shoulders", "Triceps" };
    private static readonly HashSet<string> PullGroups = new() { "Back", "Biceps", "Forearms" };
    private static readonly HashSet<string> LowerGroups = new() { "Legs", "Calves" };
    private static readonly HashSet<string> UpperGroups = new() { "Chest", "Back", "Shoulders", "Biceps", "Triceps", "Forearms" };

    /// <summary>Starter exercises for a group you haven't trained (or only ever train one way).</summary>
    private static readonly Dictionary<string, string[]> Ideas = new()
    {
        ["Chest"] = new[] { "Bench Press", "Incline Dumbbell Press", "Cable Fly" },
        ["Back"] = new[] { "Lat Pulldown", "Seated Cable Row", "Pull Ups" },
        ["Shoulders"] = new[] { "Overhead Press", "Lateral Raise", "Face Pull" },
        ["Legs"] = new[] { "Squat", "Romanian Deadlift", "Leg Press" },
        ["Biceps"] = new[] { "Dumbbell Curl", "Hammer Curl", "Incline Curl" },
        ["Triceps"] = new[] { "Tricep Pushdown", "Overhead Extension", "Dips" },
        ["Abs"] = new[] { "Plank", "Hanging Leg Raise", "Cable Crunch" },
        ["Calves"] = new[] { "Standing Calf Raise", "Seated Calf Raise" },
        ["Forearms"] = new[] { "Wrist Curl", "Farmer's Carry", "Reverse Curl" },
    };

    public static InsightsSnapshot Build(IReadOnlyList<Workout> workoutsIn, Func<string, ExerciseType> typeOf,
        StatsSnapshot stats, AppState.PrHistory prs, DateTime today, int version)
    {
        today = today.Date;
        var workouts = workoutsIn.Where(w => w.Exercises.Any(e => e.Sets.Count > 0)).OrderBy(w => w.Date).ToList();
        if (workouts.Count == 0 || stats.Records.Count == 0)
            return new InsightsSnapshot { Version = version, Today = today, Empty = true };

        var ins = new InsightsSnapshot { Version = version, Today = today };
        var last = workouts[^1].Date.Date;
        ins.DaysSinceLast = Math.Max(0, (today - last).Days);
        ins.Away = ins.DaysSinceLast > 21;
        ins.FewLifts = workouts.Count < 5;
        var end = ins.Away ? last : today;
        ins.WindowEnd = end;
        var r30 = end.AddDays(-29);
        var p30 = end.AddDays(-59);
        bool Recent(DateTime d) => d.Date >= r30 && d.Date <= end;
        bool Prev(DateTime d) => d.Date >= p30 && d.Date < r30;
        bool Last60(DateTime d) => d.Date >= p30 && d.Date <= end;

        // Sets per muscle group per lift
        var groupSets = new List<(DateTime Day, string Group, int Sets)>();
        foreach (var w in workouts)
            foreach (var e in w.Exercises)
                if (e.Sets.Count > 0) groupSets.Add((w.Date.Date, ExerciseInfo.MuscleGroup(e.Name), e.Sets.Count));

        var tips = new List<Insight>();

        Muscles(ins, groupSets, today, Recent, Prev);
        Balance(ins, groupSets, Recent, tips);
        // After a week off everything is "overdue": the rest card in Rhythm says so once instead
        if (ins.DaysSinceLast < 7) Neglect(ins, groupSets, stats, end, workouts.Count, tips);
        var weekly = Rhythm(ins, workouts, stats, today, end, tips);
        Lifts(ins, stats, prs, end, workouts, tips);
        Strength(ins, stats, end);
        RepZones(ins, stats, Last60, tips);
        Variety(stats, Last60, tips);
        Volume(ins, stats, Recent, Prev, workouts, tips);
        PrNews(ins, prs, today, tips);
        Milestones(ins, workouts, stats, prs);
        Score(ins, stats, groupSets, Recent, weekly, end, today);
        if (ins.Away) WelcomeBack(ins, stats, workouts, tips);

        // One card per exercise (the most important one), best first
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tips.OrderByDescending(t => t.Priority))
            if (t.Exercise == null || seen.Add(t.Exercise)) ins.Tips.Add(t);

        ins.TipOfDay = Evergreen[today.DayOfYear % Evergreen.Length];
        return ins;
    }

    // ── Muscle groups ────────────────────────────────────────────────────

    private static void Muscles(InsightsSnapshot ins, List<(DateTime Day, string Group, int Sets)> gs, DateTime today,
        Func<DateTime, bool> recent, Func<DateTime, bool> prev)
    {
        var trained = gs.Where(x => x.Group is not ("Cardio" or "Other")).Select(x => x.Group).Distinct();
        var groups = MajorGroups.Concat(trained.Where(g => !MajorGroups.Contains(g)).OrderBy(g => g));
        foreach (var g in groups)
        {
            var mine = gs.Where(x => x.Group == g).ToList();
            int? days = mine.Count == 0 ? null : Math.Max(0, (today - mine.Max(x => x.Day)).Days);
            var status = days switch
            {
                null => Readiness.Never,
                <= 1 => Readiness.Recovering,
                <= 4 => Readiness.Ready,
                <= 8 => Readiness.Due,
                _ => Readiness.Overdue
            };
            ins.Muscles.Add(new MuscleStat(g, mine.Where(x => recent(x.Day)).Sum(x => x.Sets),
                mine.Where(x => prev(x.Day)).Sum(x => x.Sets), days, status));
        }
    }

    private static string IsAre(string group) => group.EndsWith('s') ? "are" : "is";
    private static string ThemIt(string group) => group.EndsWith('s') ? "them" : "it";

    private static void Balance(InsightsSnapshot ins, List<(DateTime Day, string Group, int Sets)> gs, Func<DateTime, bool> recent, List<Insight> tips)
    {
        var r = gs.Where(x => recent(x.Day)).ToList();
        int push = r.Where(x => PushGroups.Contains(x.Group)).Sum(x => x.Sets);
        int pull = r.Where(x => PullGroups.Contains(x.Group)).Sum(x => x.Sets);
        int lower = r.Where(x => LowerGroups.Contains(x.Group)).Sum(x => x.Sets);
        int upper = r.Where(x => UpperGroups.Contains(x.Group)).Sum(x => x.Sets);
        if (push + pull > 0) ins.PushPull = new Split("Push", push, "Pull", pull);
        if (lower + upper > 0) ins.UpperLower = new Split("Upper", upper, "Lower", lower);

        if (push + pull >= 20)
        {
            double ratio = push / (double)Math.Max(1, pull);
            if (ratio > 1.5)
                tips.Add(new Insight("scale", Tone.Warn, "Balance", "You push a lot more than you pull",
                    $"{push} push sets vs {pull} pull sets in the last 30 days. Matching them with rows, pulldowns and face pulls keeps your shoulders healthy and your posture solid.", 72));
            else if (ratio < 0.6)
                tips.Add(new Insight("scale", Tone.Info, "Balance", "Pull-heavy lately",
                    $"{pull} pull sets vs {push} push sets in the last 30 days. Not a problem, but a bit more pressing (bench, overhead press, dips) evens things out.", 38));
        }
        int total = upper + lower;
        if (total >= 30 && lower / (double)total < 0.2)
            tips.Add(new Insight("scale", Tone.Warn, "Balance", "Legs are getting left behind",
                $"Only {Math.Round(100.0 * lower / total)}% of your sets in the last 30 days were lower body. Your legs are about half your muscle, and 1–2 leg days a week makes a big difference.", 74));
    }

    private static void Neglect(InsightsSnapshot ins, List<(DateTime Day, string Group, int Sets)> gs, StatsSnapshot stats, DateTime end, int totalLifts, List<Insight> tips)
    {
        var since90 = end.AddDays(-89);
        foreach (var m in ins.Muscles)
        {
            if (m.Group is "Calves" or "Forearms") continue; // small stuff: shown in readiness, not nagged about
            if (m.DaysSince == null)
            {
                if (totalLifts >= 8 && Ideas.TryGetValue(m.Group, out var idea))
                    tips.Add(new Insight("alert", Tone.Info, "Missing", $"No {m.Group.ToLowerInvariant()} work yet",
                        $"You haven't logged anything that trains {ThemIt(m.Group)}. A couple of sets of {idea[0]} or {idea[1]} a week covers it.", m.Group == "Abs" ? 34 : 58));
                continue;
            }

            var days = gs.Where(x => x.Group == m.Group && x.Day >= since90 && x.Day <= end).Select(x => x.Day).Distinct().OrderBy(d => d).ToList();
            int sessionsEver = gs.Where(x => x.Group == m.Group).Select(x => x.Day).Distinct().Count();
            double? usual = null;
            if (days.Count >= 4)
            {
                var gaps = days.Zip(days.Skip(1), (a, b) => (b - a).TotalDays).OrderBy(x => x).ToList();
                usual = gaps[gaps.Count / 2];
            }

            int d = m.DaysSince.Value;
            bool overdue = usual is { } u ? d >= Math.Max(8, Math.Ceiling(u * 1.75)) : sessionsEver >= 3 && d >= 14;
            if (!overdue) continue;

            var top = stats.ExerciseNames.Where(n => ExerciseInfo.MuscleGroup(n) == m.Group)
                .OrderByDescending(n => stats.Summaries[n].Count).Take(2).ToList();
            var suggest = top.Count switch
            {
                2 => $" {top[0]} or {top[1]} would hit {ThemIt(m.Group)}.",
                1 => $" {top[0]} would hit {ThemIt(m.Group)}.",
                _ => ""
            };
            var usualText = usual is { } uu ? $" You usually train {ThemIt(m.Group)} every {Math.Max(1, Math.Round(uu))} days." : "";
            tips.Add(new Insight("clock", d >= 14 ? Tone.Alert : Tone.Warn, "Overdue", $"{m.Group} {IsAre(m.Group)} overdue",
                $"Last trained {d} days ago.{usualText}{suggest}", 80 + Math.Min(15, d / 2)));
        }
    }

    // ── Lifts: plateaus, slipping, close to a PR, ready to go heavier, dropped ──

    private static void Lifts(InsightsSnapshot ins, StatsSnapshot stats, AppState.PrHistory prs, DateTime end, List<Workout> workouts, List<Insight> tips)
    {
        var recentCut = end.AddDays(-29);
        var cut60 = end.AddDays(-59);
        var cut90 = end.AddDays(-89);
        int liftsLast30 = workouts.Count(w => w.Date.Date >= recentCut && w.Date.Date <= end);
        var lastPr = prs.Events.GroupBy(e => e.Exercise, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(e => e.Date), StringComparer.OrdinalIgnoreCase);

        var setsByDay = stats.Records.ToLookup(r => (r.Exercise, r.Date.Date));
        var targets = new List<(int Sessions, PrTarget T)>();
        int closeCount = 0, readyCount = 0, plateauCount = 0, slipCount = 0, droppedCount = 0;

        // Most-done first, so the limits keep the lifts you care about
        foreach (var name in stats.ExerciseNames.OrderByDescending(n => stats.Summaries[n].Count))
        {
            var type = stats.Types[name];
            var ses = stats.Summaries[name].Where(s => s.Date <= end).ToList();
            if (ses.Count == 0) continue;
            var lastS = ses[^1];
            bool current = lastS.Date >= recentCut;
            int sessions60 = ses.Count(s => s.Date >= cut60);

            if (type == ExerciseType.Weight && ses.Any(s => s.MaxEstimated1RM > 0))
            {
                // Running best (estimated 1-rep max per day) and the session it happened in
                double best = 0; int prIdx = 0;
                for (int i = 0; i < ses.Count; i++)
                    if (ses[i].MaxEstimated1RM > best + 0.05) { best = ses[i].MaxEstimated1RM; prIdx = i; }
                var bestS = ses[prIdx];
                int sinceCount = ses.Count - 1 - prIdx;

                if (current && best > 0)
                {
                    double ratio = lastS.MaxEstimated1RM / best;
                    var next = PrBar.NextStep(bestS.BestSet1RMWeight);
                    var first = bestS.BestSet1RMWeight > 0 ? $"{ExerciseInfo.Num(bestS.BestSet1RMWeight)} × {PrBar.RepsToBeat(best, bestS.BestSet1RMWeight)}" : "";
                    // The 5 lb step only makes sense when it still leaves a real set (on light dumbbells it's a huge jump)
                    var nextReps = PrBar.RepsToBeat(best, next);
                    string? second = nextReps is >= 3 and <= 20 ? $"{ExerciseInfo.Num(next)} × {nextReps}" : null;
                    // Only PRs still to beat: if the last session set (or tied) the best, there's nothing close about it
                    if (sessions60 >= 2 && bestS.BestSet1RMWeight > 0 && sinceCount > 0 && ratio < 1)
                        targets.Add((sessions60, new PrTarget(name, type, $"{ExerciseInfo.Num(bestS.BestSet1RMWeight)} × {bestS.BestSet1RMReps}",
                            Math.Min(1, ratio), first, second, lastPr.TryGetValue(name, out var lp) ? lp : null,
                            $"Last time {ExerciseInfo.Num(lastS.BestSet1RMWeight)} × {lastS.BestSet1RMReps}")));

                    // 1. Close to a PR (and didn't just set one)
                    if (sinceCount > 0 && ratio >= 0.95 && closeCount < 2)
                    {
                        closeCount++;
                        tips.Add(new Insight("target", Tone.Gold, "PR in reach", $"{name}: {Math.Max(1, Math.Round((1 - ratio) * 100))}% off your best",
                            $"Your last session got within striking distance of {ExerciseInfo.Num(bestS.BestSet1RMWeight)} × {bestS.BestSet1RMReps}. Beat it with {first}{(second != null ? $" or {second}" : "")}.", 66, name));
                        continue;
                    }

                    // 2. Slipping: the last 3 sessions are clearly below the 3 before them
                    if (ses.Count >= 6 && sinceCount >= 3 && slipCount < 2)
                    {
                        double recentAvg = ses.TakeLast(3).Average(s => s.MaxEstimated1RM);
                        double beforeAvg = ses.SkipLast(3).TakeLast(3).Average(s => s.MaxEstimated1RM);
                        if (beforeAvg > 0 && recentAvg < beforeAvg * 0.95)
                        {
                            slipCount++;
                            tips.Add(new Insight("trend-down", Tone.Alert, "Slipping", $"{name} is trending down",
                                $"Your last 3 sessions averaged {Math.Round((1 - recentAvg / beforeAvg) * 100)}% below the 3 before. Sleep, food and stress show up here first. A lighter week often brings it right back.", 70, name));
                            continue;
                        }
                    }

                    // 3. Plateau: no new best in a while, but still doing it
                    if (ses.Count >= 6 && sessions60 >= 3 && sinceCount >= 4 && (end - bestS.Date).TotalDays >= 21 && plateauCount < 3)
                    {
                        plateauCount++;
                        var typicalReps = ses.TakeLast(4).Average(s => s.BestSet1RMReps);
                        var fix = typicalReps >= 8
                            ? "Try 3–4 weeks of heavier sets in the 4–6 rep range, then come back to higher reps."
                            : "Try 3–4 weeks of lighter sets of 8–12 to build volume, then test heavy again.";
                        tips.Add(new Insight("plateau", Tone.Warn, "Plateau", $"{name} has stalled",
                            $"No new best in {sinceCount} sessions (since {bestS.Date:MMM d}). {fix} Swapping in a close variation works too.", 62 + Math.Min(8, sinceCount), name));
                        continue;
                    }
                }

                // 4. Ready to go heavier: every set at the working weight hit 12+ reps
                if (current && readyCount < 3 && Ready(setsByDay, name, lastS.Date) is { } ready)
                {
                    readyCount++;
                    var step = ExerciseInfo.MuscleGroup(name) == "Legs" && ready.Weight >= 200 ? 10 : 5;
                    tips.Add(new Insight("arrow-up", Tone.Good, "Level up", $"Ready to go heavier on {name}",
                        $"You did {ExerciseInfo.Num(ready.Weight)} × {string.Join(", ", ready.Reps)} last time. Move up to {ExerciseInfo.Num(ready.Weight + step)} and aim for 8–10 reps.", 56, name));
                    continue;
                }
            }
            else if (type == ExerciseType.Reps && current && ses.Count >= 3)
            {
                int bestReps = ses.Max(s => s.MaxReps);
                if (sessions60 >= 2 && bestReps > 0 && lastS.MaxReps < bestReps)
                    targets.Add((sessions60, new PrTarget(name, type, $"{bestReps} reps", Math.Min(1, lastS.MaxReps / (double)bestReps),
                        $"{bestReps + 1} reps", null, lastPr.TryGetValue(name, out var lp) ? lp : null, $"Last time {lastS.MaxReps} reps")));
                if (lastS.MaxReps >= 20 && readyCount < 3)
                {
                    readyCount++;
                    tips.Add(new Insight("arrow-up", Tone.Good, "Level up", $"Make {name} harder",
                        $"Sets of {lastS.MaxReps} mean it's become endurance work. Add weight (a vest or a dumbbell) or a slower tempo to keep it building strength.", 48, name));
                    continue;
                }
            }

            // 5. Dropped: a regular you stopped doing while still lifting
            if (!ins.Away && ses.Count >= 8 && lastS.Date < end.AddDays(-45) && lastS.Date >= cut90.AddDays(-90)
                && liftsLast30 >= 4 && droppedCount < 2 && type != ExerciseType.Cardio && type != ExerciseType.Stairs)
            {
                droppedCount++;
                tips.Add(new Insight("history", Tone.Info, "Dropped", $"Haven't done {name} since {lastS.Date:MMM d}",
                    $"You did it {ses.Count} times before that. If you dropped it on purpose, ignore this. Otherwise add it back to a routine.", 20, name));
            }
        }

        // Closest to beating first
        ins.PrTargets.AddRange(targets.OrderByDescending(t => t.T.Closeness).ThenByDescending(t => t.Sessions).Take(6).Select(t => t.T));

        // Movers: the last 90 days of each lift, compared to where it started
        var movers = new List<Mover>();
        foreach (var name in stats.ExerciseNames)
        {
            var type = stats.Types[name];
            if (type is not (ExerciseType.Weight or ExerciseType.Reps)) continue;
            var all = stats.Summaries[name].Where(s => s.Date <= end).ToList();
            var win = all.Where(s => s.Date >= cut90).ToList();
            if (win.Count < 3) continue;
            Func<ExerciseSummary, double> val = type == ExerciseType.Weight ? s => s.MaxEstimated1RM : s => s.MaxReps;
            var before = all.LastOrDefault(s => s.Date < cut90);
            var series = (before != null ? new[] { before }.Concat(win) : win).Select(val).ToList();
            if (series.Count(v => v > 0) < 3) continue;
            double start = series[0], now = series.TakeLast(2).Max();
            if (start <= 0) continue;
            double change = (now - start) / start;
            var unit = type == ExerciseType.Weight ? "lbs" : "reps";
            movers.Add(new Mover(name, type, change, ExerciseInfo.Num(Math.Round(start)), ExerciseInfo.Num(Math.Round(now)), unit,
                series.TakeLast(14).ToArray()));
        }
        ins.Rising.AddRange(movers.Where(m => m.ChangePct > 0.01).OrderByDescending(m => m.ChangePct).Take(5));
        ins.Slipping.AddRange(movers.Where(m => m.ChangePct < -0.01).OrderBy(m => m.ChangePct).Take(5));
    }

    /// <summary>Working weight (heaviest used for 2+ sets) where every set hit 12+ reps.</summary>
    private static (double Weight, List<int> Reps)? Ready(ILookup<(string, DateTime), FlatSet> setsByDay, string name, DateTime day)
    {
        var sets = setsByDay[(name, day.Date)].Where(r => r.Weight > 0 && r.Reps > 0).ToList();
        var working = sets.GroupBy(r => r.Weight).Where(g => g.Count() >= 2).OrderByDescending(g => g.Key).FirstOrDefault();
        if (working == null || sets.Any(r => r.Weight > working.Key)) return null;
        var reps = working.Select(r => r.Reps).ToList();
        return reps.Min() >= 12 ? (working.Key, reps) : null;
    }

    // ── Overall strength ─────────────────────────────────────────────────

    /// <summary>
    /// One line for all your weighted lifts, week by week. Each lift's level is its best est. 1-rep max over the last
    /// 4 weeks; each week moves the line by the average change of the lifts you did in both weeks. So starting a new
    /// exercise, or dropping one, doesn't make the line jump. Only real strength changes move it.
    /// </summary>
    private static void Strength(InsightsSnapshot ins, StatsSnapshot stats, DateTime end)
    {
        static DateTime WeekOf(DateTime d) => d.Date.AddDays(-(int)d.DayOfWeek);
        var lifts = stats.ExerciseNames
            .Where(n => stats.Types[n] == ExerciseType.Weight)
            .Select(n => stats.Summaries[n].Where(x => x.MaxEstimated1RM > 0 && x.Date.Date <= end)
                .Select(x => (Week: WeekOf(x.Date), Value: x.MaxEstimated1RM)).ToList())
            .Where(l => l.Count >= 2)
            .ToList();
        if (lifts.Count == 0) return;

        var first = lifts.Min(l => l.Min(x => x.Week));
        var last = WeekOf(end);
        if ((last - first).TotalDays < 21) return; // needs a few weeks to be a line

        // Best per lift per week, so each week's 4-week level is 4 lookups
        var weekly = lifts.Select(l => l.GroupBy(x => x.Week).ToDictionary(g => g.Key, g => g.Max(x => x.Value))).ToList();
        double index = 100;
        Dictionary<int, double>? prev = null;
        for (var w = first; w <= last; w = w.AddDays(7))
        {
            var level = new Dictionary<int, double>();
            for (int i = 0; i < weekly.Count; i++)
            {
                double best = 0;
                for (int k = 0; k < 4; k++)
                    if (weekly[i].TryGetValue(w.AddDays(-7 * k), out var v) && v > best) best = v;
                if (best > 0) level[i] = best;
            }
            if (prev != null)
            {
                var both = level.Keys.Where(prev.ContainsKey).ToList();
                if (both.Count > 0) index *= Math.Exp(both.Average(k => Math.Log(level[k] / prev[k])));
            }
            ins.Strength.Add(new StrengthPoint(w, index));
            prev = level;
        }
        ins.StrengthLifts = lifts.Count;
    }

    // ── Rhythm: weeks, weekdays, time of day ─────────────────────────────

    private static double Rhythm(InsightsSnapshot ins, List<Workout> workouts, StatsSnapshot stats, DateTime today, DateTime end, List<Insight> tips)
    {
        static DateTime WeekOf(DateTime d) => d.Date.AddDays(-(int)d.DayOfWeek); // Sunday start, like the calendar
        var first = WeekOf(workouts[0].Date);
        var endWeek = WeekOf(end);
        var thisWeek = WeekOf(today);
        var byWeek = workouts.GroupBy(w => WeekOf(w.Date)).ToDictionary(g => g.Key, g => g.ToList());

        for (int i = 11; i >= 0; i--)
        {
            var ws = endWeek.AddDays(-7 * i);
            var list = byWeek.TryGetValue(ws, out var l) ? l : new();
            ins.Weeks.Add(new WeekBar(ws, list.Count, list.Sum(w => w.Exercises.Sum(e => e.Sets.Count)), ws == thisWeek));
        }
        var counted = ins.Weeks.Where(w => w.Start >= first).ToList();
        ins.WeeklyAvg = counted.Count > 0 ? counted.Average(w => w.Lifts) : 0;
        ins.BestWeek = byWeek.Count > 0 ? byWeek.Max(kv => kv.Value.Count) : 0;

        // Week streaks (a week counts with at least one lift; this week doesn't break it until it's over)
        int streak = 0;
        var wk = byWeek.ContainsKey(thisWeek) ? thisWeek : thisWeek.AddDays(-7);
        while (byWeek.ContainsKey(wk)) { streak++; wk = wk.AddDays(-7); }
        ins.WeekStreak = streak;
        int bestStreak = 0, run = 0;
        for (var w = first; w <= thisWeek; w = w.AddDays(7))
        {
            if (byWeek.ContainsKey(w)) { run++; bestStreak = Math.Max(bestStreak, run); } else run = 0;
        }
        ins.BestWeekStreak = bestStreak;

        // Habits over the last 6 months of training
        var habit = workouts.Where(w => w.Date.Date > end.AddDays(-182)).ToList();
        foreach (var w in habit) ins.Weekdays[(int)w.Date.DayOfWeek]++;
        // Lifts added later from the calendar get noon: they'd skew time of day, so they're left out
        var timed = habit.Where(w => w.Date.TimeOfDay != TimeSpan.FromHours(12)).Select(w => w.Date.Hour).ToList();
        ins.TimesOfDay.Add(("Morning", "sunrise", timed.Count(h => h >= 4 && h < 12)));
        ins.TimesOfDay.Add(("Afternoon", "sun", timed.Count(h => h >= 12 && h < 17)));
        ins.TimesOfDay.Add(("Evening", "sunset", timed.Count(h => h >= 17 && h < 21)));
        ins.TimesOfDay.Add(("Night", "moon", timed.Count(h => h >= 21 || h < 4)));

        // Your usual pace: the 8 full weeks before this one
        var usualWeeks = Enumerable.Range(1, 8).Select(i => thisWeek.AddDays(-7 * i)).Where(w => w >= first).ToList();
        double usual = usualWeeks.Count > 0 ? usualWeeks.Average(w => byWeek.TryGetValue(w, out var l) ? l.Count : 0) : 0;
        int thisCount = byWeek.TryGetValue(thisWeek, out var tw) ? tw.Count : 0;

        if (!ins.Away)
        {
            // Longer gap than usual between lifts
            var recentDays = workouts.Where(w => w.Date.Date > today.AddDays(-90)).Select(w => w.Date.Date).Distinct().OrderBy(d => d).ToList();
            if (recentDays.Count >= 4 && ins.DaysSinceLast >= 4)
            {
                var avgGap = (recentDays[^1] - recentDays[0]).TotalDays / (recentDays.Count - 1);
                if (ins.DaysSinceLast >= Math.Max(4, avgGap * 2))
                {
                    var pace = avgGap < 1.6 ? "almost every day" : $"every {Math.Round(avgGap)} days or so";
                    // A week+ off: every group is due, so name the ones that have waited longest
                    var waited = ins.DaysSinceLast >= 7
                        ? ins.Muscles.Where(m => m.DaysSince != null && MajorGroups.Contains(m.Group)).OrderByDescending(m => m.DaysSince).Take(2).Select(m => m.Group.ToLowerInvariant()).ToList()
                        : new List<string>();
                    var start = waited.Count == 2 ? $" Everything's rested. {char.ToUpper(waited[0][0]) + waited[0][1..]} and {waited[1]} have waited longest, so start there." : " Rest is good, but don't let it turn into a break.";
                    tips.Add(new Insight("hourglass", ins.DaysSinceLast >= 10 ? Tone.Alert : Tone.Warn, "Rest", $"{ins.DaysSinceLast} days since your last lift",
                        $"You usually lift {pace}.{start}", 92));
                }
            }

            bool restCard = tips.Any(t => t.Tag == "Rest");
            if (today.DayOfWeek >= DayOfWeek.Wednesday && thisCount == 0 && usual >= 1.5 && !restCard)
                tips.Add(new Insight("calendar", Tone.Info, "This week", "No lifts yet this week",
                    $"You usually get about {Math.Round(usual)} in. Even a short session keeps your {(streak > 1 ? $"{streak}-week streak" : "rhythm")} going.", 64));
            else if (thisCount >= 3 && thisCount >= usual + 1)
                tips.Add(new Insight("zap", Tone.Good, "This week", $"Big week: {thisCount} lifts already",
                    $"That's above your usual {usual:0.#}. Keep an eye on recovery: sleep and protein do the building.", 30));

            if (streak >= 3)
                tips.Add(new Insight("flame", Tone.Good, "Streak", $"{streak} weeks in a row",
                    streak >= ins.BestWeekStreak ? "That's your longest streak ever. Keep it alive this week." : $"Your record is {ins.BestWeekStreak}. Keep stacking weeks.", 32));
        }
        return usual;
    }

    // ── Rep ranges, variety, volume ──────────────────────────────────────

    private static void RepZones(InsightsSnapshot ins, StatsSnapshot stats, Func<DateTime, bool> last60, List<Insight> tips)
    {
        var sets = stats.Records.Where(r => r.Type == ExerciseType.Weight && r.Reps > 0 && last60(r.Date)).ToList();
        ins.RepStrength = sets.Count(r => r.Reps <= 5);
        ins.RepHypertrophy = sets.Count(r => r.Reps is >= 6 and <= 12);
        ins.RepEndurance = sets.Count(r => r.Reps >= 13);
        int n = sets.Count;
        if (n < 40) return;
        if (ins.RepHypertrophy >= n * 0.85)
            tips.Add(new Insight("dumbbell", Tone.Info, "Rep ranges", "Mix in some heavy sets",
                $"{Math.Round(100.0 * ins.RepHypertrophy / n)}% of your sets are 6–12 reps. A heavy day of 3–5 reps on your big lifts builds strength that carries over to everything else.", 28));
        else if (ins.RepStrength >= n * 0.5)
            tips.Add(new Insight("dumbbell", Tone.Info, "Rep ranges", "Lots of heavy, low-rep work",
                $"{Math.Round(100.0 * ins.RepStrength / n)}% of your sets are 5 reps or fewer. Adding some 8–12 rep work builds muscle and gives your joints a break.", 28));
        else if (ins.RepEndurance >= n * 0.4)
            tips.Add(new Insight("dumbbell", Tone.Info, "Rep ranges", "Try going heavier",
                $"{Math.Round(100.0 * ins.RepEndurance / n)}% of your sets are 13+ reps. Heavier weight for 6–12 reps grows strength and size faster.", 28));
    }

    private static void Variety(StatsSnapshot stats, Func<DateTime, bool> last60, List<Insight> tips)
    {
        int count = 0;
        var recent = stats.Records.Where(r => last60(r.Date)).GroupBy(r => ExerciseInfo.MuscleGroup(r.Exercise))
            .ToDictionary(g => g.Key, g => (Sets: g.Count(), Names: g.Select(r => r.Exercise).Distinct().ToList()));
        foreach (var g in MajorGroups)
        {
            if (!recent.TryGetValue(g, out var mine)) continue;
            var names = mine.Names;
            if (mine.Sets < 12 || names.Count != 1 || !Ideas.TryGetValue(g, out var ideas)) continue;
            var alt = ideas.FirstOrDefault(i => !string.Equals(i, names[0], StringComparison.OrdinalIgnoreCase)) ?? ideas[0];
            tips.Add(new Insight("shuffle", Tone.Info, "Variety", $"All your {g.ToLowerInvariant()} work is {names[0]}",
                $"A second exercise hits {ThemIt(g)} from another angle. Something like {alt} alongside it fills the gaps.", 22));
            if (++count >= 2) break;
        }
    }

    private static void Volume(InsightsSnapshot ins, StatsSnapshot stats, Func<DateTime, bool> recent, Func<DateTime, bool> prev, List<Workout> workouts, List<Insight> tips)
    {
        double Vol(Func<DateTime, bool> inWin) => stats.Records.Where(r => r.Type == ExerciseType.Weight && inWin(r.Date)).Sum(r => r.Weight * r.Reps);
        double now = Vol(recent), before = Vol(prev);
        if (before >= 5000 && !ins.Away)
        {
            double ch = (now - before) / before;
            if (ch >= 0.15)
                tips.Add(new Insight("trend-up", Tone.Good, "Volume", $"Volume is up {Math.Round(ch * 100)}%",
                    $"{now:N0} lbs in the last 30 days vs {before:N0} the 30 before. More work, more gains. Just keep recovery in step.", 26));
            else if (ch <= -0.2)
                tips.Add(new Insight("trend-down", Tone.Info, "Volume", $"Volume is down {Math.Round(-ch * 100)}%",
                    $"{now:N0} lbs in the last 30 days vs {before:N0} the 30 before. Fine for a planned light stretch. If not, adding a set to your main lifts brings it back.", 44));
        }

        var recentLifts = workouts.Where(w => recent(w.Date)).ToList();
        if (recentLifts.Count >= 4)
        {
            double avgSets = recentLifts.Average(w => w.Exercises.Sum(e => e.Sets.Count));
            if (avgSets > 32)
                tips.Add(new Insight("timer", Tone.Info, "Sessions", $"Long sessions: {avgSets:0} sets on average",
                    "Effort drops off late in a long lift. Trimming a few junk sets, or splitting into more days, keeps every set worth it.", 18));
        }
    }

    private static void PrNews(InsightsSnapshot ins, AppState.PrHistory prs, DateTime today, List<Insight> tips)
    {
        var recent = prs.Events.Where(e => e.Date.Date > today.AddDays(-30)).ToList();
        if (recent.Count == 0) return;
        var names = recent.Select(e => e.Exercise).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var list = names.Count switch
        {
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{string.Join(", ", names.Take(Math.Min(3, names.Count - 1)))}{(names.Count > 4 ? $" and {names.Count - 3} more" : $" and {names[^1]}")}"
        };
        tips.Add(new Insight("trophy", Tone.Gold, "PRs", $"{recent.Count} PR{(recent.Count == 1 ? "" : "s")} in the last 30 days",
            $"New bests on {list}. Whatever you're doing is working.", 50));
    }

    private static void WelcomeBack(InsightsSnapshot ins, StatsSnapshot stats, List<Workout> workouts, List<Insight> tips)
    {
        var end = ins.WindowEnd;
        var main = stats.ExerciseNames.Where(n => stats.Types[n] == ExerciseType.Weight && ExerciseInfo.MuscleGroup(n) is "Chest" or "Back" or "Legs" or "Shoulders")
            .Select(n => (Name: n, S: stats.Summaries[n].Where(s => s.Date >= end.AddDays(-60) && s.MaxWeight > 0).ToList()))
            .Where(x => x.S.Count > 0).OrderByDescending(x => x.S.Count).Take(5)
            .OrderByDescending(x => x.S[^1].MaxWeight).FirstOrDefault(); // a main lift people know their numbers on
        var example = "";
        if (main.Name != null)
        {
            var w = main.S[^1].MaxWeight;
            var easy = Math.Max(5, Math.Round(w * 0.85 / 5) * 5);
            example = $" For example, {main.Name} at {ExerciseInfo.Num(easy)} instead of {ExerciseInfo.Num(w)}.";
        }
        tips.Add(new Insight("play", Tone.Info, "Welcome back", $"It's been {ins.DaysSinceLast} days",
            $"Ease back in at about 80–90% of your old weights for the first week or two, then build up.{example} Strength comes back faster than it took to build.", 100));
    }

    // ── Score ────────────────────────────────────────────────────────────

    private static void Score(InsightsSnapshot ins, StatsSnapshot stats, List<(DateTime Day, string Group, int Sets)> gs,
        Func<DateTime, bool> recent, double usual, DateTime end, DateTime today)
    {
        // Consistency: lifts per week over the last 4 weeks vs your usual (or 3/week to start)
        var liftDays = gs.Select(x => x.Day).Distinct().ToList();
        double perWeek = liftDays.Count(d => d > today.AddDays(-28) && d <= today) / 4.0;
        double goal = Math.Max(2, usual > 0 ? usual : 3);
        int consistency = Pct(perWeek / goal);

        // Balance: how evenly your sets spread across the big groups (arms counted together)
        var buckets = new Dictionary<string, int> { ["Chest"] = 0, ["Back"] = 0, ["Shoulders"] = 0, ["Legs"] = 0, ["Arms"] = 0 };
        foreach (var x in gs.Where(x => recent(x.Day)))
        {
            var b = x.Group is "Biceps" or "Triceps" or "Forearms" ? "Arms" : x.Group == "Calves" ? "Legs" : x.Group;
            if (buckets.ContainsKey(b)) buckets[b] += x.Sets;
        }
        int total = buckets.Values.Sum();
        double entropy = 0;
        foreach (var v in buckets.Values.Where(v => v > 0))
        {
            double p = v / (double)total;
            entropy -= p * Math.Log(p);
        }
        int balance = total == 0 ? 0 : Pct(entropy / Math.Log(buckets.Count) * 1.08);
        var weakest = total == 0 ? null : buckets.OrderBy(kv => kv.Value).First().Key;

        // Progress: share of your current lifts that set a new best (or are trending up) in the last 60 days
        int up = 0, n = 0;
        foreach (var name in stats.ExerciseNames.Where(nm => stats.Types[nm] == ExerciseType.Weight))
        {
            var all = stats.Summaries[name].Where(s => s.Date <= end).ToList();
            var win = all.Where(s => s.Date >= end.AddDays(-59)).ToList();
            if (win.Count < 3) continue;
            n++;
            var priorBest = all.Where(s => s.Date < end.AddDays(-59)).Select(s => s.MaxEstimated1RM).DefaultIfEmpty(0).Max();
            bool newBest = priorBest > 0 && win.Max(s => s.MaxEstimated1RM) > priorBest + 0.05;
            if (newBest || StatsEngine.TrendDirection(win.Select(s => s.MaxEstimated1RM).ToArray()) == "up") up++;
        }
        int progress = n == 0 ? 50 : Pct(up / (double)n * 1.15);

        // Recency: fresh within 3 days, fading to nothing at 3 weeks
        int recency = Pct(ins.DaysSinceLast <= 3 ? 1 : 1 - (ins.DaysSinceLast - 3) / 18.0);

        ins.Parts.Add(new ScorePart("Consistency", consistency, $"{perWeek:0.#} lifts/wk vs {(usual > 0 ? $"your usual {usual:0.#}" : "a goal of 3")}"));
        ins.Parts.Add(new ScorePart("Progress", progress, n == 0 ? "Not enough recent lifts yet" : $"{up} of {n} lifts improving"));
        ins.Parts.Add(new ScorePart("Balance", balance, total == 0 ? "No sets in the last 30 days" : balance >= 85 ? "Nice even spread" : $"Lightest on {weakest!.ToLowerInvariant()}"));
        ins.Parts.Add(new ScorePart("Recency", recency, ins.DaysSinceLast switch { 0 => "Lifted today", 1 => "Lifted yesterday", var d => $"{d} days since your last lift" }));

        ins.Score = (int)Math.Round(consistency * 0.32 + progress * 0.26 + balance * 0.2 + recency * 0.22);

        if (ins.Away)
        {
            ins.Headline = "Welcome back";
            ins.Subline = $"Your last lift was {ins.DaysSinceLast} days ago. Below is where you left off. One lift gets everything moving again.";
        }
        else if (ins.FewLifts)
        {
            ins.Headline = "Just getting started";
            ins.Subline = "Log a few more lifts and these get sharper. Here's what we can see so far.";
        }
        else
        {
            ins.Headline = ins.Score switch
            {
                >= 85 => "On fire",
                >= 70 => "Strong form",
                >= 55 => "Solid, with room to grow",
                >= 40 => "Losing a little steam",
                _ => "Time to refocus"
            };
            var low = ins.Parts.MinBy(p => p.Value)!;
            ins.Subline = low.Value >= 80
                ? "Every part of your training is in good shape. Keep doing what you're doing."
                : low.Value >= 65
                ? $"Great shape overall. {low.Name} has the most room to grow."
                : low.Name switch
                {
                    "Consistency" => "Showing up more often is your biggest lever right now.",
                    "Progress" => "Your lifts have flattened out. The Focus Areas below show where to push.",
                    "Balance" => $"Your training leans away from {weakest?.ToLowerInvariant()}. Evening that out is the quickest win.",
                    _ => "A lift soon keeps the momentum going."
                };
        }

        // Quick-glance chips
        if (ins.WeekStreak >= 2) ins.Chips.Add(("flame", $"{ins.WeekStreak}-week streak"));
        var thisWeek = ins.Weeks.LastOrDefault(w => w.IsCurrent);
        if (thisWeek != null) ins.Chips.Add(("calendar", $"{thisWeek.Lifts} lift{(thisWeek.Lifts == 1 ? "" : "s")} this week"));
        if (ins.WeeklyAvg > 0) ins.Chips.Add(("chart", $"{ins.WeeklyAvg:0.#}/wk average"));
    }

    private static int Pct(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 100);

    // ── Milestones ───────────────────────────────────────────────────────

    private static readonly int[] WorkoutSteps = { 10, 25, 50, 75, 100, 150, 200, 250, 300, 400, 500, 750, 1000, 1500, 2000 };
    private static readonly double[] VolumeSteps = { 50_000, 100_000, 250_000, 500_000, 1_000_000, 2_000_000, 3_000_000, 5_000_000, 7_500_000, 10_000_000, 20_000_000 };
    private static readonly int[] SetSteps = { 250, 500, 1000, 2500, 5000, 7500, 10000, 15000, 20000 };
    private static readonly int[] PrSteps = { 5, 10, 25, 50, 100, 200, 300, 500, 1000 };
    private static readonly double[] Plates = { 95, 135, 185, 225, 275, 315, 365, 405, 455, 495, 545, 585, 635 };

    private static void Milestones(InsightsSnapshot ins, List<Workout> workouts, StatsSnapshot stats, AppState.PrHistory prs)
    {
        void Ladder(string icon, double have, IEnumerable<double> steps, Func<double, string> title, Func<double, string> detail)
        {
            var list = steps.ToList();
            var earned = list.LastOrDefault(s => have >= s);
            if (earned > 0) ins.Earned.Add(new Milestone(icon, title(earned), "", 1, true));
            var next = list.FirstOrDefault(s => have < s);
            if (next > 0) ins.Upcoming.Add(new Milestone(icon, title(next), detail(next), have / next, false));
        }

        Ladder("calendar", workouts.Count, WorkoutSteps.Select(x => (double)x), s => $"{s:N0} workouts", s => $"{s - workouts.Count:N0} to go · {workouts.Count:N0} done");
        Ladder("layers", stats.TotalVolume, VolumeSteps, s => $"{Short(s)} lbs lifted", s => $"{Short(s - stats.TotalVolume)} to go · {Short(stats.TotalVolume)} so far");
        Ladder("hash", stats.TotalSets, SetSteps.Select(x => (double)x), s => $"{s:N0} sets", s => $"{s - stats.TotalSets:N0} to go");
        Ladder("trophy", prs.Events.Count, PrSteps.Select(x => (double)x), s => $"{s:N0} PRs", s => $"{s - prs.Events.Count:N0} to go · {prs.Events.Count} so far");

        // Plate clubs on the big barbell lifts (heaviest weight actually lifted)
        var big = new (string Label, Func<string, bool> Match)[]
        {
            ("Bench", n => n.Contains("bench press") && !n.Contains("dumbbell") && !n.Contains("close grip") && !n.Contains("incline") && !n.Contains("decline")),
            ("Squat", n => n.Contains("squat") && !n.Contains("goblet") && !n.Contains("split") && !n.Contains("bulgarian") && !n.Contains("hack") && !n.Contains("dumbbell")),
            ("Deadlift", n => n.Contains("deadlift") && !n.Contains("romanian") && !n.Contains("stiff") && !n.Contains("dumbbell") && !n.Contains("rdl")),
            ("Overhead Press", n => (n.Contains("overhead press") || n.Contains("military press")) && !n.Contains("dumbbell") && !n.Contains("machine")),
        };
        var heaviest = new Dictionary<string, (string Exercise, double W, int Reps)>();
        foreach (var (label, match) in big)
        {
            var names = stats.ExerciseNames.Where(n => stats.Types[n] == ExerciseType.Weight && match(n.ToLowerInvariant())).ToHashSet();
            if (names.Count == 0) continue;
            var best = stats.Records.Where(r => r.Weight > 0 && r.Reps > 0 && names.Contains(r.Exercise))
                .OrderByDescending(r => r.Weight).ThenByDescending(r => r.Reps).FirstOrDefault();
            if (best == null) continue;
            heaviest[label] = (best.Exercise, best.Weight, best.Reps);
            var earned = Plates.LastOrDefault(p => best.Weight >= p);
            if (earned > 0) ins.Earned.Add(new Milestone("medal", $"{ExerciseInfo.Num(earned)} {label}", "", 1, true));
            var next = Plates.FirstOrDefault(p => best.Weight < p);
            if (next > 0)
                ins.Upcoming.Add(new Milestone("dumbbell", $"{ExerciseInfo.Num(next)} lb {label}", $"Best {ExerciseInfo.Num(best.Weight)} × {best.Reps} · {ExerciseInfo.Num(next - best.Weight)} to go", best.Weight / next, false));
        }
        if (heaviest.Count == 0)
        {
            // No barbell staples: round-number goals on your two most-done weight lifts
            foreach (var name in stats.ExerciseNames.Where(n => stats.Types[n] == ExerciseType.Weight).OrderByDescending(n => stats.Summaries[n].Count).Take(2))
            {
                var w = stats.Summaries[name].Max(s => s.MaxWeight);
                if (w <= 0) continue;
                var stepSize = w < 100 ? 10 : 25;
                var next = Math.Floor(w / stepSize) * stepSize + stepSize;
                ins.Upcoming.Add(new Milestone("dumbbell", $"{ExerciseInfo.Num(next)} lb {name}", $"Best {ExerciseInfo.Num(w)} · {ExerciseInfo.Num(next - w)} to go", w / next, false));
            }
        }
        if (heaviest.ContainsKey("Bench") && heaviest.ContainsKey("Squat") && heaviest.ContainsKey("Deadlift"))
        {
            var sum = heaviest["Bench"].W + heaviest["Squat"].W + heaviest["Deadlift"].W;
            var clubs = new double[] { 500, 750, 1000, 1200, 1500 };
            var earned = clubs.LastOrDefault(c => sum >= c);
            if (earned > 0) ins.Earned.Add(new Milestone("crown", $"{earned:N0} lb club", "", 1, true));
            var next = clubs.FirstOrDefault(c => sum < c);
            if (next > 0)
                ins.Upcoming.Add(new Milestone("crown", $"{next:N0} lb club", $"Bench + squat + deadlift = {sum:N0} · {next - sum:N0} to go", sum / next, false));
        }

        var sorted = ins.Upcoming.OrderByDescending(m => m.Progress).ToList();
        ins.Upcoming.Clear();
        ins.Upcoming.AddRange(sorted.Take(6));
    }

    private static string Short(double v) => v switch
    {
        >= 1_000_000 => $"{v / 1_000_000:0.##}M",
        >= 10_000 => $"{v / 1000:0}k",
        >= 1000 => $"{v / 1000:0.#}k",
        _ => $"{v:0}"
    };

    // ── Tip of the day ───────────────────────────────────────────────────

    private static readonly (string Title, string Body)[] Evergreen =
    {
        ("Progressive overload", "Add one rep or 5 lbs to one lift each week. Small, boring jumps add up to big numbers over a year."),
        ("Sleep is a supplement", "7–9 hours does more for recovery and strength than anything you can buy. Bad sleep shows up as stalled lifts first."),
        ("Protein target", "Roughly 0.7–1 g of protein per pound of bodyweight a day, spread over 3–5 meals, covers muscle growth for almost everyone."),
        ("Leave a rep in the tank", "Most sets should end 1–3 reps short of failure. You get nearly all the growth with much less fatigue."),
        ("Warm up smart", "A few ramp-up sets (empty bar, ~50%, ~75%) before your first heavy lift prime the movement better than long cardio."),
        ("Rest long enough", "On big compound lifts, 2–3 minutes between heavy sets lets you lift more. More weight moved means more progress."),
        ("Control the lowering", "Take 2–3 seconds on the way down. The eccentric is where a lot of the muscle-building happens."),
        ("Full range of motion", "Deep, controlled reps build more muscle than half reps with more weight. Ego weight is the enemy."),
        ("Deload weeks", "Every 6–10 weeks, a week at ~60% of your usual volume lets your joints and nervous system catch up. You'll come back stronger."),
        ("Hit each muscle twice", "Training a muscle twice a week beats once a week for growth, even with the same total sets."),
        ("10–20 sets a week", "For most people, 10–20 hard sets per muscle group per week is the sweet spot for growth."),
        ("Track everything", "You can't beat last week if you don't know what you did. Logging every set is already a head start."),
        ("Brace your core", "Take a big breath into your belly and brace before every heavy rep. It protects your back and makes you stronger instantly."),
        ("Grip it hard", "Squeezing the bar as hard as you can recruits more muscle through your whole body (it's called irradiation)."),
        ("Hydrate", "Even 2% dehydration can measurably drop your strength. Drink water before, during and after."),
        ("Creatine works", "3–5 g of creatine monohydrate a day is one of the most researched, effective and cheap supplements there is."),
        ("Compound first", "Do your big multi-joint lifts first while you're fresh, then the isolation work."),
        ("Mind-muscle connection", "On isolation exercises, think about the muscle you're working. It really does increase how much it works."),
        ("Don't skip the back", "For every pushing set, aim for a pulling set. Your shoulders and posture will thank you."),
        ("Consistency beats intensity", "The best program is the one you'll actually show up for. Three solid sessions every week beats six sessions for two weeks."),
        ("Eat enough", "If your lifts are stalling and you're always tired, you might just need more food, especially carbs around training."),
        ("Walk more", "Daily walking boosts recovery, heart health and fat loss without eating into your lifting recovery."),
        ("Vary your rep ranges", "Heavy (3–6), moderate (6–12) and light (12–20) reps all build muscle. Using all three covers every base."),
        ("Unilateral work", "Single-arm and single-leg exercises fix imbalances between sides and challenge your stability."),
        ("Stretch the working muscle", "Exercises that load a muscle at long lengths (RDLs, incline curls, overhead extensions) are great for growth."),
        ("Keep a lift log of cues", "Use exercise notes for seat settings and form cues, so every session starts dialed in."),
        ("Patience", "Visible muscle takes months. Strength shows up in weeks. Trust the numbers going up."),
        ("Recover between sets actively", "Light movement or breathing slowly through your nose between sets helps your heart rate come down faster."),
    };
}
