using System.Security.Cryptography;
using System.Text;
using CodexHistorySync.Core.Codex;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Management;
using CodexHistorySync.Core.Search;
using CodexHistorySync.Core.State;
using CodexHistorySync.Core.Sync;
using CodexHistorySync.Remote;

namespace CodexHistorySync.Web;

public sealed record SyncStatusSnapshot(
    string State,
    bool IsReady,
    string? LastRevision,
    DateTimeOffset? LastSyncedAt,
    DateTimeOffset? LastAttemptAt,
    int TotalSessions,
    IReadOnlyDictionary<string, int> CountsByAgent,
    string? LastError,
    string? LastSyncSummary,
    string Version);

public sealed record SessionListItem(
    string Agent,
    string SessionId,
    string Title,
    string? Description,
    DateTimeOffset LastModifiedAt,
    bool CanRead,
    string? Snippet = null);

public sealed record SessionListResponse(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<SessionListItem> Items);

/// <summary>
/// Keeps a local read-only mirror of the encrypted remote repository in sync (pull-only),
/// scans all agent session catalogs, and updates the SQLite FTS5 search index.
/// </summary>
public sealed class SessionMirrorService : BackgroundService
{
    private readonly WebReaderOptions options;
    private readonly MirrorWorkspace workspace;
    private readonly SessionContentReader contentReader = new();
    private readonly RichTraceReader traceReader;
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly SemaphoreSlim triggerSignal = new(0, 1);
    private readonly object stateLock = new();

