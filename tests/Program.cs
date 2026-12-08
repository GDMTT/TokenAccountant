using System.Text;
using System.Text.Json;
using TokenAccountant;

const string start = "2026-12-07T00:00:00Z";
const string end = "2026-12-07T00:01:00Z";
long startMs = DateTimeOffset.Parse(start).ToUnixTimeMilliseconds();
long endMs = DateTimeOffset.Parse(end).ToUnixTimeMilliseconds();
string directory = Directory.CreateTempSubdirectory("token-accountant-").FullName;
int failures = 0;

try
{
    Run("Codex prefers per-call usage and measures turn duration", () =>
    {
        var session = Fixture("codex", "rollout.jsonl", """
            {"timestamp":"2026-12-07T00:00:00Z","type":"event_msg","payload":{"type":"task_started","turn_id":"one"}}
            {"timestamp":"2026-12-07T00:00:00Z","type":"turn_context","payload":{"turn_id":"one","model":"test-model","effort":"high"}}
            {"timestamp":"2026-12-07T00:00:10Z","type":"token_usage_record","payload":{"turn_id":"one","response_id":"response","usage":{"input_tokens":15,"output_tokens":5,"total_tokens":20,"reasoning_output_tokens":2}}}
            {"timestamp":"2026-12-07T00:00:10Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":15,"output_tokens":5,"total_tokens":20}}}}
            {"timestamp":"2026-12-07T00:01:00Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"one"}}
            """);
        Equal(1, session.Calls.Count);
        Equal(2L, session.Calls[0].Reasoning);
        Equal("high", session.Calls[0].Effort);
        Equal(60_000L, Values.Elapsed(session.Turns[0].Start, session.Turns[0].End));
    });

    Run("Claude deduplicates streamed messages and includes cached input", () =>
    {
        var session = Fixture("claude", "claude.jsonl", """
            {"timestamp":"2026-12-07T00:00:00Z","type":"user","uuid":"u1"}
            {"timestamp":"2026-12-07T00:00:05Z","type":"assistant","message":{"id":"m1","model":"test-model","usage":{"input_tokens":10,"cache_creation_input_tokens":2,"cache_read_input_tokens":3,"output_tokens":1}}}
            {"timestamp":"2026-12-07T00:00:10Z","type":"assistant","message":{"id":"m1","model":"test-model","usage":{"input_tokens":10,"cache_creation_input_tokens":2,"cache_read_input_tokens":3,"output_tokens":7}}}
            """);
        Equal(1, session.Calls.Count);
        Equal(new Usage(15, 7, 22), Usage.Sum(session.Calls));
    });

    Run("Copilot counts human turns and deduplicates accounting calls", () =>
    {
        var session = Fixture("copilot", "events.jsonl", """
            {"timestamp":"2026-12-07T00:00:00Z","type":"user.message","data":{"messageId":"u1"}}
            {"timestamp":"2026-12-07T00:00:01Z","type":"assistant.turn_start","data":{"turnId":1}}
            {"timestamp":"2026-12-07T00:00:11Z","type":"session.usage_record","data":{"usage":{"apiCallId":"call","inputTokens":50,"outputTokens":10,"reasoningTokens":4,"duration":4000}}}
            {"timestamp":"2026-12-07T00:00:11Z","type":"session.usage_record","data":{"usage":{"apiCallId":"call","inputTokens":50,"outputTokens":10,"reasoningTokens":4,"duration":4000}}}
            {"timestamp":"2026-12-07T00:00:25Z","type":"assistant.turn_end","data":{"turnId":1}}
            {"timestamp":"2026-12-07T00:00:26Z","type":"assistant.turn_start","data":{"turnId":2}}
            {"timestamp":"2026-12-07T00:00:30Z","type":"model.model_call_success","data":{"callId":"diagnostic","responseUsage":{"prompt_tokens":50,"completion_tokens":10}}}
            """);
        Equal(1, session.Turns.Count(turn => turn.Counted));
        Equal(1, session.Calls.Count);
        Equal("u1", session.Calls[0].Turn);
        Equal(4000L, session.Calls[0].Duration);
        Equal(null, session.Calls[0].Thinking);
    });

    Run("Imports preserve thinking duration and attribute each call to one skill", () =>
    {
        var s = Read("""
            {"version":1,"sessions":[{"id":"s","provider":"codex","start":"2026-12-07T00:00:00Z","end":"2026-12-07T00:01:00Z",
              "turns":[{"id":"t","start":"2026-12-07T00:00:00Z","end":"2026-12-07T00:01:00Z"}],
              "calls":[{"at":"2026-12-07T00:00:20Z","turn":"t","input":21,"output":12,"reasoning":9,"thinking":4000}],
              "activity":[{"at":"2026-12-07T00:00:01Z","turn":"t","kind":"skill","name":"early"},
                          {"at":"2026-12-07T00:00:10Z","turn":"t","kind":"skill","name":"late"}]}]}
            """).Sessions.Single();
        var uses = Reports.Activity(new([s], [], [], [], []), [Reports.Full(s)]);
        Equal(null, uses[0].Usage.Total);
        Equal(33L, uses[1].Usage.Total);
        Equal(4000L, uses[1].Usage.Thinking);
        Equal(true, uses[1].Estimated);
        Equal(0, Reports.Scope([s], new(startMs + 30_000, endMs + 1))[0].Calls.Length);
    });

    Run("Pull reports count linked human turns and issue tests through closure", () =>
    {
        Session parent = new("root", "codex") { Project = "owner/repo", Branch = "feature", Start = startMs, End = endMs };
        parent.AddTurn("one", startMs);
        parent.AddTurn("two", endMs + 1);
        Session child = new("child", "codex") { Parent = parent.Id, Start = startMs, End = endMs };
        Pull pull = new(5, "Work", start, end, null, "feature", false, 15, 2, [new(7, "owner/repo")]);
        Snapshot db = new([parent, child], [new("owner/repo", [pull], [], endMs)],
            [new("early", "owner/repo", startMs, 0, 7, 4, 0, 0, null),
             new("late", "owner/repo", endMs + 1000, 5, 0, 9, 0, 0, null)], [], []);
        var report = Reports.PullTotals(db, "owner/repo", pull);
        Equal(2, report.Links.Length);
        Equal(1, report.Sessions);
        Equal(1, report.Turns);
        Equal(4L, report.TestRuns.Single().Passed);
    });

    Run("ChatGPT reads just the active conversation branch", () =>
    {
        var session = Read("""
            [{"id":"chat","create_time":1796601600,"current_node":"active","mapping":{
              "user":{"message":{"id":"prompt","author":{"role":"user"},"create_time":1796601600}},
              "active":{"parent":"user","message":{"author":{"role":"assistant"},"create_time":1796601601,"metadata":{"model_slug":"test-model"}}},
              "other":{"parent":"user","message":{"author":{"role":"assistant"},"create_time":1796601602,"metadata":{"model_slug":"unused"}}}}}]
            """).Sessions.Single();
        Equal(1, session.Turns.Count);
        Equal("test-model", session.Calls.Single().Model);
        Equal(null, session.Calls.Single().Total);
    });

    Run("OpenTelemetry keeps model latency distinct from reasoning time", () =>
    {
        var session = Read("""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"copilot-chat"}}]},"scopeSpans":[{"spans":[
              {"spanId":"root","traceId":"trace","name":"invoke_agent","startTimeUnixNano":"1796601600000000000","endTimeUnixNano":"1796601605000000000",
               "attributes":[{"key":"gen_ai.conversation.id","value":{"stringValue":"session"}},{"key":"gen_ai.usage.input_tokens","value":{"intValue":"200"}}]},
              {"spanId":"call","traceId":"trace","parentSpanId":"root","name":"chat","startTimeUnixNano":"1796601600000000000","endTimeUnixNano":"1796601605000000000",
               "attributes":[{"key":"gen_ai.usage.input_tokens","value":{"intValue":"200"}},{"key":"gen_ai.usage.output_tokens","value":{"intValue":"60"}},
                {"key":"gen_ai.usage.reasoning.output_tokens","value":{"intValue":"20"}}]}]}]}]}
            """).Sessions.Single();
        Equal(1, session.Turns.Count);
        Equal(260L, session.Calls.Single().Total);
        Equal(5000L, session.Calls.Single().Duration);
        Equal(null, session.Calls.Single().Thinking);
        Equal(20L, session.Calls.Single().Reasoning);
    });

    Run("JUnit counts case outcomes and rejects external document types", () =>
    {
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes("<testsuite><testcase name='pass'/><testcase name='fail'><error/></testcase><testcase name='skip'><skipped/></testcase></testsuite>"));
        var result = Imports.Junit(xml, "junit.xml", startMs, "owner/repo", 5, 7, 3, start).GetAwaiter().GetResult();
        Equal(1L, result.Passed);
        Equal(1L, result.Failed);
        Equal(1L, result.Skipped);
        Equal(3L, result.Created);
        Equal(startMs, result.At);
        using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE testsuite SYSTEM 'file:///unread.xml'><testsuite/>"));
        try
        {
            Imports.Junit(invalid, "junit.xml", startMs, "owner/repo", null, null, null, null).GetAwaiter().GetResult();
            throw new InvalidOperationException("The JUnit import accepted a document type.");
        }
        catch (System.Xml.XmlException) { }
    });

    Run("SQLite can reopen normalized history and retain Unicode", () =>
    {
        var file = Path.Combine(directory, "store.sqlite");
        using (var db = new Sqlite(file))
        {
            db.Execute("CREATE TABLE imports (id TEXT PRIMARY KEY, data TEXT)");
            db.Execute("INSERT INTO imports VALUES (?, ?)", "session", "thinking · 日本語");
        }
        using var other = new Sqlite(file, readOnly: true);
        Equal("thinking · 日本語", other.Query("SELECT data FROM imports WHERE id = ?", row => row.Text(0), "session").Single());
    });
}
finally { Directory.Delete(directory, recursive: true); }

Console.WriteLine(failures == 0 ? "All C# tests passed." : $"{failures} C# tests failed.");
return failures == 0 ? 0 : 1;

Session Fixture(string provider, string filename, string json)
{
    var path = Path.Combine(directory, filename);
    File.WriteAllText(path, json);
    return Providers.Read(provider, path);
}

static ImportData Read(string json)
{
    using var document = JsonDocument.Parse(json);
    return Imports.Read(document.RootElement);
}

void Run(string name, Action run)
{
    try
    {
        run();
        Console.WriteLine("PASS " + name);
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine("FAIL " + name + ": " + exception.Message);
    }
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}
