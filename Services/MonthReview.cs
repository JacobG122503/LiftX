using LiftX.Models;

namespace LiftX.Services;

/// <summary>One headline number of the month, with its change from the month before.</summary>
/// <param name="Trend">1 = up, -1 = down, 0 = same or nothing to compare with.</param>
public sealed record MrStat(string Icon, string Value, string Label, string? Delta, int Trend);

/// <summary>A lift that set a PR this month: best going in → best coming out.</summary>
public sealed record MrPr(string Exercise, ExerciseType Type, string From, string To, string Gain, double GainPct, int Count, DateTime Date);

/// <summary>A standout session (biggest, most PRs, longest...).</summary>
public sealed record MrSession(string Icon, string Label, string Title, DateTime Date, string Value);

public sealed record MrExercise(string Name, int Sets, int Sessions, string Best, double Share, bool New);

/// <summary>Est. 1RM (or best reps for bodyweight) going into the month vs where it ended.</summary>
public sealed record MrMover(string Exercise, string From, string To, string Unit, double ChangePct);

public sealed record MrGroup(string Group, int Sets, int PrevSets, int Days);

/// <summary>One day of the month's mini calendar. <see cref="Level"/> 0 = rest, 1–4 = how big the day was.</summary>
public sealed record MrDay(DateOnly Date, int Lifts, int Level, bool Pr);

public sealed record MrTile(string Icon, string Value, string Label, string? Sub = null);

public sealed record MrNote(string Icon, Tone Tone, string Tag, string Title, string? Body = null);

public sealed class MonthReviewData
{
    public int Year { get; init; }
    public int Month { get; init; }
    public DateTime Start { get; init; }
    public string Title => Start.ToString("MMMM yyyy");
    public string MonthName => Start.ToString("MMMM");
    public string PrevName => Start.AddMonths(-1).ToString("MMMM");
    public bool Empty { get; set; }
    public bool HasPrev { get; set; }
    public bool FirstMonth { get; set; }

    public string Headline { get; set; } = "";
    public string Subline { get; set; } = "";
    public List<(string Icon, string Text)> Badges { get; } = new();
    public List<MrStat> Stats { get; } = new();

    public int Lead { get; set; }
    public List<MrDay> Days { get; } = new();
    public List<MrTile> Rhythm { get; } = new();
    public int LongestBreak { get; set; }
    public string BreakRange { get; set; } = "";

    public int PrSets { get; set; }
    public List<MrPr> Prs { get; } = new();
    public MrPr? BiggestPr { get; set; }

    public List<MrSession> Sessions { get; } = new();
    public List<MrExercise> TopExercises { get; } = new();
    public int ExerciseCount { get; set; }
    public List<MrMover> Rising { get; } = new();
    public List<MrMover> Slipping { get; } = new();

    public List<MrGroup> Groups { get; } = new();
    public Split? PushPull { get; set; }
    public Split? UpperLower { get; set; }

    public List<MrNote> Focus { get; } = new();
    public List<MrTile> Fun { get; } = new();
    public List<MrNote> Next { get; } = new();
}

/// <summary>
/// "Month in Review": everything worth knowing about one finished calendar month, worked out from the lifts in it
/// (and the month before, for the ▲/▼). Uses the same rules as the rest of the app: volume is weight × reps on
/// weighted lifts, PRs are the gold sets (<see cref="AppState.Prs"/> / <see cref="PrBar"/>), muscle groups come from
/// <see cref="ExerciseInfo.MuscleGroup"/>.
/// </summary>
public static class MonthReview
{
    /// <summary>The last fully finished calendar month before <paramref name="today"/>.</summary>
    public static DateTime PreviousMonth(DateTime today) => new DateTime(today.Year, today.Month, 1).AddMonths(-1);

    /// <summary>"November", or "December 2026" when it's from another year than today.</summary>
    public static string ShortName(int year, int month, DateTime today)
    {
        var d = new DateTime(year, month, 1);
        return d.Year == today.Year ? d.ToString("MMMM") : d.ToString("MMMM yyyy");
    }

    /// <summary>Has this month ended (it's before the month <paramref name="today"/> is in)?</summary>
    public static bool IsComplete(int year, int month, DateTime today) =>
        new DateTime(year, month, 1) < new DateTime(today.Year, today.Month, 1);

    /// <summary>Lifts and PR sets in a month: the teaser on the Insights banner.</summary>
    public static (int Lifts, int Prs) Count(IReadOnlyList<Workout> workouts, AppState.PrHistory prs, int year, int month)
    {
        var start = new DateTime(year, month, 1);
        var end = start.AddMonths(1);
        return (workouts.Count(w => w.Date >= start && w.Date < end && HasSets(w)),
            prs.Events.Count(e => e.Date >= start && e.Date < end));
    }

    private static bool HasSets(Workout w) => w.Exercises.Any(e => e.Sets.Count > 0);

    private sealed record Totals(int Workouts, int Days, int Sets, int Reps, double Volume, int Seconds, int Exercises);

    private static Totals Measure(List<Workout> ws, Func<string, ExerciseType> typeOf)
    {
        int sets = 0, reps = 0, secs = 0;
        double vol = 0;
        foreach (var w in ws)
        {
            secs += Math.Max(0, w.DurationSeconds ?? 0);
            foreach (var e in w.Exercises)
            {
                bool weighted = typeOf(e.Name) == ExerciseType.Weight;
                foreach (var s in e.Sets)
                {
                    sets++;
                    reps += Math.Max(0, s.Reps ?? 0);
                    if (weighted) vol += (s.Weight ?? 0) * (s.Reps ?? 0);
                }
            }
        }
        var names = ws.SelectMany(w => w.Exercises).Where(e => e.Sets.Count > 0).Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new Totals(ws.Count, ws.Select(w => w.Date.Date).Distinct().Count(), sets, reps, vol, secs, names);
    }

