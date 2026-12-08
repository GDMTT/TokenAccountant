using Microsoft.AspNetCore.Components;
using static TokenAccountant.Reports;
using static TokenAccountant.Values;

namespace TokenAccountant.Components;

public partial class Dashboard
{
    private static RenderFragment Text(string? value) => builder => builder.AddContent(0, value);
    private static RenderFragment Numeric(long? value) => Text(Number(value));
    private static RenderFragment Jump(string url, string label, string? note = null) => Jump(url, Text(label), note);
    private static RenderFragment Jump(string url, RenderFragment label, string? note = null) => builder =>
    {
        builder.OpenElement(0, "a");
        builder.AddAttribute(1, "class", "text-button");
        builder.AddAttribute(2, "href", url);
        builder.AddContent(3, label);
        if (note != null)
        {
            builder.OpenElement(4, "small");
            builder.AddContent(5, note);
            builder.CloseElement();
        }
        builder.CloseElement();
    };
    private static RenderFragment External(string url, string label) => builder =>
    {
        builder.OpenElement(0, "a");
        builder.AddAttribute(1, "href", url);
        builder.AddAttribute(2, "target", "_blank");
        builder.AddAttribute(3, "rel", "noopener");
        builder.AddContent(4, label);
        builder.CloseElement();
    };
    private static RenderFragment Table(string[] headers, IEnumerable<RenderFragment[]> rows, string? empty = null) => builder =>
    {
        builder.OpenComponent<DataTable>(0);
        builder.AddComponentParameter(1, nameof(DataTable.Headers), headers);
        builder.AddComponentParameter(2, nameof(DataTable.Rows), rows);
        if (empty != null) builder.AddComponentParameter(3, nameof(DataTable.EmptyText), empty);
        builder.CloseComponent();
    };
    private static RenderFragment Box(string title, RenderFragment content) => builder =>
    {
        builder.OpenComponent<Panel>(0);
        builder.AddComponentParameter(1, nameof(Panel.Title), title);
        builder.AddComponentParameter(2, nameof(Panel.ChildContent), content);
        builder.CloseComponent();
    };
    private static RenderFragment Cards(StatCards.Stat[] stats) => builder =>
    {
        builder.OpenComponent<StatCards>(0);
        builder.AddComponentParameter(1, nameof(StatCards.Items), stats);
        builder.CloseComponent();
    };
    private static RenderFragment Join(params RenderFragment[] sections) => builder =>
    {
        foreach (var section in sections) builder.AddContent(0, section);
    };
    private static string ShortId(Session session) => session.Id[..Math.Min(12, session.Id.Length)] + (session.Parent != null ? " · agent" : "");
    private RenderFragment SessionTable(IEnumerable<ScopedSession> scopes) =>
        Table(["Provider / session", "Project", "Started", "Duration", "Turns", "Sent", "Received", "Total"], scopes.Select(scope =>
        {
            var session = scope.Session;
            var usage = Usage.Sum(scope.Calls);
            return new[]
            {
                Jump(DetailUrl("session", session.Key), ProviderLabel(session.Provider), ShortId(session)),
                Text(ProjectLabel(ProjectOf(session))), Text(When(session.Start)), Text(Duration(scope.WindowTime)),
                Numeric(scope.Turns.LongCount(t => t.Counted)), Numeric(usage.Input), Numeric(usage.Output), Numeric(usage.Total)
            };
        }));

    private static RenderFragment CallTable(IEnumerable<ModelCall> calls) =>
        Table(["Time", "Model", "Effort", "Sent", "Received", "Total", "Thinking tokens", "Thinking time", "Model latency"],
            calls.Select(call => new[]
            {
                Text(When(call.At)), Text(call.Model), Text(call.Effort), Numeric(call.Input), Numeric(call.Output),
                Numeric(call.Total), Numeric(call.Reasoning), Text(Duration(call.Thinking)), Text(Duration(call.Duration))
            }));

    private static string ActivityTitle(string kind) => kind switch { "skill" => "Skills", "tool" => "Tools", _ => "Agents" };
    private static string Estimate(bool estimated, string value) => estimated && value != "—" ? "≈ " + value : value;

