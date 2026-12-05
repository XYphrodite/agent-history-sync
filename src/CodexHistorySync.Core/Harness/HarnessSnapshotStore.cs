using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Model;
using CodexHistorySync.Core.Providers;
using CodexHistorySync.Core.Sync;

namespace CodexHistorySync.Core.Harness;

/// <summary>
/// Publishes, lists, reads, and deletes encrypted <see cref="ObjectKind.HarnessSnapshot"/> objects
/// in the shared <see cref="IStorageProvider"/> repository without altering any session entries.
/// </summary>
public sealed class HarnessSnapshotStore
{
    public const string LogicalIdPrefix = "hs-";
    private const int IndexSchemaVersion = 1;
    private const string IndexObjectId = "__repository_index__";

    private static readonly EnvelopeMetadata IndexMetadata =
        new(IndexSchemaVersion, new LogicalObjectId(IndexObjectId), ObjectKind.RepositoryIndex);

    private static readonly Regex HashPattern =
        new("^[a-f0-9]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string repositoryId;
    private readonly ReadOnlyMemory<byte> masterKey;
    private readonly RepositoryCrypto crypto;
    private readonly IStorageProvider provider;
    private readonly string stagingRoot;
    private readonly string? lockStatePath;

    public HarnessSnapshotStore(
        string repositoryId,
        ReadOnlyMemory<byte> masterKey,
        RepositoryCrypto crypto,
        IStorageProvider provider,
        string stagingRoot,
        string? lockStatePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        if (masterKey.Length != RepositoryCrypto.MasterKeySize)
            throw new ArgumentException("Master key must be 32 bytes.", nameof(masterKey));
        this.repositoryId = repositoryId;
        this.masterKey = masterKey;
        this.crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.stagingRoot = Path.GetFullPath(stagingRoot ?? throw new ArgumentNullException(nameof(stagingRoot)));
        this.lockStatePath = string.IsNullOrWhiteSpace(lockStatePath) ? null : Path.GetFullPath(lockStatePath);
    }

    public static LogicalObjectId ToLogicalId(string snapshotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        return snapshotId.StartsWith(LogicalIdPrefix, StringComparison.Ordinal)
            ? new LogicalObjectId(snapshotId)
            : new LogicalObjectId(LogicalIdPrefix + snapshotId);
    }

    public async Task<HarnessSnapshotSummary> PublishAsync(HarnessSnapshotPackage package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        var logicalId = ToLogicalId(package.SnapshotId);
        var plaintext = CompressPackage(package);
        var plaintextHash = new ContentHash(Sha256Hex(plaintext));

        await using var repoLock = lockStatePath is not null
            ? await RepositorySyncLock.AcquireAsync(lockStatePath, ct).ConfigureAwait(false)
            : null;

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await provider.ReadSnapshotMetadataAsync(ct).ConfigureAwait(false);
            var existingEntries = await AuthenticateIndexAsync(snapshot, ct).ConfigureAwait(false);

            var opDir = Path.Combine(stagingRoot, "harness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(opDir);
            try
            {
                var blobPath = Path.Combine(opDir, "harness.chs");
                await using (var input = new MemoryStream(plaintext, writable: false))
                await using (var output = new FileStream(blobPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    await crypto.EncryptAsync(input, output, masterKey,
                        new EnvelopeMetadata(IndexSchemaVersion, logicalId, ObjectKind.HarnessSnapshot), ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }

                var ciphertextBytes = await File.ReadAllBytesAsync(blobPath, ct).ConfigureAwait(false);
                var opaqueId = Sha256Hex(ciphertextBytes);

                var entriesById = existingEntries.ToDictionary(e => e.Id);
                var oldOpaque = entriesById.TryGetValue(logicalId, out var prior) ? prior.OpaqueObjectId : null;

                var newEntry = new IndexEntry(
                    logicalId,
                    ObjectKind.HarnessSnapshot,
                    plaintextHash,
                    Deleted: false,
                    opaqueId,
                    "harness:" + package.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                entriesById[logicalId] = newEntry;

                var changes = new List<EncryptedObjectChange>
                {
                    new(new LogicalObjectId(opaqueId), blobPath, Delete: false)
                };

                if (oldOpaque is not null && !string.Equals(oldOpaque, opaqueId, StringComparison.Ordinal))
                {
                    var stillReferenced = entriesById.Values.Any(e => string.Equals(e.OpaqueObjectId, oldOpaque, StringComparison.Ordinal));
                    if (!stillReferenced)
                        changes.Add(new EncryptedObjectChange(new LogicalObjectId(oldOpaque), string.Empty, Delete: true));
                }

                var indexPath = await StageIndexAsync(entriesById.Values, opDir, ct).ConfigureAwait(false);
                var result = await provider.TryPublishAsync(new PublishRequest(
                    snapshot.Revision,
                    new EncryptedIndexChange(indexPath, Delete: false),
                    changes,
                    $"Harness snapshot {package.SnapshotId}"), ct).ConfigureAwait(false);

                if (result.Published)
                    return ToSummary(logicalId.Value, package, plaintext.LongLength);
            }
            finally
            {
                TryDeleteDirectory(opDir);
            }
        }

        throw new SyncConcurrencyException();
    }

    public async Task<IReadOnlyList<HarnessSnapshotSummary>> ListAsync(CancellationToken ct)
    {
        var snapshot = await provider.ReadSnapshotMetadataAsync(ct).ConfigureAwait(false);
        var entries = await AuthenticateIndexAsync(snapshot, ct).ConfigureAwait(false);
        var harnessEntries = entries
            .Where(e => e.Kind == ObjectKind.HarnessSnapshot && !e.Deleted)
            .ToArray();

        var summaries = new List<HarnessSnapshotSummary>(harnessEntries.Length);
        foreach (var entry in harnessEntries)
        {
            var (pkg, plaintextLen) = await ReadPackageEntryAsync(snapshot, entry, ct).ConfigureAwait(false);
            summaries.Add(ToSummary(entry.Id.Value, pkg, plaintextLen));
        }

        return summaries.OrderByDescending(s => s.CreatedAtUtc).ToArray();
    }

    public async Task<(HarnessSnapshotPackage Package, HarnessSnapshotSummary Summary)> ReadAsync(
        string? snapshotIdOrLatest, CancellationToken ct)
    {
        var snapshot = await provider.ReadSnapshotMetadataAsync(ct).ConfigureAwait(false);
        var entries = await AuthenticateIndexAsync(snapshot, ct).ConfigureAwait(false);
        var harnessEntries = entries
            .Where(e => e.Kind == ObjectKind.HarnessSnapshot && !e.Deleted)
            .ToArray();

        if (harnessEntries.Length == 0)
            throw new InvalidOperationException("No harness snapshots exist in the repository yet.");

        var loaded = new List<(IndexEntry Entry, HarnessSnapshotPackage Package, long PlaintextBytes)>(harnessEntries.Length);
        foreach (var entry in harnessEntries)
        {
            var (pkg, len) = await ReadPackageEntryAsync(snapshot, entry, ct).ConfigureAwait(false);
            loaded.Add((entry, pkg, len));
        }

        if (string.IsNullOrWhiteSpace(snapshotIdOrLatest) ||
            snapshotIdOrLatest.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            var latest = loaded.OrderByDescending(x => x.Package.CreatedAtUtc).First();
            return (latest.Package, ToSummary(latest.Entry.Id.Value, latest.Package, latest.PlaintextBytes));
        }

        var query = snapshotIdOrLatest.Trim();
        var exact = loaded.FirstOrDefault(x =>
            x.Package.SnapshotId.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            x.Entry.Id.Value.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (exact.Package is not null)
            return (exact.Package, ToSummary(exact.Entry.Id.Value, exact.Package, exact.PlaintextBytes));

        var prefixMatches = loaded.Where(x =>
            x.Package.SnapshotId.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            x.Entry.Id.Value.StartsWith(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (prefixMatches.Length == 1)
            return (prefixMatches[0].Package, ToSummary(prefixMatches[0].Entry.Id.Value, prefixMatches[0].Package, prefixMatches[0].PlaintextBytes));

        if (prefixMatches.Length > 1)
            throw new InvalidOperationException($"Snapshot prefix '{query}' is ambiguous ({prefixMatches.Length} matches).");

        throw new InvalidOperationException($"Harness snapshot '{query}' was not found.");
    }

    public async Task<string> DeleteAsync(string snapshotId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);

        await using var repoLock = lockStatePath is not null
            ? await RepositorySyncLock.AcquireAsync(lockStatePath, ct).ConfigureAwait(false)
            : null;

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await provider.ReadSnapshotMetadataAsync(ct).ConfigureAwait(false);
            var existingEntries = await AuthenticateIndexAsync(snapshot, ct).ConfigureAwait(false);
            var harnessEntries = existingEntries
                .Where(e => e.Kind == ObjectKind.HarnessSnapshot && !e.Deleted)
                .ToArray();

            var query = snapshotId.Trim();
            var targetId = ToLogicalId(query);
            var match = harnessEntries.FirstOrDefault(e =>
                e.Id.Value.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                e.Id.Value.Equals(targetId.Value, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                var prefixMatches = harnessEntries.Where(e =>
                    e.Id.Value.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                    e.Id.Value.StartsWith(targetId.Value, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (prefixMatches.Length == 1) match = prefixMatches[0];
                else if (prefixMatches.Length > 1)
                    throw new InvalidOperationException($"Snapshot prefix '{query}' is ambiguous ({prefixMatches.Length} matches).");
                else
                    throw new InvalidOperationException($"Harness snapshot '{query}' was not found.");
            }

            var remaining = existingEntries.Where(e => e.Id != match.Id).ToList();
            var changes = new List<EncryptedObjectChange>();
            var stillReferenced = remaining.Any(e => string.Equals(e.OpaqueObjectId, match.OpaqueObjectId, StringComparison.Ordinal));
            if (!stillReferenced)
                changes.Add(new EncryptedObjectChange(new LogicalObjectId(match.OpaqueObjectId), string.Empty, Delete: true));

            var opDir = Path.Combine(stagingRoot, "harness-del-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(opDir);
            try
            {
                var indexPath = await StageIndexAsync(remaining, opDir, ct).ConfigureAwait(false);
                var result = await provider.TryPublishAsync(new PublishRequest(
                    snapshot.Revision,
                    new EncryptedIndexChange(indexPath, Delete: false),
                    changes,
                    $"Delete harness snapshot {match.Id.Value}"), ct).ConfigureAwait(false);
                if (result.Published) return match.Id.Value;
            }
            finally
            {
                TryDeleteDirectory(opDir);
            }
        }

        throw new SyncConcurrencyException();
    }

    private async Task<(HarnessSnapshotPackage Package, long PlaintextBytes)> ReadPackageEntryAsync(
        RemoteSnapshot snapshot, IndexEntry entry, CancellationToken ct)
    {
        var ciphertext = await provider.ReadObjectAsync(snapshot, new LogicalObjectId(entry.OpaqueObjectId), ct).ConfigureAwait(false);
        if (!string.Equals(Sha256Hex(ciphertext), entry.OpaqueObjectId, StringComparison.Ordinal))
            throw new InvalidDataException($"Encrypted harness snapshot '{entry.Id.Value}' ciphertext hash mismatch.");

        byte[] plaintext;
        await using (var input = new MemoryStream(ciphertext, writable: false))
        await using (var output = new MemoryStream())
        {
            await crypto.DecryptAsync(input, output, masterKey,
                new EnvelopeMetadata(IndexSchemaVersion, entry.Id, ObjectKind.HarnessSnapshot), ct).ConfigureAwait(false);
            plaintext = output.ToArray();
        }

        if (!string.Equals(Sha256Hex(plaintext), entry.PlaintextHash.Hex, StringComparison.Ordinal))
            throw new InvalidDataException($"Harness snapshot '{entry.Id.Value}' plaintext hash mismatch.");

        var package = DecompressPackage(plaintext);
        return (package, plaintext.LongLength);
    }

    private async Task<IReadOnlyList<IndexEntry>> AuthenticateIndexAsync(RemoteSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.IndexCiphertext is null)
        {
            if (snapshot.EffectiveObjectReferences.Count != 0)
                throw new InvalidDataException("Remote ciphertext exists without an authenticated repository index.");
            return [];
        }

        byte[] plaintext;
        await using (var input = new MemoryStream(snapshot.IndexCiphertext, writable: false))
        await using (var output = new MemoryStream())
        {
            await crypto.DecryptAsync(input, output, masterKey, IndexMetadata, ct).ConfigureAwait(false);
            plaintext = output.ToArray();
        }

        return ParseIndex(plaintext);
    }

    private IReadOnlyList<IndexEntry> ParseIndex(byte[] plaintext)
    {
        using var document = JsonDocument.Parse(plaintext);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.GetProperty("schemaVersion").GetInt32() != IndexSchemaVersion)
            throw new InvalidDataException("Repository index schema is unsupported.");
        if (!string.Equals(root.GetProperty("repositoryId").GetString(), repositoryId, StringComparison.Ordinal))
            throw new InvalidDataException("Repository index belongs to a different repository.");

        var result = new List<IndexEntry>();
        foreach (var value in root.GetProperty("objects").EnumerateArray())
        {
            var idText = value.GetProperty("id").GetString() ?? throw new InvalidDataException("Missing object id.");
            var hash = value.GetProperty("plaintextHash").GetString() ?? throw new InvalidDataException("Missing hash.");
            var opaque = value.GetProperty("opaqueObjectId").GetString() ?? throw new InvalidDataException("Missing opaque id.");
            var version = value.GetProperty("version").GetString() ?? throw new InvalidDataException("Missing version.");
            var rawKind = value.GetProperty("kind").GetInt32();
            if (!Enum.IsDefined(typeof(ObjectKind), rawKind))
                throw new InvalidDataException($"Unknown object kind {rawKind}.");
            if (!HashPattern.IsMatch(hash) || !HashPattern.IsMatch(opaque))
                throw new InvalidDataException("Invalid hash in repository index.");

            result.Add(new IndexEntry(
                new LogicalObjectId(idText),
                (ObjectKind)rawKind,
                new ContentHash(hash),
                value.GetProperty("deleted").GetBoolean(),
                opaque,
                version));
        }

        return result;
    }

    private async Task<string> StageIndexAsync(IEnumerable<IndexEntry> entries, string directory, CancellationToken ct)
    {
        await using var json = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(json))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", IndexSchemaVersion);
            writer.WriteString("repositoryId", repositoryId);
            writer.WriteStartArray("objects");
            foreach (var entry in entries.OrderBy(item => item.Id.Value, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", entry.Id.Value);
                writer.WriteNumber("kind", (int)entry.Kind);
                writer.WriteString("plaintextHash", entry.PlaintextHash.Hex);
                writer.WriteBoolean("deleted", entry.Deleted);
                writer.WriteString("opaqueObjectId", entry.OpaqueObjectId);
                writer.WriteString("version", entry.Version);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        json.Position = 0;
        var path = Path.Combine(directory, "repository.chs");
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await crypto.EncryptAsync(json, destination, masterKey, IndexMetadata, ct).ConfigureAwait(false);
        await destination.FlushAsync(ct).ConfigureAwait(false);
        return path;
    }

    internal static byte[] CompressPackage(HarnessSnapshotPackage package)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(package, JsonOptions);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(json, 0, json.Length);
        return ms.ToArray();
    }

    internal static HarnessSnapshotPackage DecompressPackage(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        var pkg = JsonSerializer.Deserialize<HarnessSnapshotPackage>(output.ToArray(), JsonOptions)
            ?? throw new InvalidDataException("Harness snapshot JSON is empty.");
        if (pkg.SchemaVersion != HarnessCollector.CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported harness snapshot schema version {pkg.SchemaVersion}.");
        return pkg;
    }

    private static HarnessSnapshotSummary ToSummary(string objectId, HarnessSnapshotPackage pkg, long plaintextBytes) =>
        new(
            objectId,
            pkg.SnapshotId,
            pkg.Label,
            pkg.CreatedAtUtc,
            pkg.MachineName,
            pkg.WindowsUser,
            pkg.WslDistro,
            pkg.IncludeAuth,
            pkg.Harnesses,
            pkg.Files.Count,
            pkg.Files.Count(f => f.IsAuth),
            pkg.WindowsCredentials.Count,
            plaintextBytes);

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record IndexEntry(
        LogicalObjectId Id,
        ObjectKind Kind,
        ContentHash PlaintextHash,
        bool Deleted,
        string OpaqueObjectId,
        string Version);
}
