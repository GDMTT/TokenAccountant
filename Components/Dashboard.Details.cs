using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using static TokenAccountant.Reports;
using static TokenAccountant.Values;

namespace TokenAccountant.Components;

public partial class Dashboard
{
    private Detail? ResolveDetail()
    {
        if (string.IsNullOrEmpty(Selection) || Selection.Length > 4096) return null;
        SelectionKey? selected;
        try { selected = JsonSerializer.Deserialize<SelectionKey>(WebEncoders.Base64UrlDecode(Selection), Json); }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException) { return null; }
        if (selected?.Args == null) return null;
        var args = selected.Args;
        var repo = args.Length > 0 ? db.Projects.FirstOrDefault(project => project.ProjectName == args[0]) : null;
        switch (selected.Kind)
        {
            case "usage": return UsageDetail("Total token usage", visible);
            case "input": return UsageDetail("Tokens sent", visible);
            case "output": return UsageDetail("Tokens received", visible);
            case "time": return new("Session time", SessionTable(visible));
            case "provider" when args.Length == 1 && Names.TryGetValue(args[0], out var name):
                return UsageDetail(name, visible.Where(scope => scope.Session.Provider == args[0]));
            case "session" when args.Length == 1:
                var match = db.Sessions.FirstOrDefault(s => s.Key == args[0]);
                return match != null ? SessionDetail(match) : null;
            case "turn" when args.Length == 2:
                var session = db.Sessions.FirstOrDefault(s => s.Key == args[0]);
                var turn = session?.Turns.FirstOrDefault(t => t.Id == args[1]);
                return session != null && turn != null ? TurnDetail(session, turn) : null;
            case "activity" when args.Length == 2:
                return new(args[1], ActivityTable(Reports.Activity(db, visible).Where(item => item.Item.Kind == args[0] && item.Item.Name == args[1])));
            case "model" when args.Length == 3:
                var scopes = visible.Where(scope => scope.Session.Provider == args[0]).Select(scope => scope with
                {
                    Calls = scope.Calls.Where(call => call.Model == args[1] && call.Effort == args[2]).ToArray()
                }).Where(scope => scope.Calls.Length > 0).ToArray();
                var calls = scopes.SelectMany(scope => scope.Calls).ToArray();
                return new(args[1] + " · " + args[2], Join(Cards(UsageStats(calls)), Box("Model calls", CallTable(calls)), Box("Sessions", SessionTable(scopes))));
            case "bucket" when args.Length == 3 && long.TryParse(args[0], out var start) && long.TryParse(args[1], out var end) &&
                start >= range.Start && end <= range.End && end > start:
                return BucketDetail(args[2], new(start, end));
            case "pull-list": return new("Closed pull requests", PullTable(engineering.Pulls));
            case "issue-list": return new("Closed issues", IssueTable(engineering.Issues));
            case "test-list": return new("Test runs", TestTable(engineering.Runs));
            case "pull" when args.Length == 2 && repo != null && int.TryParse(args[1], out var pr):
                var pull = repo.Pulls.FirstOrDefault(p => p.Number == pr);
                return pull != null ? PullDetail(repo.ProjectName, pull) : null;
            case "issue" when args.Length == 2 && repo != null && int.TryParse(args[1], out var issueNo):
                var issue = repo.Issues.FirstOrDefault(i => i.Number == issueNo);
                return issue != null ? IssueDetail(repo.ProjectName, issue) : null;
            default: return null;
        }
    }

    private Detail BucketDetail(string label, Period window)
    {
        if (SelectedMetric.Key is "pulls" or "issues" or "lines" or "tests" or "created")
        {
            var records = EngineeringFor(window);
            return new(label, Join(Box("Pull requests", PullTable(records.Pulls)), Box("Issues", IssueTable(records.Issues)), Box("Test runs", TestTable(records.Runs))));
        }
        var scoped = Scope(db.Sessions, window, Provider, ProjectFilter);
        return Current == "skills" ? new(label, ActivityTable(Reports.Activity(db, scoped)
            .Where(item => SelectedMetric.Key.StartsWith(item.Item.Kind, StringComparison.Ordinal)))) : UsageDetail(label, scoped);
    }

    private Detail UsageDetail(string title, IEnumerable<ScopedSession> scopes)
    {
        var items = scopes.OrderByDescending(scope => scope.Session.Start).ToArray();
        return new(title, Join(Cards(UsageStats(items.SelectMany(scope => scope.Calls))), Box("Sessions", SessionTable(items))));
    }

    private static RenderFragment Meta(string text, RenderFragment? link = null) => builder =>
    {
        builder.OpenElement(0, "p");
        builder.AddAttribute(1, "class", "detail-meta");
        builder.AddContent(2, text);
        if (link != null)
        {
            builder.AddContent(3, " · ");
            builder.AddContent(4, link);
        }
        builder.CloseElement();
    };

    private Detail SessionDetail(Session session)
    {
        var title = Names.GetValueOrDefault(session.Provider, session.Provider) + " session";
        var meta = string.Join(" · ", new[] { ProjectOf(session), When(session.Start), Duration(Elapsed(session.Start, session.End)), session.Source, session.Branch }.Where(label => label.Length > 0));
        var callsByTurn = session.Calls.ToLookup(call => call.Turn);
        var turns = Table(["Turn", "Started", "Duration", "Total", "Thinking tokens", "Thinking time"], session.Turns.Select((turn, index) =>
        {
            var usage = Usage.Sum(callsByTurn[turn.Id]);
            return new[]
            {
                Jump(DetailUrl("turn", session.Key, turn.Id), turn.Counted ? "Turn " + (index + 1) : "Background"),
                Text(When(turn.Start)), Text(Duration(Elapsed(turn.Start, turn.End))), Numeric(usage.Total),
                Numeric(usage.Reasoning), Text(Duration(usage.Thinking))
            };
        }));
        return new(title, Join(Meta(meta), Cards(UsageStats(session.Calls)), Box("Turns", turns), Box("Model calls", CallTable(session.Calls)),
            Box("Activity", ActivityTable(Reports.Activity(db, [Full(session)]))), Box("Pull request links", LinkForms(session))));
    }

    private Detail TurnDetail(Session session, Turn turn)
    {
        var calls = session.Calls.Where(call => call.Turn == turn.Id).ToArray();
        var items = Reports.Activity(db, [Full(session)]).Where(item => item.Item.Turn == turn.Id);
        return new("Session turn", Join(Meta(When(turn.Start) + " · " + Duration(Elapsed(turn.Start, turn.End)),
                Jump(DetailUrl("session", session.Key), "Back to session")), Cards(UsageStats(calls)), Box("Model calls", CallTable(calls)),
            Box("Activity", ActivityTable(items))));
    }

    private Detail PullDetail(string repo, Pull pull)
    {
        var totals = PullTotals(db, repo, pull);
        var cutoff = Time(pull.ClosedAt) ?? Time(pull.MergedAt);
        var scopes = cutoff.HasValue ? Scope(totals.Links.Select(item => item.Session), new(0, cutoff.Value + 1)) : [];
        var calls = scopes.SelectMany(scope => scope.Calls).ToArray();
        var sessions = Table(["Session", "Attribution", "Turns"], totals.Links.Select(entry => new[]
        {
            Jump(DetailUrl("session", entry.Session.Key), ProviderLabel(entry.Session.Provider), ShortId(entry.Session)),
            Text(entry.Match), Numeric(entry.Session.Turns.LongCount(turn => turn.Counted && turn.Start <= cutoff))
        }), "Link a session from its details, or match a unique repository branch.");
        var issues = Table(["Related issue"], pull.Issues.Select(issue => new[]
        {
            External(GitHubUrl(issue.Project, "issues", issue.Number), issue.Project + " #" + issue.Number)
        }), "No linked issues were reported.");
        return new(repo + " #" + pull.Number, Join(
            Meta(pull.Title + " · " + When(cutoff), External(GitHubUrl(repo, "pull", pull.Number), "View on GitHub ↗")),
            Cards([
                new("Lines added", Number(pull.Additions), Number(pull.Deletions) + " removed", "↗"),
                new("Linked sessions", Number(totals.Sessions), Number(totals.Turns) + " turns before closure", "◷"),
                new("Tests created", Number(Sum(totals.TestRuns.Select(run => run.Created))), "Reported new test cases", "◇"),
                new("Test outcomes", Number(Sum(totals.TestRuns.Select(run => run.Passed))),
                    Number(Sum(totals.TestRuns.Select(run => run.Failed))) + " failed · " + Number(Sum(totals.TestRuns.Select(run => run.Skipped))) + " skipped", "✓")
            ]), Cards(UsageStats(calls)), Box("Sessions to close", sessions), Box("Related issues", issues),
            Box("Test runs through closure", TestTable(totals.TestRuns)), Box("Skills, tools & agents", ActivityTable(Reports.Activity(db, scopes))),
            Box("Models & effort", CallTable(calls))));
    }

    private Detail IssueDetail(string repo, Issue issue)
    {
        var cutoff = Time(issue.ClosedAt);
        var pulls = db.Projects.SelectMany(p => p.Pulls.Where(pull => pull.Issues.Any(item => item.Project == repo && item.Number == issue.Number))
            .Select(pull => (Repo: p.ProjectName, Pull: pull))).ToArray();
        var runs = db.TestRuns.Where(run => run.At <= cutoff && ((run.Project == repo && run.Issue == issue.Number) ||
            pulls.Any(pull => pull.Repo == run.Project && pull.Pull.Number == run.Pr)));
        return new(repo + " #" + issue.Number, Join(
            Meta(issue.Title + " · " + When(cutoff), External(GitHubUrl(repo, "issues", issue.Number), "View on GitHub ↗")),
            Box("Related pull requests", PullTable(pulls)), Box("Test runs through closure", TestTable(runs))));
    }

    private static string GitHubUrl(string repo, string kind, int number) =>
        "https://github.com/" + string.Join('/', repo.Split('/').Select(Uri.EscapeDataString)) + "/" + kind + "/" + number.ToString(CultureInfo.InvariantCulture);
}
