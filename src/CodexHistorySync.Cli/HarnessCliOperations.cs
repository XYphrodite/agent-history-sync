using System.Security.Cryptography;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Harness;
using CodexHistorySync.Core.Providers;
using CodexHistorySync.Core.State;
using CodexHistorySync.Core.Sync;
using CodexHistorySync.Git;
using CodexHistorySync.Remote;

namespace CodexHistorySync.Cli;

public interface IHarnessCliOperations
{
    Task<HarnessSnapshotSummary> BackupAsync(HarnessBackupOptions options, CancellationToken ct);
    Task<IReadOnlyList<HarnessSnapshotSummary>> ListAsync(CancellationToken ct);
    Task<(HarnessSnapshotPackage Package, HarnessSnapshotSummary Summary)> InspectAsync(string? snapshotId, CancellationToken ct);
    Task<HarnessRestoreReport> RestoreAsync(string? snapshotId, HarnessRestoreOptions options, CancellationToken ct);
    Task<string> DeleteAsync(string snapshotId, CancellationToken ct);
}

public sealed class DefaultHarnessCliOperations : IHarnessCliOperations
{
    private readonly ICliLocalRepository local;
    private readonly string localAppData;
    private readonly RepositoryCrypto crypto;
    private readonly IWindowsCredentialStore credentialStore;

    public DefaultHarnessCliOperations(
        ICliLocalRepository local,
        string localAppData,
        RepositoryCrypto crypto,
        IWindowsCredentialStore? credentialStore = null)
    {
        this.local = local ?? throw new ArgumentNullException(nameof(local));
        this.localAppData = Path.GetFullPath(localAppData ?? throw new ArgumentNullException(nameof(localAppData)));
        this.crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        this.credentialStore = credentialStore ?? NullWindowsCredentialStore.Instance;
    }

    public Task<HarnessSnapshotSummary> BackupAsync(HarnessBackupOptions options, CancellationToken ct) =>
        WithStoreAsync(lockRepository: true, async (store, _, token) =>
        {
            var collector = new HarnessCollector(localAppData: localAppData, credentialStore: credentialStore);
            var package = collector.Capture(options);
            return await store.PublishAsync(package, token).ConfigureAwait(false);
        }, ct);

    public Task<IReadOnlyList<HarnessSnapshotSummary>> ListAsync(CancellationToken ct) =>
        WithStoreAsync(lockRepository: false, (store, _, token) => store.ListAsync(token), ct);

    public Task<(HarnessSnapshotPackage Package, HarnessSnapshotSummary Summary)> InspectAsync(string? snapshotId, CancellationToken ct) =>
        WithStoreAsync(lockRepository: false, (store, _, token) => store.ReadAsync(snapshotId, token), ct);

    public Task<HarnessRestoreReport> RestoreAsync(string? snapshotId, HarnessRestoreOptions options, CancellationToken ct) =>
        WithStoreAsync(lockRepository: false, async (store, _, token) =>
        {
            var (package, _) = await store.ReadAsync(snapshotId, token).ConfigureAwait(false);
            var collector = new HarnessCollector(localAppData: localAppData, credentialStore: credentialStore);
            var rollbackBase = Path.Combine(localAppData, "CodexHistorySync", "harness-rollback");
            return collector.Restore(package, options, rollbackBase);
        }, ct);

    public Task<string> DeleteAsync(string snapshotId, CancellationToken ct) =>
        WithStoreAsync(lockRepository: true, (store, _, token) => store.DeleteAsync(snapshotId, token), ct);

    private async Task<T> WithStoreAsync<T>(
        bool lockRepository,
        Func<HarnessSnapshotStore, CliLocalConfiguration, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        CliLocalConfiguration configuration;
        try
        {
            configuration = await local.LoadConfigurationAsync(ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            throw new CliNotJoinedException();
        }

        var key = await local.LoadKeyAsync(configuration.RepositoryId, ct).ConfigureAwait(false);
        if (key is null || key.Length != RepositoryCrypto.MasterKeySize)
            throw new CliGateException("The repository key is unavailable.");

        try
        {
            IStorageProvider provider = StoreEndpoint.IsServerUrl(configuration.RemoteUrl)
                ? new HttpStorageProvider(new StoreClient(new StoreEndpoint(configuration.RemoteUrl)), key)
                : new GitStorageProvider(
                    configuration.RepositoryId,
                    configuration.RemoteUrl,
                    GitRemoteKind.GitHub,
                    Path.Combine(localAppData, "CodexHistorySync", "repositories"),
                    commandTimeout: TimeSpan.FromMinutes(10));

            using var providerOwner = provider as IDisposable;
            var staging = Path.Combine(localAppData, "CodexHistorySync", "repositories", configuration.RepositoryId, "staging");
            var lockStatePath = lockRepository ? new LocalStateStore(localAppData).GetStatePath(configuration.RepositoryId) : null;
            var store = new HarnessSnapshotStore(configuration.RepositoryId, key, crypto, provider, staging, lockStatePath);
            return await action(store, configuration, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
