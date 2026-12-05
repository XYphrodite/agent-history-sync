using System.Security.Cryptography;
using System.Text;
using CodexHistorySync.Core.Codex;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Harness;
using CodexHistorySync.Core.Model;
using CodexHistorySync.Core.Providers;
using CodexHistorySync.Core.State;
using CodexHistorySync.Core.Sync;
using Xunit;

namespace CodexHistorySync.Core.Tests.Harness;

public sealed class HarnessSnapshotTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "agent-sync-harness-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void PathNormalizer_RoundTripsAcrossDifferentUsersAndPreservesBinary()
    {
        var input = """
            {
              "command": "\"C:\\Users\\local\\AppData\\Local\\Programs\\Python\\python.exe\" \"C:\\Users\\local\\.config\\agent-sound\\agy-hook.py\"",
              "plain": "C:\Users\local\.claude\hooks\guard.js",
              "slash": "C:/Users/local/.gemini/config",
              "wslMount": "/mnt/c/Users/local/.config/agent-sound/play.py",
              "wsl": "/home/local/.hermes/plugins/sound-notify"
            }
            """;
        var raw = Encoding.UTF8.GetBytes(input);

        var (normalized, changed) = HarnessPathNormalizer.Normalize(
            ".gemini/config/hooks.json", raw, @"C:\Users\local", "/home/local");

        Assert.True(changed);
        var normText = Encoding.UTF8.GetString(normalized);
        Assert.DoesNotContain(@"C:\Users\local", normText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/local", normText, StringComparison.Ordinal);
        Assert.Contains(HarnessPathNormalizer.WinHomeJsonToken, normText, StringComparison.Ordinal);
        Assert.Contains(HarnessPathNormalizer.WslHomeToken, normText, StringComparison.Ordinal);

        var expanded = HarnessPathNormalizer.Expand(normalized, changed, @"C:\Users\Gamer", "/home/gamer");
        var expandedText = Encoding.UTF8.GetString(expanded);
        Assert.Contains(@"C:\\Users\\Gamer\\AppData", expandedText, StringComparison.Ordinal);
        Assert.Contains(@"C:\Users\Gamer\.claude\hooks\guard.js", expandedText, StringComparison.Ordinal);
        Assert.Contains("C:/Users/Gamer/.gemini/config", expandedText, StringComparison.Ordinal);
        Assert.Contains("/mnt/c/Users/Gamer/.config/agent-sound/play.py", expandedText, StringComparison.Ordinal);
        Assert.Contains("/home/gamer/.hermes/plugins/sound-notify", expandedText, StringComparison.Ordinal);

        // Binary payloads are never mutated.
        var binary = new byte[] { 0x00, 0x01, 0x02, 0xFF };
        var (binOut, binChanged) = HarnessPathNormalizer.Normalize("file.json", binary, @"C:\Users\local", "/home/local");
        Assert.False(binChanged);
        Assert.Equal(binary, binOut);
    }

    [Fact]
    public void Collector_CapturesRestoresNormalizesAndCreatesRollback()
    {
        var srcWin = Path.Combine(root, "src", "win_home");
        var srcLocal = Path.Combine(root, "src", "local_app");
        var srcWsl = Path.Combine(root, "src", "wsl_home");

        WriteFile(srcWin, ".gemini/config/hooks.json",
            $$"""{"cmd":"{{srcWin.Replace(@"\", @"\\", StringComparison.Ordinal)}}\\.config\\agent-sound\\agy-hook.py"}""");
        WriteFile(srcWin, ".claude/settings.json", """{"effortLevel":"xhigh"}""");
        WriteFile(srcWin, ".claude/.credentials.json", """{"token":"secret-claude"}""");
        WriteFile(srcWin, ".codex/config.toml", "model = \"gpt-6\"");
        WriteFile(srcWin, ".codex/auth.json", """{"token":"secret-codex"}""");
        WriteFile(srcWin, ".grok/auth.json", """{"token":"secret-grok"}""");
        WriteFile(srcWin, ".config/agent-sound/config.json", """{"sound":"Windows Message Nudge.wav"}""");
        // Should be excluded
        WriteFile(srcWin, ".claude/hooks/ignore.log", "log noise");
        WriteFile(srcWsl, ".hermes/config.yaml", "display:\n  bell_on_complete: true\n");
        WriteFile(srcWsl, ".hermes/.env", "API_KEY=secret-hermes\n");
        WriteFile(srcWsl, ".hermes/plugins/sound-notify/__init__.py", "HOME = '/home/local/.hermes'\n");
        WriteFile(srcWsl, ".hermes/plugins/sound-notify/__pycache__/bad.pyc", "bytecode");

        var srcCreds = new InMemoryCredentialStore();
        srcCreds.WriteGeneric(new HarnessWindowsCredential(
            "agy", "gemini:antigravity", "antigravity", 1, 2,
            Convert.ToBase64String(Encoding.UTF8.GetBytes("oauth-blob-secret"))));

        var collector = new HarnessCollector(
            winHome: srcWin,
            localAppData: srcLocal,
            roamingAppData: Path.Combine(root, "src", "roaming"),
            wslUncHome: srcWsl,
            wslDistro: "Ubuntu",
            wslUser: "local",
            credentialStore: srcCreds);

        var pkg = collector.Capture(new HarnessBackupOptions(Label: "test", IncludeAuth: true));

        Assert.Contains("agy", pkg.Harnesses);
        Assert.Contains("hermes", pkg.Harnesses);
        Assert.Contains("claude", pkg.Harnesses);
        Assert.Contains("codex", pkg.Harnesses);
        Assert.Contains("grok", pkg.Harnesses);
        Assert.Contains("agent-sound", pkg.Harnesses);
        Assert.Single(pkg.WindowsCredentials);
        Assert.DoesNotContain(pkg.Files, f => f.RelativePath.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pkg.Files, f => f.RelativePath.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase));

        // Capture with --no-auth excludes auth files and credentials.
        var noAuthPkg = collector.Capture(new HarnessBackupOptions(IncludeAuth: false));
        Assert.Empty(noAuthPkg.WindowsCredentials);
        Assert.DoesNotContain(noAuthPkg.Files, f => f.IsAuth);

        // Restore onto a different machine/user with a pre-existing file to verify rollback.
        var dstWin = Path.Combine(root, "dst", "win_home");
        var dstLocal = Path.Combine(root, "dst", "local_app");
        var dstWsl = Path.Combine(root, "dst", "wsl_home");
        WriteFile(dstWin, ".codex/config.toml", "model = \"old-model\"");

        var dstCreds = new InMemoryCredentialStore();
        var dstCollector = new HarnessCollector(
            winHome: dstWin,
            localAppData: dstLocal,
            roamingAppData: Path.Combine(root, "dst", "roaming"),
            wslUncHome: dstWsl,
            wslDistro: "Ubuntu",
            wslUser: "gamer",
            credentialStore: dstCreds);

        // Dry-run makes no changes.
        var dry = dstCollector.Restore(pkg, new HarnessRestoreOptions(DryRun: true));
        Assert.True(dry.DryRun);
        Assert.True(dry.WrittenFiles > 0);
        Assert.Equal("model = \"old-model\"", File.ReadAllText(Path.Combine(dstWin, ".codex", "config.toml")));
        Assert.Null(dstCreds.ReadGeneric("agy", "gemini:antigravity"));

        // Actual restore writes all files, expands paths, restores credential, and saves rollback.
        var report = dstCollector.Restore(pkg, new HarnessRestoreOptions(IncludeAuth: true, DryRun: false));
        Assert.False(report.DryRun);
        Assert.Equal(pkg.Files.Count, report.WrittenFiles);
        Assert.Equal(1, report.RestoredCredentials);
        Assert.NotNull(report.RollbackDirectory);
        Assert.Equal("model = \"old-model\"", File.ReadAllText(Path.Combine(report.RollbackDirectory!, "WinHome", ".codex", "config.toml")));
        Assert.Equal("model = \"gpt-6\"", File.ReadAllText(Path.Combine(dstWin, ".codex", "config.toml")));
        Assert.Contains(dstWin.Replace(@"\", @"\\", StringComparison.Ordinal),
            File.ReadAllText(Path.Combine(dstWin, ".gemini", "config", "hooks.json")), StringComparison.Ordinal);
        Assert.Contains("/home/gamer/.hermes",
            File.ReadAllText(Path.Combine(dstWsl, ".hermes", "plugins", "sound-notify", "__init__.py")), StringComparison.Ordinal);

        var restoredCred = dstCreds.ReadGeneric("agy", "gemini:antigravity");
        Assert.NotNull(restoredCred);
        Assert.Equal("oauth-blob-secret", Encoding.UTF8.GetString(Convert.FromBase64String(restoredCred!.BlobBase64)));

        // Second restore reports everything unchanged.
        var second = dstCollector.Restore(pkg, new HarnessRestoreOptions(IncludeAuth: true));
        Assert.Equal(0, second.WrittenFiles);
        Assert.Equal(pkg.Files.Count, second.UnchangedFiles);
    }

    [Fact]
    public async Task SnapshotStore_RoundTripsAndSurvivesSessionSync()
    {
        var provider = new InMemoryStorageProvider();
        var crypto = new RepositoryCrypto();
        var key = RandomNumberGenerator.GetBytes(RepositoryCrypto.MasterKeySize);
        const string repoId = "repo-harness-test";
        var staging = Path.Combine(root, "staging");

        var store = new HarnessSnapshotStore(repoId, key, crypto, provider, staging);

        var srcWin = Path.Combine(root, "store_src");
        WriteFile(srcWin, ".codex/config.toml", "model = \"gpt-6\"");
        var collector = new HarnessCollector(winHome: srcWin, localAppData: Path.Combine(root, "la"), roamingAppData: Path.Combine(root, "ra"));
        var pkg = collector.Capture(new HarnessBackupOptions(Label: "main-pc"));

        var summary = await store.PublishAsync(pkg, CancellationToken.None);
        Assert.Equal(pkg.SnapshotId, summary.SnapshotId);

        var list = await store.ListAsync(CancellationToken.None);
        Assert.Single(list);
        Assert.Equal(pkg.SnapshotId, list[0].SnapshotId);

        var (readPkg, _) = await store.ReadAsync("latest", CancellationToken.None);
        Assert.Equal(pkg.Files.Count, readPkg.Files.Count);

        // Run a regular SyncEngine bidirectional sync and verify HarnessSnapshot is preserved untouched.
        var codexHome = Path.Combine(root, "codex_home");
        Directory.CreateDirectory(Path.Combine(codexHome, "sessions"));
        Directory.CreateDirectory(Path.Combine(codexHome, "archived_sessions"));
        var codexPaths = CodexPaths.ResolveLayout(codexHome);
        var stateAppData = Path.Combine(root, "state_appdata");
        var stateStore = new LocalStateStore(stateAppData);
        var backupStore = new BackupStore(repoId, stateAppData, codexPaths);
        var conflictStore = new ConflictStore(repoId, stateAppData, codexPaths);
        var writer = new CodexHistoryWriter(codexPaths, backupStore, new IdleProcessDetector());

        await using (var engine = new SyncEngine(
            repoId, "dev-1", codexPaths, key, new SessionScanner(), crypto, stateStore, writer, conflictStore,
            provider, Path.Combine(root, "sync_staging")))
        {
            var preview = await engine.PreviewAsync(SyncMode.Bidirectional, CancellationToken.None);
            Assert.Equal(0, preview.PendingChanges);
            Assert.Equal(0, preview.RemoteObjects);

            var syncResult = await engine.SynchronizeAsync(SyncMode.Bidirectional, CancellationToken.None);
            Assert.Equal(0, syncResult.Downloaded);
            Assert.Equal(0, syncResult.Uploaded);
            Assert.Equal(0, syncResult.Deleted);
        }

        // Harness snapshot is still present and readable after session sync.
        var listAfterSync = await store.ListAsync(CancellationToken.None);
        Assert.Single(listAfterSync);
        Assert.Equal(pkg.SnapshotId, listAfterSync[0].SnapshotId);

        // Delete removes it cleanly.
        var deletedId = await store.DeleteAsync(pkg.SnapshotId, CancellationToken.None);
        Assert.Equal("hs-" + pkg.SnapshotId, deletedId);
        Assert.Empty(await store.ListAsync(CancellationToken.None));
    }

    private static void WriteFile(string baseDir, string relPath, string content)
    {
        var full = Path.Combine(baseDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    private sealed class InMemoryCredentialStore : IWindowsCredentialStore
    {
        private readonly Dictionary<string, HarnessWindowsCredential> creds = new(StringComparer.OrdinalIgnoreCase);
        public HarnessWindowsCredential? ReadGeneric(string harness, string targetName) =>
            creds.TryGetValue(targetName, out var c) ? c : null;
        public void WriteGeneric(HarnessWindowsCredential credential) =>
            creds[credential.TargetName] = credential;
    }

    private sealed class IdleProcessDetector : ICodexProcessDetector
    {
        public bool IsRunning() => false;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class InMemoryStorageProvider : IStorageProvider
    {
        private string revision = string.Empty;
        private byte[]? index;
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public Task<RemoteSnapshot> ReadSnapshotAsync(CancellationToken ct) =>
            Task.FromResult(new RemoteSnapshot(
                revision,
                index?.ToArray(),
                objects.Select(p => new EncryptedRemoteObject(new LogicalObjectId(p.Key), p.Value.ToArray())).ToArray()));

        public Task<PublishResult> TryPublishAsync(PublishRequest request, CancellationToken ct)
        {
            if (!string.Equals(request.ExpectedRevision, revision, StringComparison.Ordinal))
                return Task.FromResult(new PublishResult(false, revision));

            foreach (var change in request.Changes)
            {
                if (change.Delete) objects.Remove(change.ObjectId.Value);
                else objects[change.ObjectId.Value] = File.ReadAllBytes(change.CiphertextPath);
            }

            if (request.Index is not null)
                index = request.Index.Delete ? null : File.ReadAllBytes(request.Index.CiphertextPath);

            revision = Guid.NewGuid().ToString("N");
            return Task.FromResult(new PublishResult(true, revision));
        }
    }
}
