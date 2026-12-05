namespace CodexHistorySync.Core.Harness;

public enum HarnessTargetRoot
{
    WinHome = 0,
    WinLocalAppData = 1,
    WinRoamingAppData = 2,
    WslHome = 3
}

public sealed record HarnessFileEntry(
    string Harness,
    HarnessTargetRoot TargetRoot,
    string RelativePath,
    bool IsAuth,
    bool IsExecutable,
    bool PathNormalized,
    string ContentBase64,
    string Sha256,
    DateTimeOffset LastWriteTimeUtc);

public sealed record HarnessWindowsCredential(
    string Harness,
    string TargetName,
    string UserName,
    uint CredentialType,
    uint Persist,
    string BlobBase64);

public sealed record HarnessSnapshotPackage(
    int SchemaVersion,
    string SnapshotId,
    string? Label,
    DateTimeOffset CreatedAtUtc,
    string MachineName,
    string WindowsUser,
    string? WslDistro,
    string? WslUser,
    bool IncludeAuth,
    IReadOnlyList<string> Harnesses,
    IReadOnlyList<HarnessFileEntry> Files,
    IReadOnlyList<HarnessWindowsCredential> WindowsCredentials);

public sealed record HarnessSnapshotSummary(
    string ObjectId,
    string SnapshotId,
    string? Label,
    DateTimeOffset CreatedAtUtc,
    string MachineName,
    string WindowsUser,
    string? WslDistro,
    bool IncludeAuth,
    IReadOnlyList<string> Harnesses,
    int FileCount,
    int AuthFileCount,
    int CredentialCount,
    long PlaintextBytes);

public sealed record HarnessBackupOptions(
    string? Label = null,
    IReadOnlySet<string>? OnlyHarnesses = null,
    bool IncludeAuth = true);

public sealed record HarnessRestoreOptions(
    IReadOnlySet<string>? OnlyHarnesses = null,
    bool IncludeAuth = true,
    bool DryRun = false);

public sealed record HarnessRestoreItem(
    string Harness,
    string TargetPath,
    string Status,
    bool IsAuth);

public sealed record HarnessRestoreReport(
    string SnapshotId,
    bool DryRun,
    string? RollbackDirectory,
    int WrittenFiles,
    int UnchangedFiles,
    int SkippedFiles,
    int RestoredCredentials,
    int SkippedCredentials,
    IReadOnlyList<HarnessRestoreItem> Items);

public interface IWindowsCredentialStore
{
    HarnessWindowsCredential? ReadGeneric(string harness, string targetName);
    void WriteGeneric(HarnessWindowsCredential credential);
}

public sealed class NullWindowsCredentialStore : IWindowsCredentialStore
{
    public static readonly NullWindowsCredentialStore Instance = new();
    public HarnessWindowsCredential? ReadGeneric(string harness, string targetName) => null;
    public void WriteGeneric(HarnessWindowsCredential credential) { }
}
