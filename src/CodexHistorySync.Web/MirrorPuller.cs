using System.Security.Cryptography;
using System.Text.Json;
using CodexHistorySync.Core.Annotations;
using CodexHistorySync.Core.Antigravity;
using CodexHistorySync.Core.Claude;
using CodexHistorySync.Core.Codex;
using CodexHistorySync.Core.Continue;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Grok;
using CodexHistorySync.Core.Hermes;
using CodexHistorySync.Core.Kimi;
using CodexHistorySync.Core.Mimo;
using CodexHistorySync.Core.Model;
using CodexHistorySync.Core.Providers;
using CodexHistorySync.Core.State;
using CodexHistorySync.Core.Sync;
using CodexHistorySync.Remote;

namespace CodexHistorySync.Web;

public sealed record MirrorPullResult(
    string RemoteRevision,
    int Downloaded,
    int Deleted,
    int Skipped,
    int TotalRemote);

/// <summary>
/// Streaming, constant-memory, pull-only repository mirror syncer.
/// Downloads, verifies, decrypts, and materializes one object at a time (never caching
/// all ciphertexts/plaintexts in RAM) and checkpoints state periodically so restarts resume.
/// </summary>
public sealed class MirrorPuller(
    string repositoryId,
    ReadOnlyMemory<byte> masterKey,
    MirrorWorkspace workspace,
    StoreEndpoint endpoint,
    Action<string>? onProgress = null)
{
    private const int IndexSchemaVersion = 1;
    private static readonly EnvelopeMetadata IndexMetadata =
        new(IndexSchemaVersion, new LogicalObjectId("__repository_index__"), ObjectKind.RepositoryIndex);

    private sealed record RemoteIndexEntry(
        LogicalObjectId Id,
        ObjectKind Kind,
        ContentHash PlaintextHash,
        bool Deleted,
        string OpaqueObjectId,
        string Version);

    public async Task<MirrorPullResult> PullAsync(CancellationToken ct)
    {
        var crypto = new RepositoryCrypto();
        using var provider = new HttpStorageProvider(new StoreClient(endpoint), masterKey);
        var stateStore = new LocalStateStore(workspace.AppDataDirectory);

        var snapshot = await provider.ReadSnapshotMetadataAsync(ct).ConfigureAwait(false);
        var entries = await ReadAuthenticatedIndexAsync(snapshot, crypto, ct).ConfigureAwait(false);

        Dictionary<LogicalObjectId, ObjectVersion> baseline;
        try
        {
            var saved = await stateStore.LoadAsync(repositoryId, ct).ConfigureAwait(false);
            baseline = saved.Objects.ToDictionary(v => v.Id);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            baseline = [];
        }

        var backups = new BackupStore(
            repositoryId,
            workspace.AppDataDirectory,
            workspace.Codex,
            grokPaths: workspace.Grok,
            claudePaths: workspace.Claude,
            continuePaths: workspace.Continue,
            annotationsDirectory: workspace.AnnotationStore.Directory,
            kimiPaths: workspace.Kimi,
            hermesPaths: workspace.Hermes,
            mimoPaths: workspace.Mimo,
            antigravityPaths: workspace.Antigravity);

        var writer = new CodexHistoryWriter(
            workspace.Codex,
            backups,
            NeverRunningDetector.Instance,
            grokPaths: workspace.Grok,
            claudePaths: workspace.Claude,
            continuePaths: workspace.Continue,
            annotationsDirectory: workspace.AnnotationStore.Directory,
            kimiPaths: workspace.Kimi,
            hermesPaths: workspace.Hermes,
            mimoPaths: workspace.Mimo,
            antigravityPaths: workspace.Antigravity);

        var toDownload = new List<RemoteIndexEntry>();
        var activeIds = new HashSet<LogicalObjectId>();
        foreach (var entry in entries)
        {
            if (entry.Deleted || entry.Kind == ObjectKind.HarnessSnapshot) continue;
            activeIds.Add(entry.Id);
            if (!baseline.TryGetValue(entry.Id, out var prev) ||
                prev.IsDeleted ||
                prev.Kind != entry.Kind ||
                !string.Equals(prev.PlaintextHash.Hex, entry.PlaintextHash.Hex, StringComparison.Ordinal))
            {
                toDownload.Add(entry);
            }
        }

        var downloaded = 0;
        var skipped = 0;
        var dirtySinceCheckpoint = 0;
        var totalPending = toDownload.Count;

        for (var i = 0; i < totalPending; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = toDownload[i];
            onProgress?.Invoke($"Pulling {i + 1} / {totalPending}…");

            try
            {
                await DownloadAndImportOneAsync(provider, snapshot, entry, crypto, writer, ct).ConfigureAwait(false);
                baseline[entry.Id] = new ObjectVersion(entry.Id, entry.Kind, entry.PlaintextHash, entry.Version, false);
                downloaded++;
                dirtySinceCheckpoint++;
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
            {
                // Skip unsupported/corrupt single object (e.g. Attachment or Muse) without aborting the entire mirror.
                Console.Error.WriteLine($"MirrorPuller skipped {entry.Kind} '{entry.Id.Value}': {ex.Message}");
                skipped++;
            }

            if (dirtySinceCheckpoint >= 25)
            {
                await SaveStateAsync(stateStore, baseline, ct).ConfigureAwait(false);
                dirtySinceCheckpoint = 0;
            }
        }

        // Handle deleted/tombstoned objects (remove from baseline; mirror files for removed sessions are rare).
        var deleted = 0;
        foreach (var id in baseline.Keys.Where(id => !activeIds.Contains(id)).ToArray())
        {
            baseline.Remove(id);
            deleted++;
            dirtySinceCheckpoint++;
        }

        if (dirtySinceCheckpoint > 0 || totalPending == 0)
            await SaveStateAsync(stateStore, baseline, ct).ConfigureAwait(false);

        return new MirrorPullResult(snapshot.Revision, downloaded, deleted, skipped, activeIds.Count);
    }

    private async Task DownloadAndImportOneAsync(
        HttpStorageProvider provider,
        RemoteSnapshot snapshot,
        RemoteIndexEntry entry,
        RepositoryCrypto crypto,
        CodexHistoryWriter writer,
        CancellationToken ct)
    {
        if (entry.Kind is not (
            ObjectKind.ActiveSession or
            ObjectKind.ArchivedSession or
            ObjectKind.GrokSession or
            ObjectKind.ClaudeSession or
            ObjectKind.ClaudeMemory or
            ObjectKind.ContinueSession or
            ObjectKind.KimiSession or
            ObjectKind.HermesSession or
            ObjectKind.MimoSession or
            ObjectKind.AntigravitySession or
            ObjectKind.SessionAnnotations))
        {
            throw new NotSupportedException($"Object kind {entry.Kind} is not materialized by the web reader.");
        }

        var ciphertext = await provider.ReadObjectAsync(snapshot, new LogicalObjectId(entry.OpaqueObjectId), ct)
            .ConfigureAwait(false);
        if (!string.Equals(Sha256Hex(ciphertext), entry.OpaqueObjectId, StringComparison.Ordinal))
            throw new InvalidDataException("Ciphertext hash mismatch.");

        byte[] plaintext;
        await using (var input = new MemoryStream(ciphertext, writable: false))
        await using (var output = new MemoryStream())
        {
            await crypto.DecryptAsync(input, output, masterKey,
                new EnvelopeMetadata(IndexSchemaVersion, entry.Id, entry.Kind), ct).ConfigureAwait(false);
            plaintext = output.ToArray();
        }

        if (!string.Equals(Sha256Hex(plaintext), entry.PlaintextHash.Hex, StringComparison.Ordinal))
            throw new InvalidDataException("Plaintext hash mismatch.");

        var destPath = ResolveDestinationPath(entry.Id, entry.Kind, plaintext);

        if (entry.Kind == ObjectKind.AntigravitySession)
        {
            // Plaintext SHA-256 is already verified against the authenticated index above.
            // Materialize directly to avoid duplicating large Antigravity packages in memory
            // and avoid cross-OS brain file re-hash mismatches on Linux.
            AntigravitySessionPackage.Materialize(workspace.Antigravity, plaintext);
            AntigravitySessionPackage.WriteAnchorSnapshot(destPath);
        }
        else if (entry.Kind == ObjectKind.GrokSession)
        {
            // Plaintext SHA-256 is already verified against the authenticated index above.
            // Materialize directly to avoid Windows/Linux Path.GetFullPath cwd re-hash mismatches.
            GrokSessionPackage.Materialize(GrokSessionPackage.Parse(plaintext), workspace.Grok);
        }
        else
        {
            var localObj = new LocalObject(entry.Id, entry.Kind, destPath, entry.PlaintextHash, plaintext.LongLength, DateTimeOffset.UtcNow);
            var opId = "web-" + Guid.NewGuid().ToString("N")[..12];

            await using var plainStream = new MemoryStream(plaintext, writable: false);
            await writer.ImportAsync(localObj, plainStream, opId, ct).ConfigureAwait(false);
        }

        if (plaintext.Length >= 8 * 1024 * 1024)
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
    }

    private string ResolveDestinationPath(LogicalObjectId id, ObjectKind kind, byte[] plaintext)
    {
        return kind switch
        {
            ObjectKind.ActiveSession => Path.Combine(workspace.Codex.Sessions, id.Value + ".jsonl"),
            ObjectKind.ArchivedSession => Path.Combine(workspace.Codex.ArchivedSessions, id.Value + ".jsonl"),
            ObjectKind.GrokSession => GrokSessionPackage.ChatHistoryPath(
                workspace.Grok.SessionDirectory(GrokSessionPackage.Parse(plaintext).Cwd, GrokSessionPackage.Parse(plaintext).SessionId)),
            ObjectKind.ClaudeSession => ResolveClaude(plaintext),
            ObjectKind.ClaudeMemory => ResolveClaudeMemory(id, plaintext),
            ObjectKind.ContinueSession => workspace.Continue.SessionFilePath(ContinueSessionPackage.Parse(plaintext).SessionId),
            ObjectKind.KimiSession => ResolveKimi(plaintext),
            ObjectKind.HermesSession => ResolveHermes(id, plaintext),
            ObjectKind.MimoSession => ResolveMimo(id, plaintext),
            ObjectKind.AntigravitySession => ResolveAntigravity(id, plaintext),
            ObjectKind.SessionAnnotations => ResolveAnnotation(id, plaintext),
            _ => throw new NotSupportedException($"Unsupported object kind: {kind}")
        };
    }

    private string ResolveClaude(byte[] plaintext)
    {
        var pkg = ClaudeSessionPackage.Parse(plaintext);
        return workspace.Claude.SessionFilePath(pkg.Project, pkg.SessionId);
    }

    private string ResolveClaudeMemory(LogicalObjectId id, byte[] plaintext)
    {
        var pkg = ClaudeMemoryPackage.Parse(plaintext, id.Value);
        return workspace.Claude.MemoryFilePath(pkg.Project, pkg.Name);
    }

    private string ResolveKimi(byte[] plaintext)
    {
        var pkg = KimiSessionPackage.Parse(plaintext);
        return KimiSessionPackage.StateFilePath(
            workspace.Kimi.SessionDirectory(pkg.WorkDirKey, KimiPaths.SessionIdPrefix + pkg.SessionId));
    }

    private string ResolveHermes(LogicalObjectId id, byte[] plaintext)
    {
        if (!HermesSessionPackage.TrySplitLogicalId(id.Value, out var profile, out var sid) ||
            !string.Equals(HermesSessionPackage.LogicalIdOf(plaintext), id.Value, StringComparison.Ordinal))
            throw new InvalidDataException("Hermes logical ID mismatch.");
        return workspace.Hermes.AnchorPath(profile, sid);
    }

    private string ResolveMimo(LogicalObjectId id, byte[] plaintext)
    {
        if (!MimoSessionPackage.TrySplitLogicalId(id.Value, out var sid) ||
            !string.Equals(MimoSessionPackage.LogicalIdOf(plaintext), id.Value, StringComparison.Ordinal))
            throw new InvalidDataException("MiMo logical ID mismatch.");
        return workspace.Mimo.AnchorPath(sid);
    }

    private string ResolveAntigravity(LogicalObjectId id, byte[] plaintext)
    {
        if (!AntigravitySessionPackage.TrySplitLogicalId(id.Value, out var sid) ||
            !string.Equals(AntigravitySessionPackage.LogicalIdOf(plaintext), id.Value, StringComparison.Ordinal))
            throw new InvalidDataException("Antigravity logical ID mismatch.");
        return workspace.Antigravity.AnchorPath(sid);
    }

    private string ResolveAnnotation(LogicalObjectId id, byte[] plaintext)
    {
        if (!SessionAnnotationPackage.TryReadPackage(plaintext, out var key, out _) ||
            !string.Equals(SessionAnnotationPackage.ToLogicalId(key), id.Value, StringComparison.Ordinal))
            throw new InvalidDataException("Annotation logical ID mismatch.");
        return SessionAnnotationPackage.DestinationPath(workspace.AnnotationStore.Directory, key);
    }

    private async Task<List<RemoteIndexEntry>> ReadAuthenticatedIndexAsync(
        RemoteSnapshot snapshot,
        RepositoryCrypto crypto,
        CancellationToken ct)
    {
        var indexBytes = snapshot.IndexCiphertext ?? throw new InvalidDataException("Remote snapshot is missing its encrypted index.");
        byte[] plaintext;
        await using (var input = new MemoryStream(indexBytes, writable: false))
        await using (var output = new MemoryStream())
        {
            await crypto.DecryptAsync(input, output, masterKey, IndexMetadata, ct).ConfigureAwait(false);
            plaintext = output.ToArray();
        }

        using var doc = JsonDocument.Parse(plaintext);
        var root = doc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != IndexSchemaVersion ||
            !string.Equals(root.GetProperty("repositoryId").GetString(), repositoryId, StringComparison.Ordinal))
            throw new InvalidDataException("Authenticated repository index identity mismatch.");

        var result = new List<RemoteIndexEntry>();
        foreach (var el in root.GetProperty("objects").EnumerateArray())
        {
            var id = new LogicalObjectId(el.GetProperty("id").GetString()!);
            var kind = (ObjectKind)el.GetProperty("kind").GetInt32();
            var hash = new ContentHash(el.GetProperty("plaintextHash").GetString()!);
            var deleted = el.GetProperty("deleted").GetBoolean();
            var opaque = el.GetProperty("opaqueObjectId").GetString()!;
            var version = el.GetProperty("version").GetString()!;
            result.Add(new RemoteIndexEntry(id, kind, hash, deleted, opaque, version));
        }

        return result;
    }

    private Task SaveStateAsync(
        LocalStateStore stateStore,
        Dictionary<LogicalObjectId, ObjectVersion> baseline,
        CancellationToken ct) =>
        stateStore.SaveAsync(new DeviceState(1, repositoryId, baseline.Values.ToArray()), ct);

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class NeverRunningDetector : ICodexProcessDetector
    {
        public static NeverRunningDetector Instance { get; } = new();
        public bool IsRunning() => false;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
