using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodexHistorySync.Core.Antigravity;
using CodexHistorySync.Core.Conversion;
using CodexHistorySync.Core.Hermes;
using CodexHistorySync.Core.Management;
using CodexHistorySync.Core.Mimo;
using CodexHistorySync.Core.Viewing;

namespace CodexHistorySync.Web;

public enum RichEntryKind
{
    User,
    Assistant,
    Thinking,
    ToolCall,
    ToolResult,
    Notification
}

public sealed record RichTraceEntry(
    int Index,
    RichEntryKind Kind,
    string Label,
    string Text,
    DateTimeOffset? Timestamp = null,
    string? CallId = null)
{
    public string KindName => Kind switch
    {
        RichEntryKind.User => "user",
        RichEntryKind.Assistant => "assistant",
        RichEntryKind.Thinking => "thinking",
        RichEntryKind.ToolCall => "tool_call",
        RichEntryKind.ToolResult => "tool_result",
        RichEntryKind.Notification => "notification",
        _ => "assistant"
    };
}

public sealed record RichSessionTrace(
    ManagedSession Session,
    IReadOnlyList<RichTraceEntry> Entries,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Reads rich session traces including thinking blocks, tool calls and tool results
/// across Codex, Claude, Antigravity, Hermes, Grok and MiMo, with graceful fallback
/// to <see cref="SessionContentReader"/> for all other agents.
/// </summary>
public sealed class RichTraceReader(ISessionContentReader? fallbackReader = null)
{
    private readonly ISessionContentReader fallback = fallbackReader ?? new SessionContentReader();

    public async Task<RichSessionTrace> ReadAsync(ManagedSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ct.ThrowIfCancellationRequested();
        if (!session.CanRead)
            throw new InvalidDataException("The session is not readable.");

        try
        {
            return session.Agent switch
            {
                ManagedAgent.Codex => await ReadCodexAsync(session, ct).ConfigureAwait(false),
                ManagedAgent.Claude => await ReadClaudeAsync(session, ct).ConfigureAwait(false),
                ManagedAgent.Antigravity => ReadAntigravity(session, ct),
                ManagedAgent.Hermes => ReadHermes(session, ct),
                ManagedAgent.Grok => await ReadGrokAsync(session, ct).ConfigureAwait(false),
                ManagedAgent.Mimo => ReadMimo(session, ct),
                _ => await ReadFallbackAsync(session, ct).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            return await ReadFallbackAsync(session, ct).ConfigureAwait(false);
        }
    }

    private async Task<RichSessionTrace> ReadFallbackAsync(ManagedSession session, CancellationToken ct)
    {
        var conversation = await fallback.ReadAsync(session, ct).ConfigureAwait(false);
        var entries = conversation.Turns.Select((turn, i) => new RichTraceEntry(
            i,
            turn.Role == ConversationRole.User ? RichEntryKind.User : RichEntryKind.Assistant,
            turn.Role == ConversationRole.User ? "User" : "Assistant",
            turn.Text)).ToArray();
        return new RichSessionTrace(session, entries, []);
    }

    private static async Task<RichSessionTrace> ReadCodexAsync(ManagedSession session, CancellationToken ct)
    {
        var entries = new List<RichTraceEntry>();
        var warnings = new List<string>();
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformed = 0;

        await using var stream = new FileStream(session.NativePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, false), true, 65536);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { malformed++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("payload", out var payload) ||
                    payload.ValueKind != JsonValueKind.Object)
                    continue;
                if (GetStr(root, "type") != "response_item") continue;

                var ts = DateTimeOffset.TryParse(GetStr(root, "timestamp"), out var parsedTs) ? parsedTs : (DateTimeOffset?)null;
                var itemType = GetStr(payload, "type");
                var callId = GetStr(payload, "call_id");

                switch (itemType)
                {
                    case "message":
                    {
                        var role = GetStr(payload, "role");
                        if (role is not ("user" or "assistant")) break;
                        var content = ExtractCodexMessageText(payload);
                        if (string.IsNullOrWhiteSpace(content)) break;
                        var isNotif = content.TrimStart().StartsWith("<subagent_notification>", StringComparison.Ordinal);
                        entries.Add(new RichTraceEntry(
                            entries.Count,
                            isNotif ? RichEntryKind.Notification : role == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                            isNotif ? "Subagent notification" : role == "user" ? "User" : "Assistant",
                            content,
                            ts));
                        break;
                    }
                    case "reasoning":
                    {
                        var summary = ExtractCodexReasoning(payload);
                        if (!string.IsNullOrWhiteSpace(summary))
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", summary, ts));
                        break;
                    }
                    case "function_call":
                    case "custom_tool_call":
                    {
                        var name = GetStr(payload, "name") ?? "Tool";
                        if (callId is not null) calls[callId] = name;
                        var argText = PrettyJsonOrString(payload, itemType == "function_call" ? "arguments" : "input");
                        entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, name, argText, ts, callId));
                        break;
                    }
                    case "function_call_output":
                    case "custom_tool_call_output":
                    {
                        var tool = callId is not null && calls.TryGetValue(callId, out var known) ? known : "Tool";
                        entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, tool + " · result",
                            PrettyJsonOrString(payload, "output"), ts, callId));
                        break;
                    }
                    case "web_search_call":
                    case "local_shell_call":
                    case "image_generation_call":
                    {
                        entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, itemType,
                            PrettyJsonOrString(payload, "action"), ts, callId));
                        break;
                    }
                }
            }
        }

        if (malformed > 0) warnings.Add($"Skipped {malformed} malformed JSONL record(s).");
        return new RichSessionTrace(session, entries, warnings);
    }

    private static async Task<RichSessionTrace> ReadClaudeAsync(ManagedSession session, CancellationToken ct)
    {
        var entries = new List<RichTraceEntry>();
        var warnings = new List<string>();
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformed = 0;

        await using var stream = new FileStream(session.NativePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, false), true, 65536);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { malformed++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = GetStr(root, "type");
                if (type is not ("user" or "assistant")) continue;
                if (root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) continue;

                var ts = DateTimeOffset.TryParse(GetStr(root, "timestamp"), out var parsedTs) ? parsedTs : (DateTimeOffset?)null;
                if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                if (!msg.TryGetProperty("content", out var content)) continue;

                if (content.ValueKind == JsonValueKind.String)
                {
                    var txt = content.GetString();
                    if (!string.IsNullOrWhiteSpace(txt) && !(type == "user" && ConversationTechnicalText.IsWrapper(txt)))
                    {
                        entries.Add(new RichTraceEntry(
                            entries.Count,
                            type == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                            type == "user" ? "User" : "Assistant",
                            txt,
                            ts));
                    }
                    continue;
                }

                if (content.ValueKind != JsonValueKind.Array) continue;
                var textParts = new List<string>();
                void FlushText()
                {
                    if (textParts.Count == 0) return;
                    var joined = string.Join("\n\n", textParts);
                    textParts.Clear();
                    if (!string.IsNullOrWhiteSpace(joined))
                    {
                        entries.Add(new RichTraceEntry(
                            entries.Count,
                            type == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                            type == "user" ? "User" : "Assistant",
                            joined,
                            ts));
                    }
                }

                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) continue;
                    var blockType = GetStr(block, "type");
                    switch (blockType)
                    {
                        case "text":
                        {
                            var txt = GetStr(block, "text");
                            if (!string.IsNullOrWhiteSpace(txt) && !(type == "user" && ConversationTechnicalText.IsWrapper(txt)))
                                textParts.Add(txt);
                            break;
                        }
                        case "thinking":
                        {
                            FlushText();
                            var thinking = GetStr(block, "thinking");
                            if (!string.IsNullOrWhiteSpace(thinking))
                                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", thinking, ts));
                            break;
                        }
                        case "tool_use":
                        {
                            FlushText();
                            var name = GetStr(block, "name") ?? "Tool";
                            var id = GetStr(block, "id");
                            if (id is not null) calls[id] = name;
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, name,
                                PrettyJsonOrString(block, "input"), ts, id));
                            break;
                        }
                        case "tool_result":
                        {
                            FlushText();
                            var id = GetStr(block, "tool_use_id");
                            var name = id is not null && calls.TryGetValue(id, out var known) ? known : "Tool";
                            var resultText = ExtractClaudeToolResult(block);
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, name + " · result",
                                resultText, ts, id));
                            break;
                        }
                    }
                }
                FlushText();
            }
        }

        if (malformed > 0) warnings.Add($"Skipped {malformed} malformed JSONL record(s).");
        return new RichSessionTrace(session, entries, warnings);
    }

    private static RichSessionTrace ReadAntigravity(ManagedSession session, CancellationToken ct)
    {
        string convDbPath;
        if (AntigravityPaths.TryParseAnchor(session.NativePath, out var home, out var sid))
            convDbPath = new AntigravityPaths(home).ConversationDatabasePath(sid);
        else if (session.NativePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            convDbPath = Path.GetFullPath(session.NativePath);
        else
            throw new InvalidDataException("Invalid Antigravity session path.");

        var steps = AntigravityDatabase.ReadSteps(convDbPath);
        var entries = new List<RichTraceEntry>();

        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (step.StepType == AntigravityProtobuf.StepTypeUserInput)
            {
                var text = AntigravityProtobuf.ExtractUserInput(step.Payload);
                if (!string.IsNullOrWhiteSpace(text) && !ConversationTechnicalText.IsWrapper(text))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.User, "User", text));
            }
            else if (step.StepType == AntigravityProtobuf.StepTypePlannerResponse)
            {
                var (response, thinking) = AntigravityProtobuf.ExtractPlannerResponse(step.Payload);
                if (!string.IsNullOrWhiteSpace(thinking))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", thinking));

                foreach (var (toolName, toolArgs, callId) in ExtractAntigravityToolCalls(step.Payload))
                {
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, toolName, toolArgs, CallId: callId));
                }

                if (!string.IsNullOrWhiteSpace(response))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Assistant, "Assistant", response));
            }
        }

        return new RichSessionTrace(session, entries, []);
    }

    private static RichSessionTrace ReadHermes(ManagedSession session, CancellationToken ct)
    {
        if (!HermesPaths.TryParseAnchor(session.NativePath, out var home, out var profile, out var sessionId))
            throw new InvalidDataException("Invalid Hermes anchor.");

        var snapshot = HermesSessionDatabase.ReadOne(new HermesPaths(home), profile, sessionId)
            ?? throw new InvalidDataException("Hermes session not found.");

        var entries = new List<RichTraceEntry>();
        foreach (var message in snapshot.Messages)
        {
            ct.ThrowIfCancellationRequested();
            var role = HermesCellText(message, "role");
            var ts = HermesTimestamp(message);

            if (role == "user")
            {
                var content = ExtractHermesContent(HermesCellText(message, "content"));
                if (!string.IsNullOrWhiteSpace(content) && !ConversationTechnicalText.IsWrapper(content))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.User, "User", content, ts));
            }
            else if (role == "assistant")
            {
                var reasoning = HermesCellText(message, "reasoning");
                if (!string.IsNullOrWhiteSpace(reasoning))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", reasoning, ts));

                var content = ExtractHermesContent(HermesCellText(message, "content"));
                if (!string.IsNullOrWhiteSpace(content))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Assistant, "Assistant", content, ts));

                var toolCallsRaw = HermesCellText(message, "tool_calls");
                if (!string.IsNullOrWhiteSpace(toolCallsRaw))
                    AppendToolCallsJson(entries, toolCallsRaw, ts);
            }
            else if (role == "tool")
            {
                var name = HermesCellText(message, "tool_name") ?? "Tool";
                var callId = HermesCellText(message, "tool_call_id");
                var content = ExtractHermesContent(HermesCellText(message, "content")) ?? string.Empty;
                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, name + " · result", content, ts, callId));
            }
        }

        return new RichSessionTrace(session, entries, []);
    }

    private static async Task<RichSessionTrace> ReadGrokAsync(ManagedSession session, CancellationToken ct)
    {
        var chatPath = Path.Combine(Path.GetFullPath(session.NativePath), "chat_history.jsonl");
        var entries = new List<RichTraceEntry>();
        var warnings = new List<string>();
        var malformed = 0;

        await using var stream = new FileStream(chatPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, false), true, 65536);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { malformed++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var role = GetStr(root, "role") ?? GetStr(root, "type");
                var ts = DateTimeOffset.TryParse(GetStr(root, "timestamp"), out var parsedTs) ? parsedTs : (DateTimeOffset?)null;

                if (role == "tool")
                {
                    var name = GetStr(root, "name") ?? "Tool";
                    var callId = GetStr(root, "tool_call_id");
                    var text = ExtractGenericContent(root);
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, name + " · result", text, ts, callId));
                    continue;
                }

                if (role is not ("user" or "assistant")) continue;

                var reasoning = GetStr(root, "reasoning_content") ?? GetStr(root, "reasoning") ?? GetStr(root, "thinking");
                if (!string.IsNullOrWhiteSpace(reasoning))
                    entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", reasoning, ts));

                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in content.EnumerateArray())
                    {
                        if (block.ValueKind != JsonValueKind.Object) continue;
                        var btype = GetStr(block, "type");
                        if (btype is "text" or "input_text" or "output_text")
                        {
                            var txt = GetStr(block, "text");
                            if (!string.IsNullOrWhiteSpace(txt) && !(role == "user" && ConversationTechnicalText.IsWrapper(txt)))
                            {
                                entries.Add(new RichTraceEntry(entries.Count,
                                    role == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                                    role == "user" ? "User" : "Assistant", txt, ts));
                            }
                        }
                        else if (btype is "thinking" or "reasoning")
                        {
                            var txt = GetStr(block, "thinking") ?? GetStr(block, "text") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(txt))
                                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", txt, ts));
                        }
                        else if (btype is "tool_use" or "tool_call")
                        {
                            var name = GetStr(block, "name") ?? "Tool";
                            var id = GetStr(block, "id");
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, name,
                                PrettyJsonOrString(block, "input"), ts, id));
                        }
                        else if (btype == "tool_result")
                        {
                            var id = GetStr(block, "tool_use_id");
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, "Tool · result",
                                ExtractClaudeToolResult(block), ts, id));
                        }
                    }
                }
                else
                {
                    var text = ExtractGenericContent(root);
                    if (!string.IsNullOrWhiteSpace(text) && !(role == "user" && ConversationTechnicalText.IsWrapper(text)))
                    {
                        entries.Add(new RichTraceEntry(entries.Count,
                            role == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                            role == "user" ? "User" : "Assistant", text, ts));
                    }
                }

                if (root.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    AppendToolCallsElement(entries, tcs, ts);
            }
        }

        if (malformed > 0) warnings.Add($"Skipped {malformed} malformed JSONL record(s).");
        return new RichSessionTrace(session, entries, warnings);
    }

    private static RichSessionTrace ReadMimo(ManagedSession session, CancellationToken ct)
    {
        if (!MimoPaths.TryParseAnchor(session.NativePath, out var home, out var sessionId))
            throw new InvalidDataException("Invalid MiMo anchor.");

        var snapshot = MimoSessionDatabase.ReadOne(new MimoPaths(home), sessionId)
            ?? throw new InvalidDataException("MiMo session not found.");

        var entries = new List<RichTraceEntry>();
        for (var i = 0; i < snapshot.Messages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var messageCells = snapshot.Messages[i];
            var parts = i < snapshot.Parts.Count ? snapshot.Parts[i] : [];
            var role = TryGetMimoRole(messageCells);
            if (role is null) continue;

            foreach (var part in parts)
            {
                var dataText = part.Cells.FirstOrDefault(c => string.Equals(c.Name, "data", StringComparison.Ordinal))?.Text;
                if (string.IsNullOrWhiteSpace(dataText)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(dataText);
                    var root = doc.RootElement;
                    var ptype = GetStr(root, "type");
                    if (ptype == "text")
                    {
                        var txt = GetStr(root, "text");
                        if (!string.IsNullOrWhiteSpace(txt) && !(role == "user" && ConversationTechnicalText.IsWrapper(txt)))
                        {
                            entries.Add(new RichTraceEntry(entries.Count,
                                role == "user" ? RichEntryKind.User : RichEntryKind.Assistant,
                                role == "user" ? "User" : "Assistant", txt));
                        }
                    }
                    else if (ptype is "reasoning" or "thinking")
                    {
                        var txt = GetStr(root, "text") ?? GetStr(root, "reasoning");
                        if (!string.IsNullOrWhiteSpace(txt))
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.Thinking, "Thinking", txt));
                    }
                    else if (ptype == "tool")
                    {
                        var tool = GetStr(root, "tool") ?? GetStr(root, "name") ?? "Tool";
                        var callId = GetStr(root, "callID") ?? GetStr(root, "callId");
                        if (root.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
                        {
                            var input = PrettyJsonOrString(state, "input");
                            entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, tool, input, CallId: callId));
                            var output = PrettyJsonOrString(state, "output");
                            if (!string.IsNullOrWhiteSpace(output))
                                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolResult, tool + " · result", output, CallId: callId));
                        }
                    }
                }
                catch (JsonException) { }
            }
        }

        return new RichSessionTrace(session, entries, []);
    }

    public static string RenderMarkdown(RichSessionTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var sb = new StringBuilder();
        var title = (trace.Session.Annotation?.Title ?? trace.Session.Title).Replace('\r', ' ').Replace('\n', ' ');
        sb.Append("# ").AppendLine(title).AppendLine();
        sb.Append("- Agent: ").AppendLine(trace.Session.Agent.ToString());
        sb.Append("- Session: `").Append(trace.Session.SessionId).AppendLine("`");
        sb.Append("- Updated: ").AppendLine(trace.Session.LastModifiedAt.ToString("u", CultureInfo.InvariantCulture));
        foreach (var warning in trace.Warnings)
            sb.Append("\n> ").AppendLine(warning.Replace('\r', ' ').Replace('\n', ' '));

        foreach (var entry in trace.Entries)
        {
            sb.Append("\n## ").AppendLine(entry.Label.Replace('\r', ' ').Replace('\n', ' '));
            if (entry.Timestamp is { } ts)
                sb.AppendLine().AppendLine(ts.ToString("u", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(entry.CallId))
                sb.AppendLine().Append("Call ID: `").Append(entry.CallId).AppendLine("`");
            sb.AppendLine();

            if (entry.Kind is RichEntryKind.ToolCall or RichEntryKind.ToolResult or RichEntryKind.Notification)
            {
                var fence = FenceFor(entry.Text);
                sb.Append(fence).AppendLine("text").AppendLine(entry.Text).AppendLine(fence);
            }
            else if (entry.Kind == RichEntryKind.Thinking)
            {
                sb.AppendLine("<details><summary>Thinking</summary>\n");
                sb.AppendLine(entry.Text);
                sb.AppendLine("\n</details>");
            }
            else
            {
                sb.AppendLine(entry.Text);
            }
        }

        return sb.ToString();
    }

    private static string FenceFor(string text)
    {
        var longest = 0;
        var current = 0;
        foreach (var ch in text)
        {
            current = ch == '`' ? current + 1 : 0;
            if (current > longest) longest = current;
        }
        return new string('`', Math.Max(3, longest + 1));
    }

    private static string ExtractCodexMessageText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind != JsonValueKind.Array) return string.Empty;
        return string.Join("\n\n", content.EnumerateArray()
            .Where(b => b.ValueKind == JsonValueKind.Object && GetStr(b, "type") is "input_text" or "output_text" or "text")
            .Select(b => GetStr(b, "text"))
            .Where(t => !string.IsNullOrEmpty(t) && !ConversationTechnicalText.IsWrapper(t!))!);
    }

    private static string ExtractCodexReasoning(JsonElement payload)
    {
        if (!payload.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Array)
            return string.Empty;
        return string.Join("\n\n", summary.EnumerateArray()
            .Where(b => b.ValueKind == JsonValueKind.Object)
            .Select(b => GetStr(b, "text"))
            .Where(t => !string.IsNullOrWhiteSpace(t))!);
    }

    private static string ExtractClaudeToolResult(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) parts.Add(item.GetString()!);
                else if (item.ValueKind == JsonValueKind.Object && GetStr(item, "text") is { } t) parts.Add(t);
                else parts.Add(item.GetRawText());
            }
            return string.Join("\n", parts);
        }
        return content.GetRawText();
    }

    private static string ExtractGenericContent(JsonElement root)
    {
        if (!root.TryGetProperty("content", out var content)) return string.Empty;
        return content.ValueKind == JsonValueKind.String ? content.GetString()! : content.GetRawText();
    }

    private static string? ExtractHermesContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var trimmed = content.Trim();
        if (!trimmed.StartsWith('[')) return content;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return content;
            var sb = new StringBuilder();
            foreach (var part in doc.RootElement.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                else if (part.ValueKind == JsonValueKind.Object && GetStr(part, "text") is { } t) sb.Append(t);
            }
            return sb.Length > 0 ? sb.ToString() : content;
        }
        catch (JsonException) { return content; }
    }

    private static void AppendToolCallsJson(List<RichTraceEntry> entries, string rawJson, DateTimeOffset? ts)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                AppendToolCallsElement(entries, doc.RootElement, ts);
        }
        catch (JsonException) { }
    }

    private static void AppendToolCallsElement(List<RichTraceEntry> entries, JsonElement array, DateTimeOffset? ts)
    {
        foreach (var tc in array.EnumerateArray())
        {
            if (tc.ValueKind != JsonValueKind.Object) continue;
            var callId = GetStr(tc, "id");
            if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
            {
                var name = GetStr(fn, "name") ?? "Tool";
                var args = PrettyJsonOrString(fn, "arguments");
                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, name, args, ts, callId));
            }
            else
            {
                var name = GetStr(tc, "name") ?? "Tool";
                var args = PrettyJsonOrString(tc, "arguments");
                if (string.IsNullOrEmpty(args)) args = PrettyJsonOrString(tc, "input");
                entries.Add(new RichTraceEntry(entries.Count, RichEntryKind.ToolCall, name, args, ts, callId));
            }
        }
    }

    private static List<(string Name, string Args, string? CallId)> ExtractAntigravityToolCalls(ReadOnlySpan<byte> stepPayload)
    {
        var results = new List<(string, string, string?)>();
        if (stepPayload.IsEmpty) return results;

        // Planner response body is field 20 on step payload; repeated field 7 inside body holds tool calls
        // (each tool call typically has field 1 = id, field 2 = name, field 3 = arguments_json).
        var body = TryReadProtoField(stepPayload, 20, out var plannerBody) ? plannerBody : stepPayload;
        var offset = 0;
        while (offset < body.Length)
        {
            if (!TryReadVarint(body, ref offset, out var tag)) break;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 0) { if (!TryReadVarint(body, ref offset, out _)) break; }
            else if (wire == 1) { if (offset + 8 > body.Length) break; offset += 8; }
            else if (wire == 5) { if (offset + 4 > body.Length) break; offset += 4; }
            else if (wire == 2)
            {
                if (!TryReadVarint(body, ref offset, out var len) || len > (ulong)(body.Length - offset)) break;
                var slice = body.Slice(offset, (int)len);
                offset += (int)len;
                if (field == 7 && !slice.IsEmpty)
                {
                    var callId = TryReadProtoString(slice, 1);
                    var name = TryReadProtoString(slice, 2) ?? "Tool";
                    var args = TryReadProtoString(slice, 3) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(args)) args = TryPrettyJson(args);
                    results.Add((name, args, callId));
                }
            }
            else break;
        }
        return results;
    }

    private static bool TryReadProtoField(ReadOnlySpan<byte> msg, int targetField, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        var offset = 0;
        while (offset < msg.Length)
        {
            if (!TryReadVarint(msg, ref offset, out var tag)) return false;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 0) { if (!TryReadVarint(msg, ref offset, out _)) return false; }
            else if (wire == 1) { if (offset + 8 > msg.Length) return false; offset += 8; }
            else if (wire == 5) { if (offset + 4 > msg.Length) return false; offset += 4; }
            else if (wire == 2)
            {
                if (!TryReadVarint(msg, ref offset, out var len) || len > (ulong)(msg.Length - offset)) return false;
                var s = msg.Slice(offset, (int)len);
                offset += (int)len;
                if (field == targetField) { slice = s; return true; }
            }
            else return false;
        }
        return false;
    }

    private static string? TryReadProtoString(ReadOnlySpan<byte> msg, int field) =>
        TryReadProtoField(msg, field, out var slice) && !slice.IsEmpty ? Encoding.UTF8.GetString(slice) : null;

    private static bool TryReadVarint(ReadOnlySpan<byte> buf, ref int offset, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (offset < buf.Length && shift < 64)
        {
            var b = buf[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static string? HermesCellText(IReadOnlyList<HermesCell> cells, string name) =>
        cells.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))?.Text;

    private static DateTimeOffset? HermesTimestamp(IReadOnlyList<HermesCell> cells)
    {
        var cell = cells.FirstOrDefault(c => string.Equals(c.Name, "timestamp", StringComparison.Ordinal) ||
                                             string.Equals(c.Name, "created_at", StringComparison.Ordinal));
        if (cell is null) return null;
        if (cell.Integer is { } iv)
        {
            var ms = iv > 1_000_000_000_000L ? iv : iv * 1000L;
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        if (cell.Text is not null && double.TryParse(cell.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            var ms = (long)Math.Round(d > 1e12 ? d : d * 1000d);
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        return null;
    }

    private static string? TryGetMimoRole(IReadOnlyList<MimoCell> cells)
    {
        var data = cells.FirstOrDefault(c => string.Equals(c.Name, "data", StringComparison.Ordinal))?.Text;
        if (!string.IsNullOrWhiteSpace(data))
        {
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (GetStr(doc.RootElement, "role") is "user" or "assistant" && GetStr(doc.RootElement, "role") is { } r)
                    return r;
            }
            catch (JsonException) { }
        }
        var role = cells.FirstOrDefault(c => string.Equals(c.Name, "role", StringComparison.Ordinal))?.Text;
        return role is "user" or "assistant" ? role : null;
    }

    private static string PrettyJsonOrString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.String) return TryPrettyJson(value.GetString()!);
        return TryPrettyJson(value.GetRawText());
    }

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string TryPrettyJson(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return raw;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return JsonSerializer.Serialize(doc.RootElement, IndentedJson);
        }
        catch (JsonException) { return raw; }
    }

    private static string? GetStr(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var val) &&
        val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
}
