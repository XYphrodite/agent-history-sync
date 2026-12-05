namespace CodexHistorySync.Core.Model;

public enum ObjectKind
{
    ActiveSession,
    ArchivedSession,
    Attachment,
    Tombstone,
    RepositoryIndex,
    /// <summary>Grok CLI session package (chat_history + summary under ~/.grok/sessions).</summary>
    GrokSession,
    /// <summary>
    /// Claude Code session package (one transcript under ~/.claude/projects only).
    /// Appended last on purpose: the value is persisted as an integer in the encrypted index and
    /// an undefined value fails the whole index, so existing members must keep their numbers and
    /// every machine must be upgraded before the first push carrying this kind (design D4).
    /// </summary>
    ClaudeSession,
    /// <summary>
    /// Continue session package (one session file plus its entry in the shared sessions.json).
    /// Appended after ClaudeSession for the same reason that one was appended last, and carrying
    /// the same obligation: upgrade every machine before the first push that includes one (C3).
    /// </summary>
    ContinueSession,

    /// <summary>
    /// One machine's own title and description for one session, stored beside the device state
    /// and never inside an agent home. Appended after ContinueSession for the same reason that
    /// one was appended last, and carrying the same obligation: upgrade every machine before the
    /// first push that includes one. It is also the first kind that is not session history, so
    /// nothing may import it through the agent-home writer.
    /// </summary>
    SessionAnnotations,

    /// <summary>
    /// One Claude Code memory file under ~/.claude/projects/&lt;segment&gt;/memory.
    /// Appended last on purpose: the value is persisted as an integer in the encrypted index and
    /// an undefined value fails the whole index, so existing members must keep their numbers and
    /// every machine must be upgraded before the first push carrying this kind.
    /// </summary>
    ClaudeMemory,

    /// <summary>
    /// Kimi Code CLI session package (state.json plus agents/&lt;id&gt;/wire.jsonl and plan files under
    /// ~/.kimi-code/sessions). Appended after ClaudeMemory for the same reason that one was
    /// appended last, and carrying the same obligation: upgrade every machine before the first
    /// push that includes one.
    /// </summary>
    KimiSession,

    /// <summary>
    /// Muse session package (session.jsonl plus subagent sessions under
    /// ~/.local/share/muse/sessions). Appended after KimiSession for the same reason that one was
    /// appended last, and carrying the same obligation: upgrade every machine before the first
    /// push that includes one.
    /// </summary>
    MuseSession,

    /// <summary>
    /// Hermes Agent session package (one <c>sessions</c> row and its <c>messages</c> from
    /// state.db). Appended after MuseSession for the same reason that one was appended last, and
    /// carrying the same obligation: upgrade every machine before the first push that includes one.
    /// </summary>
    HermesSession,

    /// <summary>
    /// Xiaomi MiMo session package (one <c>session</c> row and its <c>message</c> and <c>part</c> rows from
    /// <c>mimocode.db</c>). Appended after HermesSession for the same reason that one was appended last, and
    /// carrying the same obligation: upgrade every machine before the first push that includes one.
    /// </summary>
    MimoSession,

    /// <summary>
    /// Google Antigravity (AGY) session package (conversation_summaries row, conversations/&lt;id&gt;.db steps,
    /// optional annotations/&lt;id&gt;.pbtxt, and brain/&lt;id&gt;/transcript.jsonl under ~/.gemini/antigravity-cli).
    /// Appended after MimoSession for the same reason that one was appended last, and
    /// carrying the same obligation: upgrade every machine before the first push that includes one.
    /// </summary>
    AntigravitySession = 14,

    /// <summary>
    /// Explicit-only encrypted snapshot of local AI harness settings, hooks, plugins, skills, and
    /// authentication credentials (managed via <c>agent-sync harness backup|list|inspect|restore|delete</c>).
    /// Preserved untouched by session sync and ignored by the web session reader. Appended last on
    /// purpose: upgrade every machine before the first harness backup.
    /// </summary>
    HarnessSnapshot = 15
}

public readonly record struct LogicalObjectId(string Value);

public readonly record struct ContentHash(string Hex);

public sealed record LocalObject(
    LogicalObjectId Id,
    ObjectKind Kind,
    string SourcePath,
    ContentHash Hash,
    long Length,
    DateTimeOffset LastWriteTimeUtc);