    private string? repositoryId;
    private byte[]? masterKey;
    private string state = "starting";
    private bool isReady;
    private string? lastRevision;
    private DateTimeOffset? lastSyncedAt;
    private DateTimeOffset? lastAttemptAt;
    private string? lastError;
    private string? lastSyncSummary;
    private ManagedSession[] orderedSessions = [];
    private Dictionary<(ManagedAgent, string), ManagedSession> sessionMap = [];
    private IReadOnlyDictionary<string, int> countsByAgent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    public SessionMirrorService(WebReaderOptions options, MirrorWorkspace workspace)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        traceReader = new RichTraceReader(contentReader);
    }

    public SyncStatusSnapshot GetStatus()
    {
        lock (stateLock)
        {
            return new SyncStatusSnapshot(
                state,
                isReady,
                lastRevision,
                lastSyncedAt,
                lastAttemptAt,
                orderedSessions.Length,
                countsByAgent,
                lastError,
                lastSyncSummary,
                typeof(SessionMirrorService).Assembly.GetName().Version?.ToString(3) ?? "0.22.2");
        }
    }

    public bool TriggerSync()
    {
        if (string.IsNullOrWhiteSpace(options.RepositoryUrl)) return false;
        if (triggerSignal.CurrentCount == 0)
        {
            try { triggerSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
        return true;
    }

    public async Task RefreshCatalogAsync(CancellationToken ct)
    {
        MirrorTimestampRestorer.RestoreTimestamps(workspace);
        var snapshot = await workspace.Catalog.ScanAsync(ct).ConfigureAwait(false);
        var all = snapshot.ConfiguredAgents
            .SelectMany(snapshot.For)
            .OrderByDescending(s => s.LastModifiedAt)
            .ToArray();

        var map = new Dictionary<(ManagedAgent, string), ManagedSession>(all.Length);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in all)
        {
            map[(s.Agent, s.SessionId)] = s;
            var key = s.Agent.ToString();
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        lock (stateLock)
        {
            orderedSessions = all;
            sessionMap = map;
            countsByAgent = counts;
            isReady = true;
        }

        await BatchedSearchIndexer.EnsureCurrentBatchedAsync(
            workspace.SearchIndex,
            all,
            contentReader,
            progress => { lock (stateLock) lastSyncSummary = progress; },
            ct).ConfigureAwait(false);
    }

    public async Task<SessionListResponse> QuerySessionsAsync(
        string? agent,
        string? query,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int offset,
        int limit,
        CancellationToken ct)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);

        ManagedAgent? agentFilter = null;
        if (!string.IsNullOrWhiteSpace(agent) && !string.Equals(agent, "all", StringComparison.OrdinalIgnoreCase))
        {
            if (Enum.TryParse<ManagedAgent>(agent, ignoreCase: true, out var parsed))
                agentFilter = parsed;
            else
                return new SessionListResponse(0, offset, limit, []);
        }

        IReadOnlyList<ManagedSession> snapshot;
        lock (stateLock) snapshot = orderedSessions;

        Dictionary<(ManagedAgent, string), SessionSearchHit>? ftsHits = null;
        var trimmedQuery = query?.Trim() ?? string.Empty;
        if (trimmedQuery.Length > 0)
        {
            var hits = await workspace.SearchIndex.SearchAsync(trimmedQuery, SessionSearchIndex.MaximumSearchLimit, ct)
                .ConfigureAwait(false);
            ftsHits = new Dictionary<(ManagedAgent, string), SessionSearchHit>(hits.Count);
            foreach (var h in hits)
                ftsHits.TryAdd((h.Agent, h.SessionId), h);
        }

        var filtered = new List<(ManagedSession Session, string? Snippet, double SortRank)>();
        foreach (var s in snapshot)
        {
            if (agentFilter is { } af && s.Agent != af) continue;
            if (from is { } f && s.LastModifiedAt < f) continue;
            if (to is { } t && s.LastModifiedAt > t) continue;

            if (trimmedQuery.Length > 0)
            {
                var title = s.Annotation?.Title ?? s.Title;
                var desc = s.Annotation?.Description ?? string.Empty;
                var titleMatch = title.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                    || desc.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                    || s.SessionId.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase);

                SessionSearchHit? hit = null;
                var ftsMatch = ftsHits is not null && ftsHits.TryGetValue((s.Agent, s.SessionId), out hit);
                if (!titleMatch && !ftsMatch) continue;

                // Prefer title matches and strong BM25 hits when searching.
                var rank = ftsMatch ? hit!.Rank : (titleMatch ? -1000.0 : 0.0);
                filtered.Add((s, hit?.Snippet, rank));
            }
            else
            {
                filtered.Add((s, null, 0.0));
            }
        }

        if (trimmedQuery.Length > 0)
            filtered.Sort((a, b) => a.SortRank.CompareTo(b.SortRank) is var cmp && cmp != 0
                ? cmp
                : b.Session.LastModifiedAt.CompareTo(a.Session.LastModifiedAt));

        var items = filtered
            .Skip(offset)
            .Take(limit)
            .Select(x => new SessionListItem(
                x.Session.Agent.ToString(),
                x.Session.SessionId,
                x.Session.Annotation?.Title ?? x.Session.Title,
                x.Session.Annotation?.Description,
                x.Session.LastModifiedAt,
                x.Session.CanRead,
                x.Snippet))
            .ToArray();

        return new SessionListResponse(filtered.Count, offset, limit, items);
    }

    public bool TryGetSession(ManagedAgent agent, string sessionId, out ManagedSession session)
    {
        lock (stateLock)
            return sessionMap.TryGetValue((agent, sessionId), out session!);
    }

    public Task<RichSessionTrace> ReadTraceAsync(ManagedSession session, CancellationToken ct) =>
        traceReader.ReadAsync(session, ct);

    public Task<Core.Viewing.SessionThread> ReadFamilyAsync(ManagedSession session, CancellationToken ct) =>
        workspace.FamilyReader.ReadAsync(session, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // First, immediately scan whatever is already cached on disk in the mirror volume.
        try
        {
            await RefreshCatalogAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            SetError("Initial catalog scan failed: " + ex.Message);
        }

        if (string.IsNullOrWhiteSpace(options.RepositoryUrl) || !options.EnableBackgroundSync)
        {
            lock (stateLock)
            {
                state = "ready";
                isReady = true;
            }
            return;
        }

        // Pull loop: immediately check remote on startup, then poll on interval or manual trigger.
        var forcePull = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PullIfChangedAsync(forcePull, stoppingToken).ConfigureAwait(false);
                forcePull = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                SetError($"Sync error ({ex.GetType().Name}): {ex.Message}");
            }

            try
            {
                var signaled = await triggerSignal.WaitAsync(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken)
                    .ConfigureAwait(false);
                if (signaled) forcePull = true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task PullIfChangedAsync(bool force, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.RepositoryUrl)) return;

        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (stateLock) lastAttemptAt = DateTimeOffset.UtcNow;

            var endpoint = new StoreEndpoint(options.RepositoryUrl);
            using var client = new StoreClient(endpoint);
            await client.CheckInfoAsync(ct).ConfigureAwait(false);
            var setup = await client.ReadSetupAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Remote repository does not exist.");

            if (repositoryId is null || masterKey is null)
                await AuthenticateAsync(setup, ct).ConfigureAwait(false);

            if (!force && string.Equals(lastRevision, setup.Revision, StringComparison.Ordinal))
            {
                lock (stateLock)
                {
                    state = "ready";
                    lastError = null;
                }
                return;
            }

            lock (stateLock)
            {
                state = "syncing";
                lastError = null;
                lastSyncSummary = "Checking remote index…";
            }

            var puller = new MirrorPuller(
                repositoryId!,
                masterKey!,
                workspace,
                endpoint,
                progress =>
                {
                    lock (stateLock) lastSyncSummary = progress;
                });

            // Strictly pull-only, streaming one object at a time (constant memory).
            var result = await puller.PullAsync(ct).ConfigureAwait(false);
            lock (stateLock) lastSyncSummary = "Indexing sessions for search…";
            await RefreshCatalogAsync(ct).ConfigureAwait(false);

            lock (stateLock)
            {
                lastRevision = result.RemoteRevision;
                lastSyncedAt = DateTimeOffset.UtcNow;
                lastError = null;
                lastSyncSummary = $"downloaded={result.Downloaded}, deleted={result.Deleted}, skipped={result.Skipped}";
                state = "ready";
                isReady = true;
            }
        }
        finally
        {
            syncGate.Release();
        }
    }

    private async Task AuthenticateAsync(StoreSetup setup, CancellationToken ct)
    {
        var crypto = new RepositoryCrypto();
        AuthenticatedRepository auth;

        if (!string.IsNullOrWhiteSpace(options.KeyFile) && File.Exists(options.KeyFile))
        {
            var rawKey = ManifestAuthenticator.ReadMasterKeyFile(options.KeyFile);
            try { auth = ManifestAuthenticator.AuthenticateWithMasterKey(setup.Manifest, rawKey); }
            finally { CryptographicOperations.ZeroMemory(rawKey); }
        }
        else if (!string.IsNullOrWhiteSpace(options.PassphraseFile) && File.Exists(options.PassphraseFile))
        {
            var text = (await File.ReadAllTextAsync(options.PassphraseFile, Encoding.UTF8, ct).ConfigureAwait(false))
                .TrimEnd('\r', '\n');
            var chars = text.ToCharArray();
            try
            {
                auth = await ManifestAuthenticator.AuthenticateWithPassphraseAsync(setup.Manifest, chars, crypto, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(chars);
            }
        }
        else
        {
            throw new InvalidOperationException("Neither Web:KeyFile nor Web:PassphraseFile is configured or present.");
        }

        try
        {
            _ = await ManifestAuthenticator.AuthenticateIndexAsync(
                setup.Index, auth.Manifest.RepositoryId, auth.MasterKey, crypto, ct).ConfigureAwait(false);
            repositoryId = auth.Manifest.RepositoryId;
            masterKey = auth.MasterKey;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(auth.MasterKey);
            throw;
        }
    }

    private void SetError(string message)
    {
        Console.Error.WriteLine(message);
        lock (stateLock)
        {
            state = "error";
            lastError = message;
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (masterKey is not null)
        {
            CryptographicOperations.ZeroMemory(masterKey);
            masterKey = null;
        }
        syncGate.Dispose();
        triggerSignal.Dispose();
    }
}
