using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal sealed record ImportData(Session[] Sessions, TestRun[] Runs);

internal static class Imports
{
    private static string Required(string? value, string field) =>
        !string.IsNullOrWhiteSpace(value) ? value.Trim()[..Math.Min(value.Trim().Length, 400)] : throw new InvalidDataException(field + " is required.");
    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, 400)];

    internal static ImportData Read(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Array)
        {
            var sessions = input.List().ToArray();
            if (sessions.Length == 0 || sessions.Any(item => item.Get("mapping").ValueKind != JsonValueKind.Object))
                throw new InvalidDataException("Select a ChatGPT conversations export or a Token Accountant JSON file.");
            return new(sessions.Select(ChatGpt).ToArray(), []);
        }
        if (input.Get("resourceSpans").ValueKind == JsonValueKind.Array)
        {
            var sessions = Traces(input);
            if (sessions.Length == 0) throw new InvalidDataException("No supported AI provider spans were found in this OTLP JSON export.");
            return new(sessions, []);
        }
        if (input.Number("version") != 1 || !(input.Get("sessions").ValueKind == JsonValueKind.Array || input.Get("testRuns").ValueKind == JsonValueKind.Array))
            throw new InvalidDataException("Expected version 1 telemetry JSON with sessions or testRuns.");
        return new(input.List("sessions").Select(Telemetry).ToArray(), input.List("testRuns").Select(Tests).ToArray());
    }

    private static Session Telemetry(JsonElement raw)
    {
        var provider = Required(raw.Text("provider"), "Session provider");
        if (!Reports.Names.ContainsKey(provider)) throw new InvalidDataException("Unknown session provider: " + provider);
        var s = new Session(Required(raw.Text("id"), "Session ID"), provider, "Telemetry import")
        {
            Project = First(Repository(raw.Text("project")), Trim(raw.Text("project"))) ?? "",
            Branch = Trim(raw.Text("branch")) ?? "",
            Parent = Trim(raw.Text("parent"))
        };
        s.Touch(raw.Time("start"));
        s.Touch(raw.Time("end"));
        foreach (var t in raw.List("turns"))
        {
            var entry = s.AddTurn(Trim(t.Text("id")) ?? (s.Turns.Count + 1).ToString(), t.Time("start"), t.Get("counted").ValueKind != JsonValueKind.False);
            entry.End = t.Time("end");
            s.Touch(entry.End);
        }
        foreach (var c in raw.List("calls"))
        {
            var at = c.Time("at") ?? s.End;
            s.Calls.Add(ModelCall.Create(at, Trim(c.Text("turn")), Usage.Create(c.Number("input"), c.Number("output"), c.Number("total"),
                c.Number("reasoning"), c.Number("thinking")), Trim(c.Text("model")), Trim(c.Text("effort")), c.Number("duration")));
            s.Touch(at);
        }
        foreach (var a in raw.List("activity"))
        {
            var kind = Trim(a.Text("kind"));
            if (kind is not ("skill" or "tool" or "agent")) throw new InvalidDataException("Unknown activity kind: " + kind);
            var at = a.Time("at");
            var u = Usage.Create(a.Number("input"), a.Number("output"), a.Number("total"));
            s.Activity.Add(new(kind, Required(a.Text("name"), "Activity name"), Trim(a.Text("turn")), at, a.Number("duration"),
                Trim(a.Text("status")), Trim(a.Text("model")), Trim(a.Text("child")), u.Input, u.Output, u.Total));
            s.Touch(at);
        }
        if (!s.Start.HasValue) throw new InvalidDataException("Session " + s.Id + " needs a timestamp.");
        return s;
    }

    private static Session ChatGpt(JsonElement raw)
    {
        var s = new Session(Required(raw.Text("conversation_id") ?? raw.Text("id"), "Conversation ID"), "chatgpt", "ChatGPT data export");
        s.Touch(raw.Time("create_time"));
        s.Touch(raw.Time("update_time"));
        var mapping = raw.Get("mapping");
        var currentId = raw.Text("current_node");
        if (currentId == null || !mapping.Get(currentId).Exists())
            currentId = mapping.EnumerateObject().Where(item => !item.Value.List("children").Any())
                .OrderByDescending(item => item.Value.Get("message").Time("create_time")).Select(item => item.Name).FirstOrDefault();
        HashSet<string> visited = [];
        List<JsonElement> messages = [];
        while (currentId != null && visited.Add(currentId) && mapping.Get(currentId) is var node && node.Exists())
        {
            if (node.Get("message") is var message && message.Exists()) messages.Add(message);
            currentId = node.Text("parent");
        }
        Turn? turn = null;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            var metadata = message.Get("metadata");
            if (metadata.True("is_visually_hidden_from_conversation")) continue;
            var at = message.Time("create_time");
            s.Touch(at);
            var author = message.Get("author");
            if (author.Text("role") == "user") turn = s.AddTurn(message.Text("id") ?? s.Turns.Count.ToString(), at);
            if (author.Text("role") == "assistant")
            {
                if (turn != null && at.HasValue) turn.End = at;
                var u = metadata.Get("usage");
                var usage = Usage.Create(u.Number("input_tokens") ?? u.Number("prompt_tokens"), u.Number("output_tokens") ?? u.Number("completion_tokens"),
                    u.Number("total_tokens"), u.Get("output_tokens_details").Number("reasoning_tokens") ?? u.Get("completion_tokens_details").Number("reasoning_tokens"),
                    u.Number("thinking_duration_ms"));
                var model = Trim(metadata.Text("model_slug"));
                if (usage.Total.HasValue || model != null) s.Calls.Add(ModelCall.Create(at, turn?.Id, usage, model, Trim(metadata.Text("reasoning_effort"))));
            }
            if (author.Text("role") == "tool" && Trim(author.Text("name")) is { } name) s.Activity.Add(new("tool", name, turn?.Id, at));
        }
        return s;
    }

    private static TestRun Tests(JsonElement raw)
    {
        var project = Required(First(Repository(raw.Text("project")), raw.Text("project")), "Project");
        var at = raw.Time("at") ?? throw new InvalidDataException("A test run needs its execution date.");
        return new(Required(raw.Text("id"), "Test run ID"), project, at, (int)Math.Min(int.MaxValue, raw.Number("pr") ?? 0),
            (int)Math.Min(int.MaxValue, raw.Number("issue") ?? 0), raw.Number("passed"), raw.Number("failed"), raw.Number("skipped"), raw.Number("created"));
    }

    internal static async Task<TestRun> Junit(Stream stream, string filename, long fallback, string project, int? pr, int? issue, long? created, string? enteredTime)
    {
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);
        buffer.Position = 0;
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(reader).Root;
        if (root?.Name.LocalName is not ("testsuite" or "testsuites")) throw new InvalidDataException("Choose a valid JUnit XML report.");
        var cases = root.Descendants().Where(node => node.Name.LocalName == "testcase").ToArray();
        long passed = 0, failed = 0, skipped = 0;
        var suites = root.DescendantsAndSelf().Where(node => node.Name.LocalName == "testsuite").ToArray();
        if (cases.Length > 0)
        {
            foreach (var entry in cases)
            {
                if (entry.Elements().Any(child => child.Name.LocalName is "failure" or "error")) failed++;
                else if (entry.Elements().Any(child => child.Name.LocalName == "skipped")) skipped++;
                else passed++;
            }
        }
        else
        {
            var counts = suites.Where(suite => !suite.Elements().Any(child => child.Name.LocalName == "testsuite") && suite.Attribute("tests") != null).ToArray();
            if (counts.Length == 0) throw new InvalidDataException("No test results were found in this JUnit report.");
            static long Count(XElement element, string name) => long.TryParse((string?)element.Attribute(name), out var value) ? Math.Max(value, 0) : 0;
            foreach (var suite in counts)
            {
                var errors = Count(suite, "failures") + Count(suite, "errors");
                var omitted = Count(suite, suite.Attribute("skipped") != null ? "skipped" : "disabled");
                failed += errors;
                skipped += omitted;
                passed += Math.Max(0, Count(suite, "tests") - errors - omitted);
            }
        }
        var at = Time(enteredTime) ?? Time((string?)root.Attribute("timestamp")) ?? Time((string?)suites.FirstOrDefault()?.Attribute("timestamp")) ?? fallback;
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))))[..20];
        return new(filename + " · " + fingerprint, Required(Repository(project), "GitHub repository"), at, pr ?? 0, issue ?? 0, passed, failed, skipped, created);
    }

    private sealed record Span(JsonElement Row, string Provider, Dictionary<string, JsonElement> Attributes)
    {
        public string? Id => Row.Text("spanId");
        public string? Operation => Attributes.GetValueOrDefault("gen_ai.operation.name").Text() ?? Row.Text("name")?.Split(' ')[0];
    }

    private static Dictionary<string, JsonElement> Attributes(JsonElement element) =>
        element.List("attributes").Where(item => item.Text("key") != null).GroupBy(item => item.Text("key")!).ToDictionary(
            group => group.Key, group => group.Last().Get("value") is var val
                ? new[] { "stringValue", "intValue", "doubleValue", "boolValue" }.Select(key => val.Get(key)).FirstOrDefault(item => item.Exists()) : default);

    private static Session[] Traces(JsonElement raw)
    {
        Dictionary<string, Span> spans = [];
        Dictionary<string, Session> sessions = [];
        foreach (var data in raw.List("resourceSpans"))
        {
            var service = Attributes(data.Get("resource")).GetValueOrDefault("service.name").Text() ?? "";
            var provider = new[] { "codex", "copilot", "claude", "antigravity" }.FirstOrDefault(name => service.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (provider == null) continue;
            foreach (var scope in data.List("scopeSpans"))
                foreach (var span in scope.List("spans"))
                    if (span.Text("spanId") is { } id) spans[id] = new(span, provider, Attributes(span));
        }
        foreach (var span in spans.Values)
        {
            List<Span> parents = [];
            var parentId = span.Row.Text("parentSpanId");
            while (parentId != null && parents.Count < 100 && spans.TryGetValue(parentId, out var parent))
            {
                parents.Add(parent);
                parentId = parent.Row.Text("parentSpanId");
            }
            string? Own(string key) => span.Attributes.GetValueOrDefault(key).Text();
            string? Attribute(string key) => Own(key) ?? parents.Select(entry => entry.Attributes.GetValueOrDefault(key).Text()).FirstOrDefault(value => value != null);
            long? Number(string key) => long.TryParse(Own(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;
            long? Stamp(string key) => ulong.TryParse(span.Row.Text(key), out var ns) && ns > 0 ? (long)(ns / 1_000_000) : null;
            var id = First(Attribute("gen_ai.conversation.id"), Attribute("session.id"), span.Row.Text("traceId"));
            if (id == null || Stamp("startTimeUnixNano") is not { } start) continue;
            var end = Math.Max(start, Stamp("endTimeUnixNano") ?? start);
            var key = span.Provider + ":" + id;
            if (!sessions.TryGetValue(key, out var s)) sessions[key] = s = new(id, span.Provider, "OpenTelemetry trace import");
            s.Touch(start);
            s.Touch(end);
            if (s.Project.Length == 0) s.Project = Repository(Attribute("github.copilot.git.repository") ?? Attribute("copilot_chat.repo.remote_url"));
            if (s.Branch.Length == 0) s.Branch = Attribute("github.copilot.git.branch") ?? Attribute("copilot_chat.repo.head_branch_name") ?? "";
            var root = parents.FindLast(item => item.Operation == "invoke_agent");
            if (span.Operation == "invoke_agent" && root == null) s.AddTurn(span.Id!, start).End = end;
            if (span.Operation is "chat" or "text_completion" or "generate_content" or "embeddings")
                s.Calls.Add(ModelCall.Create(end, root?.Id, Usage.Create(Number("gen_ai.usage.input_tokens"), Number("gen_ai.usage.output_tokens"),
                    Number("gen_ai.usage.total_tokens"), Number("gen_ai.usage.reasoning.output_tokens") ?? Number("gen_ai.usage.reasoning_tokens"),
                    Number("gen_ai.usage.thinking_time_ms") ?? Number("gen_ai.response.thinking_duration_ms")),
                    Own("gen_ai.response.model") ?? Own("gen_ai.request.model"), Own("gen_ai.request.reasoning_effort") ?? Own("github.copilot.reasoning_effort"), end - start));
            if (span.Operation is "execute_tool" or "execute_skill" || span.Operation == "invoke_agent" && root != null)
            {
                var skill = Own("gen_ai.skill.name") ?? Own("github.copilot.skill.name");
                var kind = skill != null || span.Operation == "execute_skill" ? "skill" : span.Operation == "invoke_agent" ? "agent" : "tool";
                var name = First(skill, Own("gen_ai.tool.name"), Own("gen_ai.agent.name"), span.Operation)!;
                s.Activity.Add(new(kind, name, root?.Id, start, end - start, span.Row.Get("status").Number("code") == 2 || Own("error.type") != null ? "Failed" : "Completed"));
            }
        }
        return sessions.Values.ToArray();
    }
}
