using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using static TokenAccountant.Reports;
using static TokenAccountant.Values;
using Stat = TokenAccountant.Components.StatCards.Stat;
using Option = TokenAccountant.Components.UsageChart.Option;
using Bucket = TokenAccountant.Components.UsageChart.Bucket;

namespace TokenAccountant.Components;

public partial class Dashboard
{
    [Inject] private Storage Store { get; set; } = default!;
    [Inject] private Scanner Scanner { get; set; } = default!;
    [Parameter] public string? Section { get; set; }
    [SupplyParameterFromQuery(Name = "period")] public string? Days { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public string? From { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? To { get; set; }
    [SupplyParameterFromQuery(Name = "provider")] public string? Provider { get; set; }
    [SupplyParameterFromQuery(Name = "project")] public string? ProjectFilter { get; set; }
    [SupplyParameterFromQuery(Name = "metric")] public string? Metric { get; set; }
    [SupplyParameterFromQuery(Name = "rows")] public int? RowLimit { get; set; }
    [SupplyParameterFromQuery(Name = "detail")] public string? Selection { get; set; }
    [SupplyParameterFromQuery(Name = "notice")] public string? Notice { get; set; }
    [SupplyParameterFromQuery(Name = "error")] public string? Error { get; set; }

    private static readonly Dictionary<string, (string Title, string Description, string Icon)> Pages = new()
    {
        ["overview"] = ("Overview", "Usage, time, and activity across your AI tools.", "◫"),
        ["sessions"] = ("Sessions", "Inspect turns, model calls, tools, and agents for each session.", "◷"),
        ["projects"] = ("Projects", "Track repository activity, pull requests, issues, and test results.", "◇"),
        ["skills"] = ("Skills & tools", "See which skills, tools, and agents ran and what each use cost.", "✧"),
        ["models"] = ("Models & thinking", "Compare token usage, reasoning effort, thinking time, and model latency.", "⬡"),
        ["sources"] = ("Data sources", "Manage local history, GitHub repositories, and telemetry imports.", "↯")
    };
    private static readonly Option[] Metrics =
    [
        new("tokens", "Tokens", ["Sent", "Received", "Unsplit"]), new("reasoning", "Thinking tokens", ["Thinking tokens"]),
        new("thinking", "Thinking time", ["Thinking time"]), new("time", "Session time", ["Session time"]),
        new("activeTime", "Turn time", ["Turn time"]), new("turns", "Turns", ["Turns"]),
        new("skills", "Skill uses", ["Skills"]), new("tools", "Tool calls", ["Tools"]), new("agents", "Agent runs", ["Agents"]),
        new("skillTokens", "Skill tokens", ["Sent", "Received", "Unsplit"]), new("skillTime", "Skill time", ["Skill time"]),
        new("toolTime", "Tool time", ["Tool time"]), new("agentTime", "Agent time", ["Agent time"]),
        new("pulls", "Closed PRs", ["Merged", "Closed without merge"]), new("issues", "Closed issues", ["Closed issues"]),
        new("lines", "Lines added", ["Lines added"]), new("tests", "Test outcomes", ["Passed", "Failed"]), new("created", "Tests created", ["Tests created"])
    ];
    private sealed record Engineering((string Repo, Pull Pull)[] Pulls, (string Repo, Issue Issue)[] Issues, TestRun[] Runs);
    private sealed record SelectionKey(string Kind, string[] Args);
    private sealed record Detail(string Title, RenderFragment Content);
    private Snapshot db = new([], [], [], [], []);
    private ScanStatus status = new(false, null, null, [], "");
    private Period range;
    private ScopedSession[] visible = [];
    private Usage totals = new();
    private Turn[] humanTurns = [];
    private Option[] MetricChoices = [];
    private Option SelectedMetric = Metrics[0];
    private Bucket[] buckets = [];
    private string[] ProjectNames = [];
    private Engineering engineering = new([], [], []);
    private ActivityUse[] activities = [];
    private Detail? detail;

    private string Current => Section != null && Pages.ContainsKey(Section) ? Section : "overview";
    private int Limit => Math.Clamp(RowLimit ?? 30, 1, 10000);
    private string ScanLabel => status.Scanning ? "Scanning local history…" : status.Sources.Values.Any(source => source.Errors > 0)
        ? "Scan finished with read errors" : status.LastScan.HasValue ? "Telemetry up to date" : "Ready";
    private long? MeanTurn => humanTurns.Select(t => Elapsed(t.Start, t.End)).Where(ms => ms != null).DefaultIfEmpty().Average() is { } average
        ? (long)Math.Round(average) : null;
    private Func<long?, string> ChartFormat => SelectedMetric.Key is "time" or "thinking" || SelectedMetric.Key.EndsWith("Time") ? Duration : Compact;
    private bool RepoSynced => db.Projects.Any(repo => string.IsNullOrEmpty(ProjectFilter) || repo.ProjectName == ProjectFilter);

    protected override void OnParametersSet()
    {
        db = Store.Read();
        status = Scanner.Status;
        var choices = Current switch
        {
            "projects" => new[] {"pulls", "issues", "lines", "tests", "created", "tokens", "time"},
            "skills" => ["skills", "skillTokens", "skillTime", "tools", "toolTime", "agents", "agentTime"],
            "sessions" => ["time", "activeTime", "turns", "tokens"],
            "models" => ["reasoning", "thinking", "tokens"],
            _ => ["tokens", "reasoning", "thinking", "time", "activeTime", "turns"]
        };
        MetricChoices = choices.Select(key => Metrics.First(metric => metric.Key == key)).ToArray();
        SelectedMetric = MetricChoices.FirstOrDefault(metric => metric.Key == Metric) ?? MetricChoices[0];
        Days = Days is "7" or "90" or "all" or "custom" ? Days : "30";
        range = FilterRange();
        visible = Scope(db.Sessions, range, Provider, ProjectFilter);
        totals = Usage.Sum(visible.SelectMany(scope => scope.Calls));
        humanTurns = visible.SelectMany(scope => scope.Turns).Where(turn => turn.Counted).ToArray();
        ProjectNames = db.Sessions.Select(ProjectOf).Concat(db.Projects.Select(p => p.ProjectName))
            .Concat(db.TestRuns.Select(run => run.Project)).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (Current == "skills") activities = Reports.Activity(db, visible);
        if (Current == "projects") engineering = EngineeringFor(range);
        buckets = Current == "sources" ? [] : ChartBuckets();
        detail = ResolveDetail();
    }

    private static long Start(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)).ToUnixTimeMilliseconds();
    private static DateOnly LocalDate(long stamp) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(stamp).LocalDateTime);
    private static string When(long? stamp) => stamp is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("g") : "—";
    private static string Percent(double value) => value.ToString("0.###", CultureInfo.InvariantCulture) + "%";