    public static MonthReviewData Build(IReadOnlyList<Workout> all, Func<string, ExerciseType> typeOfIn, AppState.PrHistory prs, int year, int month)
    {
        var start = new DateTime(year, month, 1);
        var end = start.AddMonths(1);
        var prevStart = start.AddMonths(-1);
        var r = new MonthReviewData { Year = year, Month = month, Start = start };

        // One lookup per name (the app's TypeOf does a dictionary hit + a name guess for unknown ones)
        var typeCache = new Dictionary<string, ExerciseType>(StringComparer.OrdinalIgnoreCase);
        ExerciseType typeOf(string n) => typeCache.TryGetValue(n, out var t) ? t : typeCache[n] = typeOfIn(n);

        var valid = all.Where(HasSets).OrderBy(w => w.Date).ToList();
        var ws = valid.Where(w => w.Date >= start && w.Date < end).ToList();
        var prevWs = valid.Where(w => w.Date >= prevStart && w.Date < start).ToList();
        if (ws.Count == 0) { r.Empty = true; return r; }

        var before = valid.Where(w => w.Date < start).ToList();
        r.FirstMonth = before.Count == 0;
        r.HasPrev = prevWs.Count > 0;
        var events = prs.Events.Where(e => e.Date >= start && e.Date < end).ToList();
        r.PrSets = events.Count;

        var now = Measure(ws, typeOf);
        var was = Measure(prevWs, typeOf);

        var prevPrs = prs.Events.Count(e => e.Date >= prevStart && e.Date < start);
        HeadlineStats(r, now, was, events.Count, prevPrs);
        Calendar(r, ws, prs, before, start);
        Prs(r, events, valid, typeOf);
        Sessions(r, ws, events, typeOf);
        Exercises(r, ws, before, start, typeOf);
        Muscles(r, ws, prevWs);
        Focus(r, now, was);
        Fun(r, ws, now, before, typeOf);
        Next(r, ws, valid, end, typeOf);
        Story(r, valid, now, was, events.Count, prevPrs, prs, typeOf);
        return r;
    }

    // ── Headline numbers ─────────────────────────────────────────────────

    private static void HeadlineStats(MonthReviewData r, Totals now, Totals was, int prsNow, int prsWas)
    {
        (string?, int) Count(double a, double b) =>
            !r.HasPrev || a == b ? (null, 0) : (a > b ? $"+{a - b:N0}" : $"−{b - a:N0}", a > b ? 1 : -1);
        (string?, int) Pct(double a, double b)
        {
            if (!r.HasPrev) return (null, 0);
            if (b <= 0) return a > 0 ? ("new", 1) : (null, 0);
            var p = Math.Round((a - b) / b * 100);
            return p == 0 ? (null, 0) : (p > 0 ? $"+{p:0}%" : $"−{-p:0}%", p > 0 ? 1 : -1);
        }

        var (d1, t1) = Count(now.Workouts, was.Workouts);
        r.Stats.Add(new MrStat("dumbbell", now.Workouts.ToString("N0"), now.Workouts == 1 ? "Lift" : "Lifts", d1, t1));
        var (d2, t2) = Pct(now.Sets, was.Sets);
        r.Stats.Add(new MrStat("hash", now.Sets.ToString("N0"), now.Sets == 1 ? "Set" : "Sets", d2, t2));
        if (now.Volume > 0 || was.Volume > 0)
        {
            var (d3, t3) = Pct(now.Volume, was.Volume);
            r.Stats.Add(new MrStat("layers", Short(now.Volume), "Lbs lifted", d3, t3));
        }
        var (d4, t4) = Pct(now.Reps, was.Reps);
        r.Stats.Add(new MrStat("zap", now.Reps.ToString("N0"), now.Reps == 1 ? "Rep" : "Reps", d4, t4));
        var (d5, t5) = Count(prsNow, prsWas);
        r.Stats.Add(new MrStat("trophy", prsNow.ToString("N0"), prsNow == 1 ? "PR" : "PRs", d5, t5));
        if (now.Seconds > 0)
        {
            var (d6, t6) = Pct(now.Seconds, was.Seconds);
            r.Stats.Add(new MrStat("timer", Hours(now.Seconds), "Time lifting", d6, t6));
        }
        else if (now.Days != now.Workouts)
        {
            var (d6, t6) = Count(now.Days, was.Days);
            r.Stats.Add(new MrStat("calendar", now.Days.ToString("N0"), now.Days == 1 ? "Day trained" : "Days trained", d6, t6));
        }
        else
        {
            var (d6, t6) = Count(now.Exercises, was.Exercises);
            r.Stats.Add(new MrStat("list", now.Exercises.ToString("N0"), now.Exercises == 1 ? "Exercise" : "Exercises", d6, t6));
        }
    }

    // ── Calendar + rhythm ────────────────────────────────────────────────