    private RenderFragment ActivityTable(IEnumerable<ActivityUse> items) => Table(
        ["Name", "Type", "When", "Duration", "Sent", "Received", "Total", "Thinking tokens", "Thinking time", "Status"],
        items.OrderByDescending(item => item.Item.At).Select(use => new[]
        {
            Jump(DetailUrl("session", use.Session.Key), use.Item.Name), Text(use.Item.Kind), Text(When(use.Item.At)),
            Text(Estimate(use.EstimatedTime, Duration(use.Duration))), Text(Estimate(use.Estimated, Number(use.Usage.Input))),
            Text(Estimate(use.Estimated, Number(use.Usage.Output))), Text(Estimate(use.Estimated, Number(use.Usage.Total))),
            Numeric(use.Usage.Reasoning), Text(Duration(use.Usage.Thinking)), Text(use.Item.Status ?? "—")
        }));

    private RenderFragment ActivityTotals(string kind) =>
        Table(["Name", "Uses", "Time", "Sent", "Received", "Total", "Failures"], activities.Where(use => use.Item.Kind == kind)
            .GroupBy(use => use.Item.Name).OrderByDescending(group => group.Count()).Select(group =>
            {
                var estimate = group.Any(use => use.Estimated);
                return new[]
                {
                    Jump(DetailUrl("activity", kind, group.Key), group.Key), Numeric(group.Count()),
                    Text(Estimate(group.Any(use => use.EstimatedTime), Duration(Sum(group.Select(use => use.Duration))))),
                    Text(Estimate(estimate, Number(Sum(group.Select(use => use.Usage.Input))))),
                    Text(Estimate(estimate, Number(Sum(group.Select(use => use.Usage.Output))))),
                    Text(Estimate(estimate, Number(Sum(group.Select(use => use.Usage.Total))))),
                    group.Any(use => use.Item.Status != null)
                        ? Numeric(group.LongCount(use => use.Item.Status?.Contains("fail", StringComparison.OrdinalIgnoreCase) == true ||
                            use.Item.Status?.Contains("error", StringComparison.OrdinalIgnoreCase) == true)) : Text("—")
                };
            }));

    private RenderFragment ModelTable() => Table(
        ["Provider", "Model", "Effort", "Calls", "Sent", "Received", "Total", "Thinking tokens", "Thinking time", "Model latency"],
        visible.SelectMany(scope => scope.Calls.Select(call => (scope.Session.Provider, Call: call))).GroupBy(item => (item.Provider, item.Call.Model, item.Call.Effort))
            .OrderByDescending(group => Sum(group.Select(item => item.Call.Total))).Select(group =>
            {
                var calls = group.Select(item => item.Call).ToArray();
                var usage = Usage.Sum(calls);
                return new[]
                {
                    ProviderLabel(group.Key.Provider), Jump(DetailUrl("model", group.Key.Provider, group.Key.Model, group.Key.Effort), group.Key.Model),
                    Text(group.Key.Effort), Numeric(calls.Length), Numeric(usage.Input), Numeric(usage.Output), Numeric(usage.Total),
                    Numeric(usage.Reasoning), Text(Duration(usage.Thinking)), Text(Duration(Sum(calls.Select(call => call.Duration))))
                };
            }));

    private RenderFragment RepositoryTable() => Table(
        ["Project", "Sessions", "Tokens", "Session time", "PRs closed", "Issues closed", "Tests created"],
        visible.Select(item => ProjectOf(item.Session)).Concat(engineering.Pulls.Select(p => p.Repo)).Concat(engineering.Issues.Select(p => p.Repo))
            .Concat(engineering.Runs.Select(run => run.Project)).Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(repo =>
            {
                var local = visible.Where(item => ProjectOf(item.Session) == repo).ToArray();
                bool synced = db.Projects.Any(project => project.ProjectName == repo);
                return new[]
                {
                    Jump(ViewUrl("projects", repo), ProjectLabel(repo)), Numeric(local.Length),
                    Numeric(Usage.Sum(local.SelectMany(item => item.Calls)).Total), Text(Duration(Sum(local.Select(item => item.WindowTime)))),
                    Numeric(synced ? engineering.Pulls.LongCount(item => item.Repo == repo) : null),
                    Numeric(synced ? engineering.Issues.LongCount(item => item.Repo == repo) : null),
                    Numeric(Sum(engineering.Runs.Where(run => run.Project == repo).Select(run => run.Created)))
                };
            }));