    private Period FilterRange()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var tomorrow = Start(today.AddDays(1));
        if (Days == "custom")
        {
            var earliest = DateOnly.TryParseExact(From, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) && first.Year > 1
                ? Start(first) : Start(today.AddDays(-29));
            var last = DateOnly.TryParseExact(To, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through) && through.Year < 9999
                ? Start(through.AddDays(1)) : tomorrow;
            return new(earliest, last);
        }
        if (Days == "all")
        {
            var recordings = db.Sessions.Select(session => session.Start).Concat(db.TestRuns.Select(run => (long?)run.At))
                .Concat(db.Projects.SelectMany(project => project.Pulls.Select(p => Time(p.ClosedAt)).Concat(project.Issues.Select(issue => Time(issue.ClosedAt)))))
                .Where(at => at.HasValue).Select(at => at!.Value).ToArray();
            var first = recordings.Append(Start(today)).Min();
            var last = recordings.Concat(db.Sessions.Select(s => s.End ?? 0)).Append(Start(today)).Max();
            return new(Start(LocalDate(first)), Start(LocalDate(last).AddDays(1)));
        }
        return new(Start(today.AddDays(1 - int.Parse(Days!, CultureInfo.InvariantCulture))), tomorrow);
    }

    private static string PathFor(string page) => page == "overview" ? "/" : "/" + page;
    private Dictionary<string, string> FilterFields(bool includeMetric = true)
    {
        Dictionary<string, string> fields = [];
        void Put(string key, string? value) { if (!string.IsNullOrEmpty(value)) fields[key] = value; }
        if (Days != "30") Put("period", Days);
        if (Days == "custom") { Put("from", From); Put("to", To); }
        Put("provider", Provider);
        Put("project", ProjectFilter);
        if (includeMetric && SelectedMetric.Key != MetricChoices[0].Key) Put("metric", SelectedMetric.Key);
        return fields;
    }
    private string ViewUrl(string page, string? selectedProject = null, int? rowLimit = null, bool preserveDetail = false)
    {
        var fields = FilterFields(page == Current);
        if (selectedProject != null) fields["project"] = selectedProject;
        if (rowLimit.HasValue || (page == Current && RowLimit.HasValue)) fields["rows"] = (rowLimit ?? Limit).ToString(CultureInfo.InvariantCulture);
        if (preserveDetail && Selection != null) fields["detail"] = Selection;
        return QueryHelpers.AddQueryString(PathFor(page), fields.Select(item => new KeyValuePair<string, string?>(item.Key, item.Value)));
    }
    private string DetailUrl(string kind, params string[] args) => QueryHelpers.AddQueryString(ViewUrl(Current), "detail",
        WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new SelectionKey(kind, args), Json))) + "#report-details";

    private Engineering EngineeringFor(Period window)
    {
        var repos = db.Projects.Where(repo => string.IsNullOrEmpty(ProjectFilter) || repo.ProjectName == ProjectFilter);
        return new(repos.SelectMany(repo => repo.Pulls.Where(pull => window.Includes(Time(pull.ClosedAt))).Select(pull => (repo.ProjectName, pull))).ToArray(),
            repos.SelectMany(repo => repo.Issues.Where(issue => window.Includes(Time(issue.ClosedAt))).Select(issue => (repo.ProjectName, issue))).ToArray(),
            db.TestRuns.Where(run => (string.IsNullOrEmpty(ProjectFilter) || run.Project == ProjectFilter) && window.Includes(run.At)).ToArray());
    }

    private Bucket[] ChartBuckets()
    {
        if (range.Start >= range.End) return [];
        var first = LocalDate(range.Start);
        var last = LocalDate(range.End);
        var days = last.DayNumber - first.DayNumber;
        var step = days <= 32 ? 1 : days <= 224 ? 7 : (int)Math.Ceiling(days / 24d);
        List<Bucket> values = [];
        for (var date = first; date < last;)
        {
            var next = date.AddDays(Math.Min(step, last.DayNumber - date.DayNumber));
            var window = new Period(Start(date), Start(next));
            var scoped = Scope(visible.Select(scope => scope.Session), window);
            string tick = date.ToString("MMM d");
            string label = tick + (step > 1 ? " – " + next.AddDays(-1).ToString("MMM d") : "");
            values.Add(new(label, tick, BucketValues(scoped, window),
                DetailUrl("bucket", window.Start.ToString(CultureInfo.InvariantCulture), window.End.ToString(CultureInfo.InvariantCulture), label)));
            date = next;
        }
        return values.ToArray();
    }

    private static long?[] TokenSeries(Usage usage) =>
        [usage.Input, usage.Output, usage.Total.HasValue ? Math.Max(0, usage.Total.Value - (usage.Input ?? 0) - (usage.Output ?? 0)) : null];

    private long?[] BucketValues(ScopedSession[] scoped, Period window)
    {
        var key = SelectedMetric.Key;
        if (key is "tokens" or "reasoning" or "thinking")
        {
            var usage = Usage.Sum(scoped.SelectMany(item => item.Calls));
            return key switch { "tokens" => TokenSeries(usage), "reasoning" => [usage.Reasoning], _ => [usage.Thinking] };
        }
        if (key == "time") return [Sum(scoped.Select(scope => scope.WindowTime))];
        if (key is "turns" or "activeTime")
        {
            var turns = scoped.SelectMany(scope => scope.Turns).Where(turn => turn.Counted);
            return key == "turns" ? [turns.LongCount()] : [Sum(turns.Select(turn => Elapsed(turn.Start, turn.End)))];
        }
        if (key is "skills" or "tools" or "agents") return [scoped.SelectMany(scope => scope.Activity).LongCount(item => item.Kind == key[..^1])];
        if (key is "skillTokens" or "skillTime" or "toolTime" or "agentTime")
        {
            var uses = Reports.Activity(db, scoped).Where(item => key.StartsWith(item.Item.Kind, StringComparison.Ordinal)).ToArray();
            if (key == "skillTokens")
                return TokenSeries(new(Sum(uses.Select(use => use.Usage.Input)), Sum(uses.Select(use => use.Usage.Output)), Sum(uses.Select(use => use.Usage.Total))));
            return [Sum(uses.Select(use => use.Duration))];
        }
        var repo = EngineeringFor(window);
        return key switch
        {
            "pulls" => [repo.Pulls.LongCount(p => p.Pull.MergedAt != null), repo.Pulls.LongCount(p => p.Pull.MergedAt == null)],
            "issues" => [repo.Issues.LongLength],
            "lines" => [Sum(repo.Pulls.Select(p => (long?)p.Pull.Additions))],
            "created" => [Sum(repo.Runs.Select(run => run.Created))],
            _ => [Sum(repo.Runs.Select(run => run.Passed)), Sum(repo.Runs.Select(run => run.Failed))]
        };
    }

    private Stat[] OverviewStats() =>
    [
        new("Total tokens", Compact(totals.Total), VisibleCallCount + " model calls with usage", "◫", DetailUrl("usage")),
        new("Tokens sent", Compact(totals.Input), "Input tokens", "↗", DetailUrl("input")),
        new("Tokens received", Compact(totals.Output), "Output tokens", "↙", DetailUrl("output")),
        new("Session time", Duration(Sum(visible.Select(scope => scope.WindowTime))), visible.Length + " recorded sessions", "◷", DetailUrl("time"))
    ];
    private int VisibleCallCount => visible.SelectMany(s => s.Calls).Count(call => call.Total.HasValue);
    private static Stat[] UsageStats(IEnumerable<ModelCall> calls)
    {
        var items = calls.ToArray();
        var total = Usage.Sum(items);
        return
        [
            new("Total tokens", Number(total.Total), items.Count(call => call.Total.HasValue) + " calls with usage", "◫"),
            new("Sent", Number(total.Input), "Input tokens", "↗"),
            new("Received", Number(total.Output), "Output tokens", "↙"),
            new("Thinking tokens", Number(total.Reasoning), Duration(total.Thinking) + " thinking time", "✧")
        ];
    }

    private Stat[] ProjectStats() =>
    [
        new("Lines added", Number(Sum(engineering.Pulls.Select(p => (long?)p.Pull.Additions))), "GitHub PR diffs", "↗", DetailUrl("pull-list")),
        new("Closed pull requests", RepoSynced ? Number(engineering.Pulls.Length) : "—",
            RepoSynced ? engineering.Pulls.Count(p => p.Pull.MergedAt != null) + " merged" : "Repository sync required", "◇", DetailUrl("pull-list")),
        new("Closed issues", RepoSynced ? Number(engineering.Issues.Length) : "—", RepoSynced ? "Synced repositories" : "Repository sync required", "✓", DetailUrl("issue-list")),
        new("Tests created", Number(Sum(engineering.Runs.Select(run => run.Created))),
            Number(Sum(engineering.Runs.Select(run => run.Passed))) + " passed · " + Number(Sum(engineering.Runs.Select(run => run.Failed))) + " failed", "✧", DetailUrl("test-list"))
    ];
}