    private static void Calendar(MonthReviewData r, List<Workout> ws, AppState.PrHistory prs, List<Workout> before, DateTime start)
    {
        int daysIn = DateTime.DaysInMonth(start.Year, start.Month);
        r.Lead = (int)start.DayOfWeek;
        var byDay = ws.GroupBy(w => w.Date.Date).ToDictionary(g => g.Key, g => (Lifts: g.Count(), Sets: g.Sum(w => w.Exercises.Sum(e => e.Sets.Count))));
        int maxSets = Math.Max(1, byDay.Values.Select(v => v.Sets).DefaultIfEmpty(1).Max());
        for (int d = 1; d <= daysIn; d++)
        {
            var day = start.AddDays(d - 1);
            var date = DateOnly.FromDateTime(day);
            if (byDay.TryGetValue(day, out var v))
            {
                // 1–4 by how big the day was compared with the month's biggest
                int level = Math.Clamp((int)Math.Ceiling(v.Sets / (double)maxSets * 4), 1, 4);
                r.Days.Add(new MrDay(date, v.Lifts, level, prs.Days.Contains(date)));
            }
            else r.Days.Add(new MrDay(date, 0, 0, false));
        }

        // Lifts per week (a month is ~4.3 weeks)
        double perWeek = ws.Count / (daysIn / 7.0);
        r.Rhythm.Add(new MrTile("chart", perWeek.ToString("0.#"), "Lifts / week"));

        // Best week: Sunday-start weeks, counting only this month's days
        static DateTime WeekOf(DateTime d) => d.Date.AddDays(-(int)d.DayOfWeek);
        var bestWeek = ws.GroupBy(w => WeekOf(w.Date)).Select(g => (Start: g.Key, N: g.Count())).OrderByDescending(x => x.N).ThenBy(x => x.Start).First();
        r.Rhythm.Add(new MrTile("flame", bestWeek.N.ToString(), "Best week", $"wk of {Max(bestWeek.Start, start):MMM d}"));

        // Longest stretch without lifting inside the month. The days before your first lift only count if you'd lifted
        // before this month (otherwise you just hadn't started yet).
        int run = 0, best = 0; DateTime runStart = start, bestStart = start;
        bool started = before.Count > 0;
        for (int d = 0; d < daysIn; d++)
        {
            var day = start.AddDays(d);
            if (day > DateTime.Today) break; // only finished months get a review, but never count days still to come
            if (byDay.ContainsKey(day)) { started = true; run = 0; continue; }
            if (!started) continue;
            if (run == 0) runStart = day;
            run++;
            if (run > best) { best = run; bestStart = runStart; }
        }
        r.LongestBreak = best;
        r.BreakRange = best == 1 ? bestStart.ToString("MMM d") : $"{bestStart:MMM d}–{bestStart.AddDays(best - 1):%d}";
        if (best > 0)
            r.Rhythm.Add(new MrTile("hourglass", $"{best} day{(best == 1 ? "" : "s")}", "Longest break", r.BreakRange));
        else if (byDay.Count == daysIn)
            r.Rhythm.Add(new MrTile("check-circle", "Every day", "No days off"));

        // Favorite day of the week (needs a pattern: 2+ lifts on it)
        var fav = ws.GroupBy(w => w.Date.DayOfWeek).Select(g => (Day: g.Key, N: g.Count())).OrderByDescending(x => x.N).ThenBy(x => (int)x.Day).First();
        if (fav.N >= 2)
            r.Rhythm.Add(new MrTile("calendar", fav.Day.ToString()[..3], "Favorite day", $"{fav.N} lifts"));

        // Usual time of day (lifts added later from the calendar get noon and are left out, same as Insights)
        var hours = ws.Where(w => w.Date.TimeOfDay != TimeSpan.FromHours(12)).Select(w => w.Date.Hour).ToList();
        if (hours.Count >= 2)
        {
            var tod = new (string Name, string Icon, int N)[]
            {
                ("Morning", "sunrise", hours.Count(h => h >= 4 && h < 12)),
                ("Afternoon", "sun", hours.Count(h => h >= 12 && h < 17)),
                ("Evening", "sunset", hours.Count(h => h >= 17 && h < 21)),
                ("Night", "moon", hours.Count(h => h >= 21 || h < 4)),
            }.OrderByDescending(x => x.N).First();
            r.Rhythm.Add(new MrTile(tod.Icon, tod.Name, "Usual time", $"{Math.Round(100.0 * tod.N / hours.Count)}% of lifts"));
        }
    }

    // ── PRs ──────────────────────────────────────────────────────────────

    private static void Prs(MonthReviewData r, List<AppState.PrEvent> events, List<Workout> valid, Func<string, ExerciseType> typeOf)
    {
        foreach (var g in events.GroupBy(e => e.Exercise, StringComparer.OrdinalIgnoreCase))
        {
            var name = g.Key;
            var type = typeOf(name);
            var first = g.OrderBy(e => e.Date).First();
            var last = g.OrderBy(e => e.Date).Last();
            // Best going in: every set of this lift done before the month's first PR lift (same rule as the gold sets)
            var bar = PrBar.From(valid.Where(w => w.Date < first.Date)
                .SelectMany(w => w.Exercises.Where(e => AppState.SameName(e.Name, name)).SelectMany(e => e.Sets)));
            if (bar == null) continue;
            // The month's best PR set (PRs only ever go up, so it's the best of the PR sets)
            var top = type switch
            {
                ExerciseType.Weight => g.MaxBy(e => ExerciseInfo.Est1RM(e.Set.Weight ?? 0, e.Set.Reps ?? 0))!,
                ExerciseType.Reps => g.MaxBy(e => e.Set.Reps ?? 0)!,
                ExerciseType.Duration => g.MaxBy(e => e.Set.Seconds ?? 0)!,
                _ => last
            };
            var s = top.Set;
            switch (type)
            {
                case ExerciseType.Weight:
                {
                    var e1 = ExerciseInfo.Est1RM(s.Weight ?? 0, s.Reps ?? 0);
                    var gain = e1 - bar.Est1RM;
                    r.Prs.Add(new MrPr(name, type,
                        bar.Est1RM > 0 ? $"{ExerciseInfo.Num(bar.Weight)} × {bar.WeightReps}" : "-",
                        $"{ExerciseInfo.Num(s.Weight ?? 0)} × {s.Reps ?? 0}",
                        gain >= 1 ? $"+{gain:0} lbs e1RM" : $"+{gain:0.#} lbs e1RM",
                        bar.Est1RM > 0 ? gain / bar.Est1RM : 0, g.Count(), top.Date));
                    break;
                }
                case ExerciseType.Reps:
                {
                    var reps = s.Reps ?? 0;
                    r.Prs.Add(new MrPr(name, type, $"{bar.Reps} reps", $"{reps} reps", $"+{reps - bar.Reps} rep{(reps - bar.Reps == 1 ? "" : "s")}",
                        bar.Reps > 0 ? (reps - bar.Reps) / (double)bar.Reps : 0, g.Count(), top.Date));
                    break;
                }
                case ExerciseType.Duration:
                {
                    var secs = s.Seconds ?? 0;
                    r.Prs.Add(new MrPr(name, type, ExerciseInfo.FormatTime(bar.Seconds), ExerciseInfo.FormatTime(secs), $"+{secs - bar.Seconds}s",
                        bar.Seconds > 0 ? (secs - bar.Seconds) / (double)bar.Seconds : 0, g.Count(), top.Date));
                    break;
                }
            }
        }
        r.Prs.Sort((a, b) => b.GainPct.CompareTo(a.GainPct));
        r.BiggestPr = r.Prs.FirstOrDefault(p => p.GainPct > 0);
    }

