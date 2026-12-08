using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TokenAccountant;

public sealed record Session(string Id, string Provider, string Source = "Local history")
{
    public string Id { get; set; } = Id;
    public string Source { get; set; } = Source;
    public string Project { get; set; } = "";
    public string Branch { get; set; } = "";
    public string? Parent { get; set; }
    public long? Start { get; set; }
    public long? End { get; set; }
    public List<Turn> Turns { get; set; } = [];
    public List<ModelCall> Calls { get; set; } = [];
    public List<Activity> Activity { get; set; } = [];
    public string Key => Provider + ":" + Id;
    public bool HasData => Start.HasValue && (Turns.Count + Calls.Count + Activity.Count > 0);
    public void Touch(long? timestamp)
    {
        if (timestamp is not { } at) return;
        Start = Math.Min(Start ?? at, at);
        End = Math.Max(End ?? at, at);
    }
    public Turn AddTurn(string id, long? start, bool counted = true)
    {
        Turn entry = new(id, start, null, counted);
        Turns.Add(entry);
        Touch(start);
        return entry;
    }
}

public sealed record Turn(string Id, long? Start, long? End, bool Counted = true)
{
    public long? End { get; set; } = End;
}

public sealed record Usage(long? Input = null, long? Output = null, long? Total = null, long? Reasoning = null, long? Thinking = null)
{
    public static Usage Create(long? input, long? output, long? total = null, long? reasoning = null, long? thinking = null) =>
        new(input, output, total ?? (input.HasValue || output.HasValue ? input.GetValueOrDefault() + output.GetValueOrDefault() : null), reasoning, thinking);

    public static Usage Sum(IEnumerable<ModelCall> calls)
    {
        var entries = calls as IReadOnlyCollection<ModelCall> ?? calls.ToArray();
        return new(Values.Sum(entries.Select(c => c.Input)), Values.Sum(entries.Select(c => c.Output)), Values.Sum(entries.Select(c => c.Total)),
            Values.Sum(entries.Select(c => c.Reasoning)), Values.Sum(entries.Select(c => c.Thinking)));
    }
}

public sealed record ModelCall(long? At, string? Turn, string Model = "Unreported", string Effort = "Unreported",
    long? Input = null, long? Output = null, long? Total = null, long? Reasoning = null, long? Thinking = null, long? Duration = null)
{
    public static ModelCall Create(long? at, string? turn, Usage usage, string? model, string? effort = null, long? duration = null) =>
        new(at, turn, string.IsNullOrWhiteSpace(model) ? "Unreported" : model, string.IsNullOrWhiteSpace(effort) ? "Unreported" : effort,
            usage.Input, usage.Output, usage.Total, usage.Reasoning, usage.Thinking, duration);
}

public sealed record Activity(string Kind, string Name, string? Turn, long? At, long? Duration = null, string? Status = null,
    string? Model = null, string? Child = null, long? Input = null, long? Output = null, long? Total = null)
{
    public long? Duration { get; set; } = Duration;
    public string? Status { get; set; } = Status;
    public string? Child { get; set; } = Child;
    public long? Total { get; set; } = Total;
}

public sealed record IssueRef(int Number, string Project);
public sealed record Pull(int Number, string Title, string CreatedAt, string ClosedAt, string? MergedAt, string HeadRefName,
    bool IsCrossRepository, long Additions, long Deletions, IssueRef[] Issues);
public sealed record Issue(int Number, string Title, string ClosedAt);
public sealed record Project([property: JsonPropertyName("project")] string ProjectName, Pull[] Pulls, Issue[] Issues, long Synced);
public sealed record TestRun(string Id, string Project, long At, int Pr, int Issue, long? Passed, long? Failed, long? Skipped, long? Created);
public sealed record Link(string Session, string Project, int Pr);
public sealed record Alias(string Path, string Project);
public sealed record Snapshot(Session[] Sessions, Project[] Projects, TestRun[] TestRuns, Link[] Links, Alias[] Aliases);
public readonly record struct Period(long Start, long End)
{
    public bool Includes(long? at) => at >= Start && at < End;
}

internal static partial class Values
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new WholeNumberConverter() } };
    internal static string? Text(this JsonElement element, string key) => element.Get(key).Text();
    internal static string? Text(this JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        _ => null
    };
    internal static JsonElement Get(this JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    internal static bool Exists(this JsonElement element) => element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    internal static bool True(this JsonElement element, string key) => element.Get(key).ValueKind == JsonValueKind.True;
    internal static IEnumerable<JsonElement> List(this JsonElement element, string key) => element.Get(key).List();
    internal static IEnumerable<JsonElement> List(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
    internal static long? Number(this JsonElement element, string key) =>
        double.TryParse(element.Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.IsFinite(n) && n >= 0 && n < long.MaxValue ? (long)Math.Round(n) : null;
    internal static long? Time(this JsonElement element, string key)
    {
        var value = element.Get(key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var numeric) && numeric > 0 && numeric < 253402300799999)
            return (long)Math.Round(numeric < 100_000_000_000 ? numeric * 1000 : numeric);
        return Time(value.Text());
    }
    internal static long? Time(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeMilliseconds() : null;
    internal static long? Elapsed(long? start, long? end) => start.HasValue && end.HasValue ? Math.Max(0, end.Value - start.Value) : null;
    internal static long? Sum(IEnumerable<long?> values)
    {
        long? total = null;
        foreach (var value in values)
            if (value.HasValue) total = (total ?? 0) + value.Value;
        return total;
    }
    internal static string Repository(string? value)
    {
        var match = RepositoryPattern().Match(value?.Trim() ?? "");
        return match.Success && !match.Groups[1].Value.Split('/').Any(part => part is "." or "..") ? match.Groups[1].Value.ToLowerInvariant() : "";
    }
    internal static string? Skill(string? path)
    {
        var match = SkillPattern().Match(path?.Replace("\\\\", "\\") ?? "");
        return match.Success ? match.Groups[1].Value : null;
    }
    internal static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    [GeneratedRegex(@"^(?:(?:https?://|ssh://git@|git@)github\.com[:/])?([\w.-]+/[\w.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RepositoryPattern();
    [GeneratedRegex("""(?:^|[\\/])([^\\/\s"'<>|]+)[\\/]SKILL\.md\b""", RegexOptions.IgnoreCase)]
    private static partial Regex SkillPattern();

    // Existing history can contain fractional millisecond values from the original application.
    private sealed class WholeNumberConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt64(out var value)) return value;
                if (reader.TryGetDouble(out var fractional) && double.IsFinite(fractional) && fractional >= long.MinValue && fractional < long.MaxValue)
                    return (long)Math.Round(fractional);
            }
            if (reader.TokenType == JsonTokenType.String && long.TryParse(reader.GetString(), CultureInfo.InvariantCulture, out var text)) return text;
            throw new JsonException("Expected a numeric telemetry value.");
        }
        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
}