    private RenderFragment PullTable(IEnumerable<(string Repo, Pull Pull)> pulls) => Table(
        ["Pull request", "Closed", "Status", "Lines added", "Sessions", "Turns", "Tests created", "Passed", "Failed"],
        pulls.OrderByDescending(item => Time(item.Pull.ClosedAt)).Select(item =>
        {
            var (repo, pull) = item;
            var matching = PullTotals(db, repo, pull);
            return new[]
            {
                Jump(DetailUrl("pull", repo, pull.Number.ToString()), "#" + pull.Number + " " + pull.Title, repo),
                Text(When(Time(pull.ClosedAt))), Text(pull.MergedAt != null ? "Merged" : "Closed"), Numeric(pull.Additions),
                Numeric(matching.Sessions), Numeric(matching.Turns), Numeric(Sum(matching.TestRuns.Select(run => run.Created))),
                Numeric(Sum(matching.TestRuns.Select(run => run.Passed))), Numeric(Sum(matching.TestRuns.Select(run => run.Failed)))
            };
        }));

    private RenderFragment IssueTable(IEnumerable<(string Repo, Issue Issue)> issues) => Table(["Issue", "Title", "Closed"],
        issues.OrderByDescending(item => Time(item.Issue.ClosedAt)).Select(item => new[]
        {
            Jump(DetailUrl("issue", item.Repo, item.Issue.Number.ToString()), "#" + item.Issue.Number, item.Repo),
            Text(item.Issue.Title), Text(When(Time(item.Issue.ClosedAt)))
        }));

    private static RenderFragment TestTable(IEnumerable<TestRun> runs) => Table(
        ["Run", "Repository", "Pull request", "Issue", "Executed", "Created", "Passed", "Failed", "Skipped"],
        runs.OrderByDescending(run => run.At).Select(run => new[]
        {
            Text(run.Id), Text(run.Project), Text(run.Pr > 0 ? "#" + run.Pr : "—"), Text(run.Issue > 0 ? "#" + run.Issue : "—"),
            Text(When(run.At)), Numeric(run.Created), Numeric(run.Passed), Numeric(run.Failed), Numeric(run.Skipped)
        }));

    private RenderFragment SourceTable()
    {
        Dictionary<string, string> descriptions = new()
        {
            ["codex"] = "Codex rollouts and archived sessions",
            ["copilot"] = "GitHub Copilot CLI and app session history where stored locally",
            ["claude"] = "Claude Code project history and subagent logs",
            ["antigravity"] = "Antigravity desktop, IDE, and CLI SQLite conversations",
            ["chatgpt"] = "Import conversations.json or a numbered conversations file"
        };
        return Table(["Provider", "Source", "Sessions", "Scan status"], Names.Select(provider =>
        {
            var source = status.Sources.GetValueOrDefault(provider.Key);
            var label = provider.Key == "chatgpt" ? "File import" : source == null ? "Waiting for scan" :
                source.Errors > 0 ? $"{source.Found} files · {source.Errors} read errors" :
                source.Found > 0 ? source.Found + " files found" : "No files found";
            return new[] { ProviderLabel(provider.Key), Text(descriptions[provider.Key]), Numeric(db.Sessions.LongCount(s => s.Provider == provider.Key)), Text(label) };
        }));
    }

    private RenderFragment SyncedTable() => Table(["Repository", "Closed PRs", "Closed issues", "Last synced"], db.Projects.Select(p => new[]
    {
        Jump(ViewUrl("projects", p.ProjectName), p.ProjectName), Numeric(p.Pulls.Length), Numeric(p.Issues.Length), Text(When(p.Synced))
    }));
}
