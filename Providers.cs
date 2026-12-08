using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal static partial class Providers
{
    internal static Session Read(string provider, string path, CancellationToken stop = default) => provider switch
    {
        "codex" => Codex(path, stop),
        "copilot" => Copilot(path, stop),
        "claude" => Claude(path, stop),
        "antigravity" => Antigravity.Read(path),
        _ => throw new ArgumentException("Unknown provider.")
    };

    private static IEnumerable<JsonElement> Rows(string path, CancellationToken stop)
    {
        if (!path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            foreach (var row in Lines(reader, stop)) yield return row;
            yield break;
        }
        using var process = Processes.Start("zstd", ["-dc", "--", path]);
        using var cancel = stop.Register(() => Processes.Kill(process));
        var errors = process.StandardError.ReadToEndAsync(stop);
        foreach (var row in Lines(process.StandardOutput, stop)) yield return row;
        process.WaitForExit();
        errors.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new IOException("Could not read the compressed Codex archive.");
    }

    private static IEnumerable<JsonElement> Lines(TextReader reader, CancellationToken stop)
    {
        while (reader.ReadLine() is { } line)
        {
            stop.ThrowIfCancellationRequested();
            JsonDocument? document;
            try { document = JsonDocument.Parse(line); }
            catch (JsonException) { continue; } // A writer can leave an incomplete final line.
            using (document) yield return document.RootElement;
        }
    }

    private static Activity? Add(Session s, string kind, string? name, Turn? turn, long? at, string? model = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var item = new Activity(kind, name, turn?.Id, at, Model: model);
        s.Activity.Add(item);
        return item;
    }

    private static Usage CodexUsage(JsonElement raw)
    {
        var input = raw.Number("input_tokens");
        var output = raw.Number("output_tokens");
        var total = raw.Number("total_tokens");
        if (total > 0 && input.GetValueOrDefault() == 0 && output.GetValueOrDefault() == 0) input = output = null;
        return Usage.Create(input, output, total, raw.Number("reasoning_output_tokens"));
    }

    private static Session Codex(string path, CancellationToken stop)
    {
        var s = new Session(Path.GetFileName(path).Replace(".jsonl.zst", "").Replace(".jsonl", ""), "codex");
        Dictionary<string, Turn> turns = [];
        Dictionary<string, Activity> tools = [];
        HashSet<string> responses = [];
        List<ModelCall> fallback = [];
        Turn? current = null;
        string? model = null, effort = null;
        Usage? previous = null;
        Turn? Find(string? id, long? at)
        {
            if (id is null) return current;
            if (!turns.TryGetValue(id, out var turn)) turns[id] = turn = s.AddTurn(id, at);
            return turn;
        }
        foreach (var r in Rows(path, stop))
        {
            var p = r.Get("payload");
            var at = r.Time("timestamp") ?? p.Time("timestamp");
            s.Touch(at);
            switch (r.Text("type"))
            {
                case "session_meta":
                    s.Id = First(p.Text("id"), p.Text("session_id"), s.Id)!;
                    var git = p.Get("git");
                    s.Project = First(Repository(git.Text("repository_url")), p.Text("cwd")) ?? "";
                    s.Branch = git.Text("branch") ?? "";
                    s.Parent = p.Get("source").Get("subagent").Get("thread_spawn").Text("parent_thread_id");
                    break;
                case "turn_context":
                    current = Find(p.Text("turn_id"), at);
                    model = p.Text("model");
                    effort = p.Text("effort");
                    if (s.Project.Length == 0) s.Project = p.Text("cwd") ?? "";
                    break;
                case "token_usage_record":
                    var response = p.Text("response_id") ?? r.Text("id");
                    if (response is null || responses.Add(response))
                    {
                        var usage = CodexUsage(p.Get("usage"));
                        if (usage.Total.HasValue) s.Calls.Add(ModelCall.Create(at, Find(p.Text("turn_id"), at)?.Id, usage, model, effort));
                    }
                    break;
                case "event_msg":
                    switch (p.Text("type"))
                    {
                        case "task_started":
                            current = Find(p.Text("turn_id") ?? "turn-" + s.Turns.Count, p.Time("started_at") ?? at);
                            break;
                        case "task_complete":
                        case "turn_aborted":
                            if (Find(p.Text("turn_id"), p.Time("started_at") ?? at) is { } turn) turn.End = p.Time("completed_at") ?? at;
                            break;
                        case "token_count":
                            var info = p.Get("info");
                            var total = CodexUsage(info.Get("total_token_usage"));
                            var delta = CodexUsage(info.Get("last_token_usage"));
                            if (total.Total.HasValue)
                            {
                                if (previous != null && total.Total >= previous.Total)
                                {
                                    static long? Diff(long? a, long? b) => a >= b ? a - b : null;
                                    delta = Usage.Create(Diff(total.Input, previous.Input), Diff(total.Output, previous.Output),
                                        Diff(total.Total, previous.Total), Diff(total.Reasoning, previous.Reasoning));
                                }
                                else if (!delta.Total.HasValue) delta = total;
                                previous = total;
                            }
                            if (delta.Total > 0) fallback.Add(ModelCall.Create(at, current?.Id, delta, model, effort));
                            break;
                    }
                    break;
                case "response_item":
                    var id = p.Text("call_id");
                    switch (p.Text("type"))
                    {
                        case "message" when p.Text("role") == "user":
                            foreach (var item in p.List("content"))
                                foreach (Match skill in SkillTag().Matches(item.Text("text") ?? "")) Add(s, "skill", skill.Groups[1].Value, current, at);
                            break;
                        case "function_call":
                        case "custom_tool_call":
                        case "web_search_call":
                            var name = p.Text("name") ?? (p.Text("type") == "web_search_call" ? "web_search" : null);
                            var skillName = Skill(p.Text("arguments"));
                            var kind = skillName != null ? "skill" : name is "spawn_agent" or "spawn_agents" or "delegate" ? "agent" : "tool";
                            string? qualified = p.Text("namespace") is { } prefix && name != null ? prefix + "." + name : name;
                            if (Add(s, kind, skillName ?? qualified, current, at) is { } tool && id != null) tools[id] = tool;
                            break;
                        case "function_call_output":
                        case "custom_tool_call_output":
                            if (id != null && tools.TryGetValue(id, out var finished))
                            {
                                if (finished.Kind != "skill") finished.Duration = Elapsed(finished.At, at);
                                if (finished.Kind == "agent" && p.Text("output") is { } output)
                                {
                                    try
                                    {
                                        using var parsed = JsonDocument.Parse(output);
                                        finished.Child = parsed.RootElement.Text("agent_id");
                                    }
                                    catch (JsonException) { }
                                }
                            }
                            break;
                    }
                    break;
            }
        }
        var recorded = s.Calls.Select(call => call.Turn).ToHashSet();
        s.Calls.AddRange(fallback.Where(call => !recorded.Contains(call.Turn)));
        return s;
    }

    private static Session Claude(string path, CancellationToken stop)
    {
        var s = new Session(Path.GetFileNameWithoutExtension(path), "claude");
        var parent = Directory.GetParent(path);
        var isAgent = parent?.Name == "subagents";
        if (isAgent) s.Parent = parent?.Parent?.Name;
        Dictionary<string, ModelCall> messages = [];
        Dictionary<string, Activity> tools = [];
        Turn? current = null;
        string? effort = null;
        foreach (var r in Rows(path, stop))
        {
            var at = r.Time("timestamp");
            var type = r.Text("type");
            if (!isAgent && r.Text("sessionId") is { } id) s.Id = id;
            if (s.Project.Length == 0) s.Project = r.Text("cwd") ?? "";
            if (s.Branch.Length == 0) s.Branch = r.Text("gitBranch") ?? "";
            var message = r.Get("message");
            var content = message.List("content").ToArray();
            if (type == "user" && !r.True("isMeta") && !r.True("isSidechain") && !content.Any(item => item.Text("type") == "tool_result"))
                current = s.AddTurn(r.Text("uuid") ?? s.Turns.Count.ToString(), at, !isAgent);
            if (type is "user" or "assistant") s.Touch(at);
            if (type == "assistant" && message.Text("model") != "<synthetic>")
            {
                current ??= s.AddTurn("background", at, false);
                current.End = at ?? current.End;
                effort = message.Text("effort") ?? r.Text("effort") ?? effort;
                var u = message.Get("usage");
                if (u.Exists())
                {
                    long? sent = u.Number("input_tokens") is { } input
                        ? input + u.Number("cache_creation_input_tokens").GetValueOrDefault() + u.Number("cache_read_input_tokens").GetValueOrDefault() : null;
                    var usage = Usage.Create(sent, u.Number("output_tokens"), reasoning: u.Number("reasoning_tokens") ??
                        u.Get("output_tokens_details").Number("reasoning_tokens"), thinking: u.Number("thinking_duration_ms"));
                    var key = message.Text("id") ?? r.Text("uuid") ?? messages.Count.ToString();
                    if (!messages.TryGetValue(key, out var saved) || usage.Total >= saved.Total)
                        messages[key] = ModelCall.Create(at, current.Id, usage, message.Text("model"), effort);
                }
                foreach (var block in content.Where(item => item.Text("type") == "tool_use"))
                {
                    var key = block.Text("id");
                    if (key != null && tools.ContainsKey(key)) continue;
                    var name = block.Text("name");
                    var args = block.Get("input");
                    var skill = name == "Skill" ? args.Text("skill") : Skill(args.Text("file_path"));
                    var agent = name is "Agent" or "Task";
                    if (Add(s, skill != null ? "skill" : agent ? "agent" : "tool", skill ?? (agent ? args.Text("subagent_type") : null) ?? name, current, at) is { } item && key != null)
                        tools[key] = item;
                }
            }
            foreach (var result in content.Where(item => item.Text("type") == "tool_result"))
            {
                if (result.Text("tool_use_id") is not { } key || !tools.TryGetValue(key, out var item)) continue;
                item.Status = result.True("is_error") ? "Failed" : "Completed";
                if (item.Kind != "skill") item.Duration = Elapsed(item.At, at);
                if (item.Kind == "agent" && r.Get("toolUseResult").Text("agentId") is { } agentId) item.Child = "agent-" + agentId;
            }
            if (type == "system" && r.Text("subtype") == "turn_duration" && current != null && at.HasValue) current.End = at;
        }
        s.Calls.AddRange(messages.Values);
        return s;
    }

    private static Session Copilot(string path, CancellationToken stop)
    {
        var s = new Session(Directory.GetParent(path)?.Name ?? path, "copilot");
        Dictionary<string, Turn> turns = [];
        Dictionary<string, Activity> tools = [], agents = [];
        HashSet<string> seen = [], skills = [], calls = [], records = [];
        List<ModelCall> accounting = [];
        Turn? current = null;
        string? model = null, effort = null;
        bool hasUser = false;
        Turn? Find(string? id) => id != null && turns.TryGetValue(id, out var turn) ? turn : current;
        foreach (var r in Rows(path, stop))
        {
            var d = r.Get("data");
            var at = r.Time("timestamp") ?? d.Time("timestampMs");
            var type = r.Text("type") ?? "";
            if (r.Text("id") is { } eventId && !seen.Add(eventId)) continue;
            var nested = r.Get("agentId").Exists();
            if (type is "session.start" or "session.resume" or "user.message" or "session.usage_record" || type.StartsWith("assistant.") ||
                type.StartsWith("tool.execution") || type.StartsWith("subagent.") || type.StartsWith("skill.") || type == "model.model_call_success") s.Touch(at);
            var turnId = d.Text("turnId");
            var callId = d.Text("toolCallId");
            switch (type)
            {
                case "session.start":
                case "session.resume":
                    s.Id = d.Text("sessionId") ?? s.Id;
                    var context = d.Get("context");
                    if (s.Project.Length == 0) s.Project = First(Repository(context.Text("repository")), context.Text("gitRoot"), context.Text("cwd")) ?? "";
                    if (s.Branch.Length == 0) s.Branch = context.Text("branch") ?? "";
                    model = d.Text("selectedModel") ?? model;
                    break;
                case "session.model_change":
                    model = d.Text("newModel") ?? model;
                    effort = d.Text("reasoningEffort") ?? effort;
                    break;
                case "user.message" when !nested:
                    hasUser = true;
                    current = s.AddTurn(d.Text("messageId") ?? r.Text("id") ?? "user-" + s.Turns.Count, at);
                    if (turnId != null) turns[turnId] = current;
                    break;
                case "assistant.turn_start" when !nested:
                    turnId ??= s.Turns.Count.ToString();
                    if (!hasUser)
                        current = turns.GetValueOrDefault(turnId) ?? s.AddTurn("assistant-" + turnId, at, false);
                    if (current != null) turns[turnId] = current;
                    break;
                case "assistant.turn_end" when !nested:
                    if (Find(turnId) is { } turn && at.HasValue) turn.End = Math.Max(turn.End ?? at.Value, at.Value);
                    break;
                case "model.model_call_success":
                    var data = d.Get("responseUsage");
                    var generation = d.Text("serviceRequestId") ?? d.Text("callId") ?? r.Text("id");
                    if (data.Exists() && (generation == null || calls.Add(generation)))
                    {
                        var usage = Usage.Create(data.Number("prompt_tokens") ?? data.Number("input_tokens"), data.Number("completion_tokens") ?? data.Number("output_tokens"),
                            data.Number("total_tokens"), data.Get("completion_tokens_details").Number("reasoning_tokens") ?? data.Get("output_tokens_details").Number("reasoning_tokens"),
                            data.Number("thinking_duration_ms") ?? d.Number("thinkingDurationMs"));
                        s.Calls.Add(ModelCall.Create(at, Find(d.Text("turn"))?.Id, usage, d.Text("modelDisplayName") ?? d.Get("modelCall").Text("model") ?? model,
                            d.Text("reasoningEffort") ?? effort, d.Number("modelCallDurationMs")));
                    }
                    break;
                case "session.usage_record":
                    var u = d.Get("usage");
                    var key = First(u.Text("serviceRequestId"), u.Text("providerCallId"), u.Text("apiCallId"));
                    var counted = Usage.Create(u.Number("inputTokens"), u.Number("outputTokens"), reasoning: u.Number("reasoningTokens"), thinking: u.Number("thinkingDurationMs"));
                    if (counted.Total.HasValue && (key == null || records.Add(key)))
                        accounting.Add(ModelCall.Create(at, current?.Id, counted, u.Text("modelDisplayName") ?? u.Text("model"), u.Text("reasoningEffort"), u.Number("duration")));
                    break;
                case "skill.invoked":
                case "skill.invoked_ref":
                    var invocation = d.Text("invokedAtTurn");
                    var name = d.Text("name") ?? Skill(d.Text("path"));
                    if (skills.Add(d.Text("contentId") ?? name + ":" + (invocation ?? current?.Id))) Add(s, "skill", name, Find(invocation), at);
                    break;
                case "tool.execution_start":
                    var toolName = d.Text("toolName");
                    if (toolName != null && !InternalTool().IsMatch(toolName) && Add(s, "tool", toolName, Find(turnId), at) is { } tool && callId != null)
                        tools[callId] = tool;
                    break;
                case "tool.execution_complete":
                    if (callId != null && tools.TryGetValue(callId, out var finished))
                    {
                        finished.Duration = Elapsed(finished.At, at);
                        if (d.Get("success").Exists()) finished.Status = d.True("success") ? "Completed" : "Failed";
                    }
                    break;
                case "subagent.started":
                    if (Add(s, "agent", d.Text("agentName") ?? d.Text("agentDisplayName"), current, at, d.Text("model")) is { } child && callId != null)
                        agents[callId] = child;
                    break;
                case "subagent.completed":
                case "subagent.failed":
                case "subagent.cancelled":
                    if (callId != null && agents.TryGetValue(callId, out var agent))
                    {
                        agent.Status = type.Split('.')[1];
                        agent.Duration = d.Number("durationMs") ?? Elapsed(agent.At, at);
                        agent.Total = d.Number("totalTokens");
                    }
                    break;
            }
        }
        // Provider accounting covers calls omitted from the optional diagnostics stream.
        if (accounting.Count > 0) s.Calls = accounting;
        return s;
    }

    [GeneratedRegex(@"<skill>[\s\S]*?<name>([^<>\r\n]+)</name>[\s\S]*?</skill>")]
    private static partial Regex SkillTag();
    [GeneratedRegex(@"^(skill|task|delegate|agent|invoke_skill|spawn_agent|run_subagent)$", RegexOptions.IgnoreCase)]
    private static partial Regex InternalTool();
}

internal static class Processes
{
    internal static Process Start(string name, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(name) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        return Process.Start(info) ?? throw new IOException("Could not start " + name + ".");
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
