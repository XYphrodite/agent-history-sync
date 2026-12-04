using CodexHistorySync.Core.Annotations;
using CodexHistorySync.Core.Antigravity;
using CodexHistorySync.Core.Claude;
using CodexHistorySync.Core.Codex;
using CodexHistorySync.Core.Continue;
using CodexHistorySync.Core.Grok;
using CodexHistorySync.Core.Hermes;
using CodexHistorySync.Core.Kimi;
using CodexHistorySync.Core.Management;
using CodexHistorySync.Core.Mimo;
using CodexHistorySync.Core.Search;
using CodexHistorySync.Core.Viewing;

namespace CodexHistorySync.Web;

/// <summary>
/// Manages the container-local read-only mirror directories for all agents and search/annotation state.
/// Never touches real host user profile paths.
/// </summary>
public sealed class MirrorWorkspace : IDisposable
{
    public string AppDataDirectory { get; }
    public string SessionsRoot { get; }

    public CodexPaths Codex { get; }
    public GrokPaths Grok { get; }
    public ClaudePaths Claude { get; }
    public ContinuePaths Continue { get; }
    public KimiPaths Kimi { get; }
    public HermesPaths Hermes { get; }
    public MimoPaths Mimo { get; }
    public AntigravityPaths Antigravity { get; }
    public SessionAnnotationStore AnnotationStore { get; }
    public AnnotatedSessionCatalog Catalog { get; }
    public LocalSessionFamilyReader FamilyReader { get; }
    public SessionSearchIndex SearchIndex { get; }

    public MirrorWorkspace(WebReaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = Path.GetFullPath(options.DataDirectory);
        AppDataDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(options.AppDataDirectoryOverride)
            ? Path.Combine(root, "appdata")
            : options.AppDataDirectoryOverride);
        SessionsRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(options.SessionsDirectoryOverride)
            ? Path.Combine(root, "sessions")
            : options.SessionsDirectoryOverride);

        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(SessionsRoot);

        // Prepare every agent's expected directory layout so SyncMode.Pull materializes every agent kind.
        var codexHome = EnsureDir(Path.Combine(SessionsRoot, "codex"));
        EnsureDir(Path.Combine(codexHome, "sessions"));
        EnsureDir(Path.Combine(codexHome, "archived_sessions"));
        EnsureDir(Path.Combine(codexHome, "attachments"));
        Codex = CodexPaths.ResolveLayout(codexHome);

        var grokHome = EnsureDir(Path.Combine(SessionsRoot, "grok"));
        var grokSessions = EnsureDir(Path.Combine(grokHome, "sessions"));
        Grok = new GrokPaths(grokHome, grokSessions);

        var claudeHome = EnsureDir(Path.Combine(SessionsRoot, "claude"));
        var claudeProjects = EnsureDir(Path.Combine(claudeHome, "projects"));
        Claude = new ClaudePaths(claudeHome, claudeProjects);

        var continueHome = EnsureDir(Path.Combine(SessionsRoot, "continue"));
        var continueSessions = EnsureDir(Path.Combine(continueHome, "sessions"));
        Continue = new ContinuePaths(continueHome, continueSessions);

        var kimiHome = EnsureDir(Path.Combine(SessionsRoot, "kimi"));
        var kimiSessions = EnsureDir(Path.Combine(kimiHome, "sessions"));
        Kimi = new KimiPaths(kimiHome, kimiSessions);

        var hermesHome = EnsureDir(Path.Combine(SessionsRoot, "hermes"));
        Hermes = new HermesPaths(hermesHome);

        var mimoHome = EnsureDir(Path.Combine(SessionsRoot, "mimo"));
        Mimo = new MimoPaths(mimoHome);

        var antigravityHome = EnsureDir(Path.Combine(SessionsRoot, "antigravity"));
        EnsureDir(Path.Combine(antigravityHome, "conversations"));
        EnsureDir(Path.Combine(antigravityHome, "annotations"));
        EnsureDir(Path.Combine(antigravityHome, "brain"));
        Antigravity = new AntigravityPaths(antigravityHome);

        AnnotationStore = new SessionAnnotationStore(AppDataDirectory);
        Directory.CreateDirectory(AnnotationStore.Directory);

        var localCatalog = new LocalSessionCatalog(
            Codex,
            Grok,
            new ReadOnlySessionActiveState(),
            Claude,
            Continue,
            Kimi,
            musePaths: null,
            Hermes,
            Mimo,
            Antigravity);

        Catalog = new AnnotatedSessionCatalog(localCatalog, AnnotationStore);
        FamilyReader = new LocalSessionFamilyReader(Codex, musePaths: null, Antigravity);
        SearchIndex = new SessionSearchIndex(AppDataDirectory);
    }

    private static string EnsureDir(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(full);
        return full;
    }

    public void Dispose() => SearchIndex.Dispose();

    private sealed class ReadOnlySessionActiveState : IManagedSessionActiveState
    {
        private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.Ordinal);
        public Task<IReadOnlySet<string>> GetActiveSessionIdsAsync(ManagedAgent agent, CancellationToken cancellationToken) =>
            Task.FromResult(Empty);
        public Task<bool> IsActiveAsync(ManagedAgent agent, string sessionId, string nativePath, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }
}