    // ── Standout sessions ────────────────────────────────────────────────

    private static void Sessions(MonthReviewData r, List<Workout> ws, List<AppState.PrEvent> events, Func<string, ExerciseType> typeOf)
    {
        double Vol(Workout w) => w.Exercises.Where(e => typeOf(e.Name) == ExerciseType.Weight).Sum(e => e.Sets.Sum(s => (s.Weight ?? 0) * (s.Reps ?? 0)));
        int Sets(Workout w) => w.Exercises.Sum(e => e.Sets.Count);
        string Name(Workout w) => string.IsNullOrWhiteSpace(w.Name) ? "Lift" : w.Name!;

        var big = ws.MaxBy(Vol)!;
        var bigVol = Vol(big);
        if (bigVol > 0) r.Sessions.Add(new MrSession("layers", "Biggest session", Name(big), big.Date, $"{bigVol:N0} lbs"));

        // PR events carry their lift's start time, so that's how they're matched to a lift
        var prLift = events.GroupBy(e => e.Date).Select(g => (Date: g.Key, N: g.Count())).OrderByDescending(x => x.N).ThenBy(x => x.Date).FirstOrDefault();
        if (prLift.N > 0 && ws.FirstOrDefault(w => w.Date == prLift.Date) is { } pw)
            r.Sessions.Add(new MrSession("trophy", "Most PRs", Name(pw), pw.Date, $"{prLift.N} PR{(prLift.N == 1 ? "" : "s")}"));

        var longest = ws.Where(w => w.DurationSeconds > 0).MaxBy(w => w.DurationSeconds!.Value);
        if (longest != null)
            r.Sessions.Add(new MrSession("timer", "Longest session", Name(longest), longest.Date, Hours(longest.DurationSeconds!.Value)));
        else
        {
            var most = ws.MaxBy(Sets)!;
            if (bigVol <= 0 || most != big)
                r.Sessions.Add(new MrSession("hash", "Most sets", Name(most), most.Date, $"{Sets(most)} set{(Sets(most) == 1 ? "" : "s")}"));
        }

        // Strongest single set of the month, by est. 1RM
        var weighted = ws.SelectMany(w => w.Exercises.Where(e => typeOf(e.Name) == ExerciseType.Weight)
                .SelectMany(e => e.Sets.Where(s => s.Weight > 0 && s.Reps > 0).Select(s => (W: w, E: e, S: s))))
            .ToList();
        if (weighted.Count > 0 && weighted.MaxBy(x => ExerciseInfo.Est1RM(x.S.Weight!.Value, x.S.Reps!.Value)) is var strongest)
            r.Sessions.Add(new MrSession("medal", "Strongest set", strongest.E.Name, strongest.W.Date,
                $"{ExerciseInfo.Num(strongest.S.Weight)} × {strongest.S.Reps}"));
    }

    // ── Exercises: most done, rising, slipping ───────────────────────────

    private static void Exercises(MonthReviewData r, List<Workout> ws, List<Workout> before, DateTime start, Func<string, ExerciseType> typeOf)
    {
        var done = new Dictionary<string, (string Name, int Sets, HashSet<Workout> Lifts, List<SetEntry> All)>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in ws)
            foreach (var e in w.Exercises)
            {
                if (e.Sets.Count == 0) continue;
                if (!done.TryGetValue(e.Name, out var x)) x = (e.Name, 0, new HashSet<Workout>(), new List<SetEntry>());
                x.Sets += e.Sets.Count;
                x.Lifts.Add(w);
                x.All.AddRange(e.Sets);
                done[e.Name] = x;
            }
        r.ExerciseCount = done.Count;
        var everBefore = new HashSet<string>(before.SelectMany(w => w.Exercises).Select(e => e.Name), StringComparer.OrdinalIgnoreCase);

        int maxSets = done.Count == 0 ? 1 : done.Values.Max(x => x.Sets);
        foreach (var x in done.Values.OrderByDescending(x => x.Sets).ThenByDescending(x => x.Lifts.Count).ThenBy(x => x.Name).Take(5))
            r.TopExercises.Add(new MrExercise(x.Name, x.Sets, x.Lifts.Count, BestSet(x.All, typeOf(x.Name)), x.Sets / (double)maxSets, !everBefore.Contains(x.Name)));

