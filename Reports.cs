using System.Globalization;
using static TokenAccountant.Values;

namespace TokenAccountant;

public sealed record ScopedSession(Session Session, ModelCall[] Calls, Turn[] Turns, Activity[] Activity, long? WindowTime);
public sealed record ActivityUse(Session Session, Activity Item, Usage Usage, long? Duration, bool Estimated, bool EstimatedTime);
public sealed record PullReport((Session Session, string Match)[] Links, TestRun[] TestRuns, int Sessions, int Turns);

internal static class Reports
{
    internal static readonly Dictionary<string, string> Names = new()
    {
        ["codex"] = "Codex", ["copilot"] = "GitHub Copilot", ["claude"] = "Claude Code", ["antigravity"] = "Antigravity", ["chatgpt"] = "ChatGPT"
    };
    internal static readonly Dictionary<string, string> Colors = new()
    {
        ["codex"] = "#7265ef", ["copilot"] = "#39aa88", ["claude"] = "#e48a66", ["antigravity"] = "#408de5", ["chatgpt"] = "#a675db"
    };
    internal static string ProjectOf(Session s) => s.Project.Length == 0 ? "Unassigned" : s.Project;
    internal static string ProjectLabel(string project) =>
        Repository(project) == project ? project : project.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? project;
    internal static string Number(long? number) => number?.ToString("N0", CultureInfo.CurrentCulture) ?? "—";
    internal static string Compact(long? number)
    {
        if (number is not { } n) return "—";
        return n switch
        {
            >= 1_000_000_000 => (n / 1_000_000_000d).ToString("0.#") + "B",
            >= 1_000_000 => (n / 1_000_000d).ToString("0.#") + "M",
            >= 1_000 => (n / 1_000d).ToString("0.#") + "K",
            _ => Number(n)
        };
    }
    internal static string Duration(long? ms)
    {
        if (ms is not { } value) return "—";
        if (value < 1000) return value + " ms";
        var seconds = (long)Math.Round(value / 1000d);
        if (seconds < 60) return seconds + "s";
        if (seconds < 3600) return $"{seconds / 60}m {seconds % 60}s";
        return $"{seconds / 3600}h {seconds % 3600 / 60}m";
    }

    internal static ScopedSession[] Scope(IEnumerable<Session> sessions, Period window, string? provider = null, string? project = null) =>
        sessions.Where(s => (string.IsNullOrEmpty(provider) || s.Provider == provider) &&
            (string.IsNullOrEmpty(project) || ProjectOf(s) == project) && s.Start < window.End && s.End >= window.Start)
        .Select(s => new ScopedSession(s, s.Calls.Where(call => window.Includes(call.At ?? s.End)).ToArray(),
            s.Turns.Where(turn => window.Includes(turn.Start ?? turn.End ?? s.Start)).ToArray(),
            s.Activity.Where(item => window.Includes(item.At ?? s.End)).ToArray(),
            Math.Max(0, Math.Min(s.End!.Value, window.End) - Math.Max(s.Start!.Value, window.Start))))
        .ToArray();

    internal static ScopedSession Full(Session s) => new(s, s.Calls.ToArray(), s.Turns.ToArray(), s.Activity.ToArray(), Elapsed(s.Start, s.End));

    internal static ActivityUse[] Activity(Snapshot db, IEnumerable<ScopedSession> scopes)
    {
        var byId = db.Sessions.ToDictionary(s => s.Key);
        return scopes.SelectMany(scope =>
        {
            var session = scope.Session;
            var skills = session.Activity.Where(item => item.Kind == "skill").OrderBy(item => item.At).ToArray();
            var perTurn = skills.Where(item => item.Turn != null).ToLookup(item => item.Turn);
            var assignments = new Dictionary<Activity, List<ModelCall>>(ReferenceEqualityComparer.Instance);
            foreach (var call in scope.Calls)
            {
                var skill = perTurn[call.Turn].LastOrDefault(item => item.At <= call.At);
                if (skill == null) continue;
                if (!assignments.TryGetValue(skill, out var calls)) assignments[skill] = calls = [];
                calls.Add(call);
            }
            return scope.Activity.Select(item =>
            {
                var child = item.Child is { } id ? byId.GetValueOrDefault(session.Provider + ":" + id) : null;
                var usage = child == null ? new Usage(item.Input, item.Output, item.Total) : Usage.Sum(child.Calls);
                var duration = item.Duration ?? Elapsed(child?.Start, child?.End);
                bool estimated = false, estimatedTime = false;
                if (item.Kind == "skill")
                {
                    if (usage.Total == null && usage.Input == null && usage.Output == null && assignments.TryGetValue(item, out var calls))
                    {
                        usage = Usage.Sum(calls);
                        estimated = usage.Total != null;
                    }
                    if (duration == null && item.At.HasValue)
                    {
                        var end = session.Turns.Find(turn => turn.Id == item.Turn)?.End;
                        var next = perTurn[item.Turn].FirstOrDefault(skill => skill.At > item.At)?.At;
                        var until = end.HasValue && next.HasValue ? Math.Min(end.Value, next.Value) : next ?? end;
                        if (until >= item.At) duration = until - item.At;
                        estimatedTime = duration.HasValue;
                    }
                }
                return new ActivityUse(session, item, usage, duration, estimated, estimatedTime);
            });
        }).ToArray();
    }

    internal static PullReport PullTotals(Snapshot db, string project, Pull pull)
    {
        var explicitLinks = db.Links.Where(link => link.Project == project && link.Pr == pull.Number).Select(link => link.Session).ToHashSet();
        var explicitSessions = db.Links.Select(link => link.Session).ToHashSet();
        var repo = db.Projects.FirstOrDefault(item => item.ProjectName == project);
        var unique = pull.HeadRefName.Length > 0 && !pull.IsCrossRepository && repo?.Pulls.Count(other => other.HeadRefName == pull.HeadRefName) == 1;
        var start = Time(pull.CreatedAt);
        var cutoff = Time(pull.ClosedAt) ?? Time(pull.MergedAt);
        Dictionary<string, (Session, string)> links = [];
        foreach (var s in db.Sessions)
        {
            if (explicitLinks.Contains(s.Key)) links[s.Key] = (s, "Manual");
            else if (unique && s.Project == project && s.Branch == pull.HeadRefName && s.Start >= start && s.Start <= cutoff && !explicitSessions.Contains(s.Key))
                links[s.Key] = (s, "Branch + dates");
        }
        foreach (var s in db.Sessions)
            if (s.Parent != null && !links.ContainsKey(s.Key) && links.ContainsKey(s.Provider + ":" + s.Parent) && s.Start <= cutoff)
                links[s.Key] = (s, "Child agent");
        var runs = db.TestRuns.Where(run => run.At <= cutoff && ((run.Project == project && run.Pr == pull.Number) ||
            (run.Issue > 0 && pull.Issues.Any(issue => issue.Project == run.Project && issue.Number == run.Issue)))).ToArray();
        return new(links.Values.ToArray(), runs, links.Values.Count(item => string.IsNullOrEmpty(item.Item1.Parent)),
            links.Values.SelectMany(item => item.Item1.Turns).Count(turn => turn.Counted && turn.Start <= cutoff));
    }
}