        // Movers: your level going in (last session before the month, if recent) vs where the month ended
        var movers = new List<MrMover>();
        foreach (var x in done.Values)
        {
            var type = typeOf(x.Name);
            if (type is not (ExerciseType.Weight or ExerciseType.Reps)) continue;
            double Val(IEnumerable<SetEntry> sets) => type == ExerciseType.Weight
                ? sets.Where(s => s.Weight > 0 && s.Reps > 0).Select(s => ExerciseInfo.Est1RM(s.Weight!.Value, s.Reps!.Value)).DefaultIfEmpty(0).Max()
                : sets.Select(s => (double)(s.Reps ?? 0)).DefaultIfEmpty(0).Max();
            var series = new List<double>();
            var prior = before.LastOrDefault(w => w.Date >= start.AddDays(-45) && w.Exercises.Any(e => AppState.SameName(e.Name, x.Name) && e.Sets.Count > 0));
            if (prior != null) series.Add(Val(prior.Exercises.Where(e => AppState.SameName(e.Name, x.Name)).SelectMany(e => e.Sets)));
            foreach (var day in ws.Where(w => x.Lifts.Contains(w)).GroupBy(w => w.Date.Date).OrderBy(g => g.Key))
                series.Add(Val(day.SelectMany(w => w.Exercises.Where(e => AppState.SameName(e.Name, x.Name))).SelectMany(e => e.Sets)));
            series.RemoveAll(v => v <= 0);
            if (series.Count < 3) continue;
            double from = series[0], to = series.TakeLast(2).Max();
            var change = (to - from) / from;
            var unit = type == ExerciseType.Weight ? "lbs" : "reps";
            movers.Add(new MrMover(x.Name, ExerciseInfo.Num(Math.Round(from)), ExerciseInfo.Num(Math.Round(to)), unit, change));
        }
        r.Rising.AddRange(movers.Where(m => m.ChangePct >= 0.02).OrderByDescending(m => m.ChangePct).Take(3));
        r.Slipping.AddRange(movers.Where(m => m.ChangePct <= -0.05).OrderBy(m => m.ChangePct).Take(2));
    }

    private static string BestSet(List<SetEntry> sets, ExerciseType type)
    {
        switch (type)
        {
            case ExerciseType.Weight:
                var top = sets.Where(s => s.Weight > 0 && s.Reps > 0).MaxBy(s => ExerciseInfo.Est1RM(s.Weight!.Value, s.Reps!.Value));
                return top == null ? "" : $"Best {ExerciseInfo.Num(top.Weight)} × {top.Reps}";
            case ExerciseType.Reps:
                var reps = sets.Max(s => s.Reps ?? 0);
                return reps > 0 ? $"Best {reps} reps" : "";
            case ExerciseType.Duration:
                var secs = sets.Max(s => s.Seconds ?? 0);
                return secs > 0 ? $"Best {ExerciseInfo.FormatTime(secs)}" : "";
            case ExerciseType.Cardio:
            case ExerciseType.Stairs:
                var dist = sets.Sum(s => s.Distance ?? 0);
                var time = sets.Sum(s => s.Seconds ?? 0);
                if (dist > 0) return $"{ExerciseInfo.Num(Math.Round(dist, 1))} {(type == ExerciseType.Stairs ? "floors" : "mi")} total";
                return time > 0 ? $"{Hours(time)} total" : "";
            case ExerciseType.Assisted:
                var least = sets.Where(s => s.Weight > 0).Select(s => s.Weight!.Value).DefaultIfEmpty(0).Min();
                return least > 0 ? $"Least help −{ExerciseInfo.Num(least)}" : "";
        }
        return "";
    }

    // ── Muscle groups ────────────────────────────────────────────────────

    private static readonly HashSet<string> PushGroups = new() { "Chest", "Shoulders", "Triceps" };
    private static readonly HashSet<string> PullGroups = new() { "Back", "Biceps", "Forearms" };
    private static readonly HashSet<string> LowerGroups = new() { "Legs", "Calves" };
    private static readonly HashSet<string> UpperGroups = new() { "Chest", "Back", "Shoulders", "Biceps", "Triceps", "Forearms" };

    private static void Muscles(MonthReviewData r, List<Workout> ws, List<Workout> prevWs)
    {
        Dictionary<string, (int Sets, int Days)> Tally(List<Workout> list) => list
            .SelectMany(w => w.Exercises.Where(e => e.Sets.Count > 0).Select(e => (Day: w.Date.Date, Group: ExerciseInfo.MuscleGroup(e.Name), e.Sets.Count)))
            .GroupBy(x => x.Group)
            .ToDictionary(g => g.Key, g => (g.Sum(x => x.Count), g.Select(x => x.Day).Distinct().Count()));
        var now = Tally(ws);
        var was = Tally(prevWs);
        var groups = InsightsEngine.MajorGroups
            .Concat(now.Keys.Concat(was.Keys).Where(g => g is not ("Cardio" or "Other") && !InsightsEngine.MajorGroups.Contains(g)).Distinct().OrderBy(g => g));
        foreach (var g in groups)
        {
            now.TryGetValue(g, out var n);
            was.TryGetValue(g, out var p);
            r.Groups.Add(new MrGroup(g, n.Sets, p.Sets, n.Days));
        }
        // Most sets first; groups you skipped stay at the bottom so the gap is obvious
        r.Groups.Sort((x, y) => y.Sets != x.Sets ? y.Sets.CompareTo(x.Sets) : y.PrevSets.CompareTo(x.PrevSets));

        int Sum(HashSet<string> set) => now.Where(kv => set.Contains(kv.Key)).Sum(kv => kv.Value.Sets);
        int push = Sum(PushGroups), pull = Sum(PullGroups), upper = Sum(UpperGroups), lower = Sum(LowerGroups);
        if (push + pull > 0) r.PushPull = new Split("Push", push, "Pull", pull);
        if (upper + lower > 0) r.UpperLower = new Split("Upper", upper, "Lower", lower);
    }

    // ── What needed more attention ───────────────────────────────────────

    private static readonly string[] BigFour = { "Chest", "Back", "Shoulders", "Legs" };

    private static void Focus(MonthReviewData r, Totals now, Totals was)
    {
        var lifting = r.Groups.Where(g => InsightsEngine.MajorGroups.Contains(g.Group)).ToList();
        int liftSets = lifting.Sum(g => g.Sets);

        // Skipped entirely (only flagged once there's real lifting in the month)
        if (liftSets >= 15)
        {
            var skipped = lifting.Where(g => g.Sets == 0).Select(g => g.Group).ToList();
            var bigSkipped = skipped.Where(BigFour.Contains).ToList();
            if (bigSkipped.Count > 0)
                r.Focus.Add(new MrNote("alert", Tone.Alert, "Skipped", $"No {Join(bigSkipped.Select(g => g.ToLowerInvariant()).ToList())} all month",
                    $"Not a single set. Big groups like {(bigSkipped.Count == 1 ? "this" : "these")} are worth 1–2 sessions a week."));
            var smallSkipped = skipped.Except(bigSkipped).ToList();
            if (smallSkipped.Count > 0)
                r.Focus.Add(new MrNote("alert", Tone.Info, "Skipped", $"No direct {Join(smallSkipped.Select(g => g.ToLowerInvariant()).ToList())} work",
                    "Compound lifts hit them a little, but a few direct sets a week fill the gap."));

            // Trained, but barely: under a quarter of the month's typical group, or only one day
            var trained = lifting.Where(g => g.Sets > 0).ToList();
            if (trained.Count >= 3)
            {
                var typical = trained.Select(g => g.Sets).OrderBy(x => x).ElementAt(trained.Count / 2);
                foreach (var g in trained.Where(g => BigFour.Contains(g.Group) && (g.Sets * 4 <= typical || (g.Days == 1 && now.Workouts >= 6)))
                             .OrderBy(g => g.Sets).Take(2))
                    r.Focus.Add(new MrNote("scale", Tone.Warn, "Light", $"{g.Group} got just {g.Sets} set{(g.Sets == 1 ? "" : "s")}",
                        $"Trained on {g.Days} day{(g.Days == 1 ? "" : "s")}. 10–20 hard sets a week is the sweet spot for growth."));
            }
        }

        // Balance
        if (r.PushPull is { } pp && pp.Left + pp.Right >= 20)
        {
            double ratio = pp.Left / (double)Math.Max(1, pp.Right);
            if (ratio > 1.5)
                r.Focus.Add(new MrNote("scale", Tone.Warn, "Balance", "Pushing outweighed pulling",
                    $"{pp.Left} push sets vs {pp.Right} pull sets. Rows, pulldowns and face pulls even it out and keep shoulders happy."));
            else if (ratio < 0.6)
                r.Focus.Add(new MrNote("scale", Tone.Info, "Balance", "Pull-heavy month",
                    $"{pp.Right} pull sets vs {pp.Left} push sets. A bit more pressing would balance it."));
        }
        if (r.UpperLower is { } ul && ul.Left + ul.Right >= 30 && ul.Right / (double)(ul.Left + ul.Right) < 0.2
            && !r.Focus.Any(f => f.Title.StartsWith("Legs") || f.Title.Contains("legs")))
            r.Focus.Add(new MrNote("scale", Tone.Warn, "Balance", "Legs got left behind",
                $"Only {Math.Round(100.0 * ul.Right / (ul.Left + ul.Right))}% of your sets were lower body."));

        // Long break
        if (r.LongestBreak >= 7)
            r.Focus.Add(new MrNote("hourglass", r.LongestBreak >= 10 ? Tone.Alert : Tone.Warn, "Consistency", $"{r.LongestBreak} days off in a row",
                $"{r.BreakRange}. Short breaks are fine; long ones cost momentum."));

        // Lifts that went backwards
        foreach (var m in r.Slipping)
            r.Focus.Add(new MrNote("trend-down", Tone.Alert, "Slipping", $"{m.Exercise} dipped {Math.Round(-m.ChangePct * 100)}%",
                $"{m.From} → {m.To} {(m.Unit == "lbs" ? "lbs est. 1RM" : "reps")}. Sleep, food and stress show up here first."));

        // Showed up less than the month before
        if (r.HasPrev && was.Workouts >= 4 && now.Workouts <= was.Workouts * 0.7)
            r.Focus.Add(new MrNote("calendar", Tone.Info, "Consistency", $"Fewer lifts than {r.PrevName}",
                $"{now.Workouts} vs {was.Workouts}. Locking in set days of the week makes it automatic."));
    }

    // ── Fun numbers ──────────────────────────────────────────────────────

    private static readonly (string Emoji, string One, string Many, double Lbs)[] Things =
    {
        ("🎹", "grand piano", "grand pianos", 1_000),
        ("🚗", "car", "cars", 4_000),
        ("🐘", "elephant", "elephants", 13_000),
        ("🦖", "T. rex", "T. rexes", 18_000),
        ("🚌", "school bus", "school buses", 25_000),
        ("🚛", "loaded semi truck", "loaded semi trucks", 80_000),
        ("🐋", "blue whale", "blue whales", 330_000),
        ("✈️", "jumbo jet", "jumbo jets", 970_000),
    };

    private static void Fun(MonthReviewData r, List<Workout> ws, Totals now, List<Workout> before, Func<string, ExerciseType> typeOf)
    {
        if (now.Volume > 0)
        {
            // The biggest thing you moved at least 2 of (or 1, or a fraction of a piano)
            var pick = Things.LastOrDefault(t => now.Volume / t.Lbs >= 2);
            if (pick.One == null) pick = Things.LastOrDefault(t => now.Volume / t.Lbs >= 1);
            if (pick.One == null) pick = Things[0];
            var n = now.Volume / pick.Lbs;
            var count = n >= 10 ? Math.Round(n).ToString("N0") : Math.Round(n, 1).ToString("0.#");
            var label = count == "1" ? pick.One : pick.Many;
            // Icon "" marks this one: Value is the emoji, Label the comparison
            r.Fun.Add(new MrTile("", pick.Emoji, $"{count} {label}", $"{now.Volume:N0} lbs moved in total"));
        }

        var sets = ws.SelectMany(w => w.Exercises.SelectMany(e => e.Sets.Select(s => (E: e.Name, T: typeOf(e.Name), S: s)))).ToList();
        var heavy = sets.Where(x => x.T == ExerciseType.Weight && x.S.Weight > 0 && x.S.Reps > 0)
            .OrderByDescending(x => x.S.Weight).ThenByDescending(x => x.S.Reps).FirstOrDefault();
        if (heavy.E != null)
            r.Fun.Add(new MrTile("dumbbell", $"{ExerciseInfo.Num(heavy.S.Weight)} lbs", "Heaviest weight", $"{heavy.E} × {heavy.S.Reps}"));

        var reps = sets.Where(x => x.S.Reps > 0).OrderByDescending(x => x.S.Reps).FirstOrDefault();
        if (reps.E != null && reps.S.Reps >= 10)
            r.Fun.Add(new MrTile("zap", $"{reps.S.Reps} reps", "Most in one set", reps.E));

        var hold = sets.Where(x => x.T == ExerciseType.Duration && x.S.Seconds > 0).OrderByDescending(x => x.S.Seconds).FirstOrDefault();
        if (hold.E != null)
            r.Fun.Add(new MrTile("timer", ExerciseInfo.FormatTime(hold.S.Seconds), "Longest hold", hold.E));

        var miles = sets.Where(x => x.T == ExerciseType.Cardio).Sum(x => x.S.Distance ?? 0);
        if (miles > 0) r.Fun.Add(new MrTile("trend-up", $"{ExerciseInfo.Num(Math.Round(miles, 1))} mi", "Cardio distance"));
        var floors = sets.Where(x => x.T == ExerciseType.Stairs).Sum(x => x.S.Distance ?? 0);
        if (floors > 0) r.Fun.Add(new MrTile("layers", $"{floors:N0}", "Floors climbed", floors >= 200 ? $"≈ {floors / 102:0.#} Empire State Buildings" : null));

        // New exercises tried (the exercise count itself is up top)
        if (before.Count > 0)
        {
            var everBefore = new HashSet<string>(before.SelectMany(w => w.Exercises).Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            var fresh = ws.SelectMany(w => w.Exercises).Where(e => e.Sets.Count > 0).Select(e => e.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !everBefore.Contains(n)).ToList();
            if (fresh.Count > 0)
                r.Fun.Add(new MrTile("shuffle", fresh.Count.ToString(), fresh.Count == 1 ? "New exercise" : "New exercises",
                    $"{string.Join(", ", fresh.Take(2))}{(fresh.Count > 2 ? "…" : "")}"));
        }

        if (now.Workouts > 0)
            r.Fun.Add(new MrTile("list", $"{now.Sets / (double)now.Workouts:0.#}", "Sets per lift", $"{now.Reps / (double)now.Workouts:N0} reps per lift"));
    }

    // ── Next month ───────────────────────────────────────────────────────

    private static void Next(MonthReviewData r, List<Workout> ws, List<Workout> valid, DateTime end, Func<string, ExerciseType> typeOf)
    {
        // 1. The group that needed it most
        var lifting = r.Groups.Where(g => BigFour.Contains(g.Group)).ToList();
        var weakest = lifting.OrderBy(g => g.Sets).ThenBy(g => g.Days).FirstOrDefault();
        var strongest = lifting.OrderByDescending(g => g.Sets).FirstOrDefault();
        if (weakest != null && strongest != null && strongest.Sets >= 8 && weakest.Sets * 2 < strongest.Sets)
            r.Next.Add(new MrNote("target", Tone.Warn, "Prioritize", $"Train {weakest.Group.ToLowerInvariant()} twice a week",
                weakest.Sets == 0 ? "It got nothing last month. Start your sessions with it while you're fresh." : $"{weakest.Sets} sets last month vs {strongest.Sets} for {strongest.Group.ToLowerInvariant()}. Start a session with it while you're fresh."));

        // 2. How often
        int daysIn = DateTime.DaysInMonth(r.Year, r.Month);
        double perWeek = ws.Count / (daysIn / 7.0);
        if (perWeek < 2.8)
        {
            var goal = Math.Clamp((int)Math.Ceiling(perWeek + 0.5), 2, 4);
            r.Next.Add(new MrNote("calendar", Tone.Info, "Show up", $"Aim for {goal} lifts a week",
                $"You averaged {perWeek:0.#}. Consistency is the biggest lever there is."));
        }
        else
            r.Next.Add(new MrNote("flame", Tone.Good, "Keep it up", $"Hold the {perWeek:0.#}-a-week pace",
                "That's a great rhythm. Keep it going and the numbers keep climbing."));

        // 3. A PR to chase: your most-done weighted lift, against its best as of the end of the month
        var main = ws.SelectMany(w => w.Exercises).Where(e => typeOf(e.Name) == ExerciseType.Weight && e.Sets.Any(s => s.Weight > 0 && s.Reps > 0))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(e => e.Sets.Count)).Select(g => g.First().Name).FirstOrDefault();
        if (main != null)
        {
            var bar = PrBar.From(valid.Where(w => w.Date < end).SelectMany(w => w.Exercises.Where(e => AppState.SameName(e.Name, main)).SelectMany(e => e.Sets)));
            if (bar is { Est1RM: > 0, Weight: > 0 })
            {
                var w = PrBar.NextStep(bar.Weight);
                var reps = PrBar.RepsToBeat(bar.Est1RM, w);
                if (reps > 12) { w = bar.Weight; reps = PrBar.RepsToBeat(bar.Est1RM, w); }
                r.Next.Add(new MrNote("trophy", Tone.Gold, "Chase a PR", $"{main}: {ExerciseInfo.Num(w)} × {reps}",
                    $"Beats your best of {ExerciseInfo.Num(bar.Weight)} × {bar.WeightReps} (est. 1RM {bar.Est1RM:0})."));
            }
        }

        // 4. A lift to rescue, or one that's flying
        if (r.Slipping.FirstOrDefault() is { } slip)
            r.Next.Add(new MrNote("arrow-up", Tone.Alert, "Rebuild", $"Get {slip.Exercise} back on track",
                "One lighter week, then build back up a little each session."));
        else if (r.Rising.FirstOrDefault() is { } rise)
            r.Next.Add(new MrNote("trend-up", Tone.Good, "Ride the wave", $"Keep pushing {rise.Exercise}",
                $"Up {Math.Round(rise.ChangePct * 100)}% last month. Keep adding a little weight or a rep each time."));

        // 5. Balance
        if (r.PushPull is { } pp && pp.Left + pp.Right >= 20 && pp.Left > pp.Right * 1.5)
            r.Next.Add(new MrNote("scale", Tone.Warn, "Balance", "Match every push with a pull",
                "Add a row or pulldown each time you press."));

        while (r.Next.Count > 4) r.Next.RemoveAt(r.Next.Count - 1);
    }

    // ── Headline + badges ────────────────────────────────────────────────

    private static void Story(MonthReviewData r, List<Workout> valid, Totals now, Totals was, int prCount, int prevPrs, AppState.PrHistory prs, Func<string, ExerciseType> typeOf)
    {
        // How this month ranks against every month you've lifted
        var months = valid.GroupBy(w => (w.Date.Year, w.Date.Month))
            .Select(g => (Key: g.Key, Lifts: g.Count(),
                Vol: g.Sum(w => w.Exercises.Where(e => typeOf(e.Name) == ExerciseType.Weight).Sum(e => e.Sets.Sum(s => (s.Weight ?? 0) * (s.Reps ?? 0))))))
            .ToList();
        var prMonths = prs.Events.GroupBy(e => (e.Date.Year, e.Date.Month)).ToDictionary(g => g.Key, g => g.Count());
        var key = (r.Year, r.Month);
        bool enough = months.Count >= 3;
        bool mostLifts = enough && months.Where(m => m.Key != key).All(m => m.Lifts < now.Workouts);
        bool mostVol = enough && now.Volume > 0 && months.Where(m => m.Key != key).All(m => m.Vol < now.Volume);
        bool mostPrs = enough && prCount > 0 && prMonths.Where(kv => kv.Key != key).All(kv => kv.Value < prCount);

        if (mostLifts) r.Badges.Add(("crown", "Most lifts of any month"));
        if (mostVol) r.Badges.Add(("layers", "Most volume of any month"));
        if (mostPrs) r.Badges.Add(("trophy", "Most PRs of any month"));

        // Every week of the month had a lift (weeks that are mostly in this month)
        var weeksWithLift = r.Days.Where(d => d.Lifts > 0).Select(d => d.Date.AddDays(-(int)d.Date.DayOfWeek)).ToHashSet();
        var allWeeks = r.Days.Select(d => d.Date.AddDays(-(int)d.Date.DayOfWeek)).GroupBy(w => w).Where(g => g.Count() >= 4).Select(g => g.Key).ToList();
        if (allWeeks.Count > 0 && allWeeks.All(weeksWithLift.Contains)) r.Badges.Add(("flame", "Lifted every week"));

        if (r.FirstMonth)
        {
            r.Headline = "Your first month";
            r.Subline = $"{now.Workouts} lift{(now.Workouts == 1 ? "" : "s")} to get things started. Every number below is the one to beat.";
        }
        else
        {
            r.Headline =
                mostLifts && mostVol ? "Your biggest month ever" :
                mostLifts ? "Your busiest month ever" :
                mostVol ? "Your heaviest month ever" :
                !r.HasPrev ? "Back in action" :
                now.Workouts <= was.Workouts * 0.7 ? "A lighter month" :
                prCount >= 5 && prCount >= prevPrs ? "A month of PRs" :
                now.Workouts >= was.Workouts + 2 ? "Stepping it up" :
                was.Volume > 0 && now.Volume >= was.Volume * 1.1 ? "More work, more gains" :
                prCount > 0 ? "Solid, with new bests" :
                "A steady month";
            var parts = new List<string> { $"{now.Workouts} lift{(now.Workouts == 1 ? "" : "s")}" };
            if (prCount > 0) parts.Add($"{prCount} PR{(prCount == 1 ? "" : "s")}");
            if (now.Volume > 0) parts.Add($"{Short(now.Volume)} lbs moved");
            r.Subline = (parts.Count == 3 ? $"{parts[0]}, {parts[1]} and {parts[2]}" : string.Join(" and ", parts)) + ".";
        }
    }

    // ── Formatting ───────────────────────────────────────────────────────

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static string Join(List<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        2 => $"{items[0]} or {items[1]}",
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} or {items[^1]}"
    };

    public static string Short(double v) => v switch
    {
        >= 1_000_000 => $"{v / 1_000_000:0.##}M",
        >= 10_000 => $"{v / 1000:0.#}K",
        _ => v.ToString("N0")
    };

    private static string Hours(int seconds)
    {
        var h = seconds / 3600; var m = seconds % 3600 / 60;
        return h > 0 ? $"{h}h {m:00}m" : $"{m}m";
    }
}
