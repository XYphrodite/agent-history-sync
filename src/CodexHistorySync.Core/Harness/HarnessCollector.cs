using System.Globalization;
using System.Security.Cryptography;
using CodexHistorySync.Core.Hermes;

namespace CodexHistorySync.Core.Harness;

/// <summary>
/// Captures and restores local AI harness configurations, hooks, plugins, skills, scripts, and
/// authentication credentials across Windows and WSL.
/// </summary>
public sealed class HarnessCollector
{
    public const int CurrentSchemaVersion = 1;
    public const long MaxSingleFileBytes = 2L * 1024 * 1024;
    public const long MaxTotalPlaintextBytes = 32L * 1024 * 1024;

    public static readonly IReadOnlyList<string> KnownHarnesses =
    [
        "agy", "hermes", "claude", "codex", "grok", "kimi",
        "mimo", "kilo", "opencode", "continue", "agent-sound", "terminalv"
    ];

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "__pycache__", ".venv", "venv", "bin", "obj",
        "cache", "logs", "log", "tmp", ".tmp", "temp", "crashes", "downloads",
        "telemetry", "updates", "sessions", "archived_sessions", "projects",
        "brain", "conversations", "file-history", "shell-snapshots", "tool-output",
        "image-upload-cache", "audio_cache", "image_cache", "worktrees", "backups",
        "hermes-agent", "tools", "node", "installs", "webview2-auth", "snapshot",
        "storage", "repos", "daemon", "presence", "builtin", "sandbox", "updater"
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite-wal", ".sqlite-shm",
        ".lock", ".log", ".pyc", ".pyo", ".exe", ".dll", ".pdb", ".so", ".dylib",
        ".old", ".bak", ".tmp", ".zip", ".tar", ".gz", ".7z", ".png", ".jpg", ".jpeg", ".webp", ".mp4"
    };

    private readonly string winHome;
    private readonly string localAppData;
    private readonly string roamingAppData;
    private readonly string? explicitWslUncHome;
    private readonly string? explicitWslDistro;
    private readonly string? explicitWslUser;
    private readonly IWindowsCredentialStore credentialStore;

    public HarnessCollector(
        string? winHome = null,
        string? localAppData = null,
        string? roamingAppData = null,
        string? wslUncHome = null,
        string? wslDistro = null,
        string? wslUser = null,
        IWindowsCredentialStore? credentialStore = null)
    {
        this.winHome = Path.GetFullPath(winHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        this.localAppData = Path.GetFullPath(localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        this.roamingAppData = Path.GetFullPath(roamingAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        explicitWslUncHome = string.IsNullOrWhiteSpace(wslUncHome) ? null : wslUncHome;
        explicitWslDistro = string.IsNullOrWhiteSpace(wslDistro) ? null : wslDistro;
        explicitWslUser = string.IsNullOrWhiteSpace(wslUser) ? null : wslUser;
        this.credentialStore = credentialStore ?? NullWindowsCredentialStore.Instance;
    }

    public HarnessSnapshotPackage Capture(HarnessBackupOptions? options = null, DateTimeOffset? now = null)
    {
        options ??= new HarnessBackupOptions();
        var stamp = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var machine = SanitizeIdSegment(Environment.MachineName);
        var labelPart = string.IsNullOrWhiteSpace(options.Label) ? string.Empty : "-" + SanitizeIdSegment(options.Label);
        var snapshotId = $"{stamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{machine}{labelPart}";

        var (wslUncHome, wslDistro, wslUser) = ResolveWslHome();
        var wslLinuxHome = string.IsNullOrWhiteSpace(wslUser) ? null : (wslUser == "root" ? "/root" : $"/home/{wslUser}");

        var files = new List<HarnessFileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        bool IncludeHarness(string harness) =>
            options.OnlyHarnesses is null || options.OnlyHarnesses.Count == 0 || options.OnlyHarnesses.Contains(harness);

        void TryAddFile(string harness, HarnessTargetRoot rootKind, string rootPath, string relativePath, bool isAuth, bool isExecutable = false)
        {
            if (!IncludeHarness(harness)) return;
            if (isAuth && !options.IncludeAuth) return;

            var normalizedRel = NormalizeRelativePath(relativePath);
            var fullPath = Path.Combine(rootPath, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath)) return;

            var dedupeKey = $"{rootKind}:{normalizedRel}";
            if (!seen.Add(dedupeKey)) return;

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length > MaxSingleFileBytes) return;
                if (totalBytes + info.Length > MaxTotalPlaintextBytes) return;

                var rawBytes = File.ReadAllBytes(fullPath);
                var (storedBytes, normalized) = HarnessPathNormalizer.Normalize(normalizedRel, rawBytes, winHome, wslLinuxHome);
                if (totalBytes + storedBytes.Length > MaxTotalPlaintextBytes) return;

                totalBytes += storedBytes.Length;
                var hash = Convert.ToHexStringLower(SHA256.HashData(storedBytes));
                files.Add(new HarnessFileEntry(
                    harness,
                    rootKind,
                    normalizedRel,
                    isAuth,
                    isExecutable,
                    normalized,
                    Convert.ToBase64String(storedBytes),
                    hash,
                    info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Skip locked or unreadable individual files without aborting the snapshot.
            }
        }

        void TryAddTree(string harness, HarnessTargetRoot rootKind, string rootPath, string relativeDir, bool isAuth)
        {
            if (!IncludeHarness(harness)) return;
            if (isAuth && !options.IncludeAuth) return;

            var dirPath = Path.Combine(rootPath, NormalizeRelativePath(relativeDir).Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dirPath)) return;

            var stack = new Stack<string>();
            stack.Push(dirPath);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                IEnumerable<string> subdirs;
                try { subdirs = Directory.EnumerateDirectories(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var sub in subdirs)
                {
                    var name = Path.GetFileName(sub);
                    if (ExcludedDirectoryNames.Contains(name)) continue;
                    stack.Push(sub);
                }

                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFiles(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var file in entries)
                {
                    var name = Path.GetFileName(file);
                    var ext = Path.GetExtension(name);
                    if (ExcludedExtensions.Contains(ext) || name.Contains(".bak-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var rel = Path.GetRelativePath(rootPath, file);
                    TryAddFile(harness, rootKind, rootPath, rel, isAuth);
                }
            }
        }

        // 1. Antigravity (agy)
        TryAddFile("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/config.json", isAuth: false);
        TryAddFile("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/hooks.json", isAuth: false);
        TryAddFile("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/mcp_config.json", isAuth: false);
        TryAddFile("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/GEMINI.md", isAuth: false);
        TryAddTree("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/rules", isAuth: false);
        TryAddTree("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/skills", isAuth: false);
        TryAddTree("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/config/plugins", isAuth: false);
        TryAddFile("agy", HarnessTargetRoot.WinHome, winHome, ".gemini/antigravity-cli/settings.json", isAuth: false);

        // 2. Claude Code
        TryAddFile("claude", HarnessTargetRoot.WinHome, winHome, ".claude/settings.json", isAuth: false);
        TryAddFile("claude", HarnessTargetRoot.WinHome, winHome, ".claude/settings.local.json", isAuth: false);
        TryAddFile("claude", HarnessTargetRoot.WinHome, winHome, ".claude/CLAUDE.md", isAuth: false);
        TryAddTree("claude", HarnessTargetRoot.WinHome, winHome, ".claude/hooks", isAuth: false);
        TryAddTree("claude", HarnessTargetRoot.WinHome, winHome, ".claude/skills", isAuth: false);
        TryAddTree("claude", HarnessTargetRoot.WinHome, winHome, ".claude/scripts", isAuth: false);
        TryAddTree("claude", HarnessTargetRoot.WinHome, winHome, ".claude/commands", isAuth: false);
        TryAddTree("claude", HarnessTargetRoot.WinHome, winHome, ".claude/agents", isAuth: false);
        TryAddFile("claude", HarnessTargetRoot.WinHome, winHome, ".claude/.credentials.json", isAuth: true);
        TryAddFile("claude", HarnessTargetRoot.WinHome, winHome, ".claude.json", isAuth: true);

        // 3. Codex
        TryAddFile("codex", HarnessTargetRoot.WinHome, winHome, ".codex/config.toml", isAuth: false);
        TryAddFile("codex", HarnessTargetRoot.WinHome, winHome, ".codex/AGENTS.md", isAuth: false);
        TryAddTree("codex", HarnessTargetRoot.WinHome, winHome, ".codex/rules", isAuth: false);
        TryAddTree("codex", HarnessTargetRoot.WinHome, winHome, ".codex/skills", isAuth: false);
        TryAddFile("codex", HarnessTargetRoot.WinHome, winHome, ".codex/auth.json", isAuth: true);

        // 4. Grok CLI
        TryAddFile("grok", HarnessTargetRoot.WinHome, winHome, ".grok/config.toml", isAuth: false);
        TryAddFile("grok", HarnessTargetRoot.WinHome, winHome, ".grok/trusted_folders.toml", isAuth: false);
        TryAddTree("grok", HarnessTargetRoot.WinHome, winHome, ".grok/hooks", isAuth: false);
        TryAddTree("grok", HarnessTargetRoot.WinHome, winHome, ".grok/installed-plugins", isAuth: false);
        TryAddFile("grok", HarnessTargetRoot.WinHome, winHome, ".grok/auth.json", isAuth: true);

        // 5. Kimi Code
        TryAddFile("kimi", HarnessTargetRoot.WinHome, winHome, ".kimi-code/config.toml", isAuth: false);
        TryAddFile("kimi", HarnessTargetRoot.WinHome, winHome, ".kimi-code/tui.toml", isAuth: false);
        TryAddFile("kimi", HarnessTargetRoot.WinHome, winHome, ".kimi-code/workspaces.json", isAuth: false);
        TryAddTree("kimi", HarnessTargetRoot.WinHome, winHome, ".kimi-code/skills", isAuth: false);
        TryAddTree("kimi", HarnessTargetRoot.WinHome, winHome, ".kimi-code/credentials", isAuth: true);

        // 6. MiMoCode
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".mimocode/config.json", isAuth: false);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".mimocode/settings.json", isAuth: false);
        TryAddTree("mimo", HarnessTargetRoot.WinHome, winHome, ".mimocode/skills", isAuth: false);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".local/share/mimocode/trusted-workspaces.json", isAuth: false);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".local/share/mimocode/mimo-key-name", isAuth: false);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".local/share/mimocode/auth.json", isAuth: true);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".local/share/mimocode/credential-state.json", isAuth: true);
        TryAddFile("mimo", HarnessTargetRoot.WinHome, winHome, ".local/share/mimocode/platform-cookie.txt", isAuth: true);

        // 7. Kilo & OpenCode
        TryAddTree("kilo", HarnessTargetRoot.WinHome, winHome, ".config/kilo", isAuth: false);
        TryAddFile("kilo", HarnessTargetRoot.WinHome, winHome, ".local/share/kilo/auth.json", isAuth: true);
        TryAddFile("kilo", HarnessTargetRoot.WinHome, winHome, ".local/share/kilo/account.json", isAuth: true);
        TryAddTree("opencode", HarnessTargetRoot.WinHome, winHome, ".config/opencode", isAuth: false);
        TryAddFile("opencode", HarnessTargetRoot.WinHome, winHome, ".local/share/opencode/auth.json", isAuth: true);

        // 8. Continue
        TryAddFile("continue", HarnessTargetRoot.WinHome, winHome, ".continue/config.yaml", isAuth: false);
        TryAddFile("continue", HarnessTargetRoot.WinHome, winHome, ".continue/config.json", isAuth: false);
        TryAddTree("continue", HarnessTargetRoot.WinHome, winHome, ".continue/rules", isAuth: false);

        // 9. agent-sound (Windows + WSL wrapper)
        TryAddFile("agent-sound", HarnessTargetRoot.WinHome, winHome, ".config/agent-sound/config.json", isAuth: false);
        TryAddFile("agent-sound", HarnessTargetRoot.WinHome, winHome, ".config/agent-sound/play.py", isAuth: false);
        TryAddFile("agent-sound", HarnessTargetRoot.WinHome, winHome, ".config/agent-sound/agy-hook.py", isAuth: false);
        TryAddTree("agent-sound", HarnessTargetRoot.WinHome, winHome, ".config/agent-sound/sounds", isAuth: false);

        // 10. TerminalV lightweight config (extensions json/ui scripts only, never live terminalv.db)
        TryAddFile("terminalv", HarnessTargetRoot.WinLocalAppData, localAppData, "TerminalV/tailnet-devices.json", isAuth: false);

        // 11. Hermes (WSL home and Windows home if present)
        TryAddFile("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/config.yaml", isAuth: false);
        TryAddFile("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/SOUL.md", isAuth: false);
        TryAddTree("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/plugins", isAuth: false);
        TryAddTree("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/hooks", isAuth: false);
        TryAddTree("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/skills", isAuth: false);
        TryAddFile("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/.env", isAuth: true);
        TryAddFile("hermes", HarnessTargetRoot.WinHome, winHome, ".hermes/auth.json", isAuth: true);

        if (!string.IsNullOrWhiteSpace(wslUncHome) && Directory.Exists(wslUncHome))
        {
            TryAddFile("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/config.yaml", isAuth: false);
            TryAddFile("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/SOUL.md", isAuth: false);
            TryAddTree("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/plugins", isAuth: false);
            TryAddTree("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/hooks", isAuth: false);
            TryAddTree("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/skills", isAuth: false);
            TryAddTree("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/cron", isAuth: false);
            TryAddTree("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/memories", isAuth: false);
            TryAddFile("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/.env", isAuth: true);
            TryAddFile("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/auth.json", isAuth: true);
            TryAddFile("hermes", HarnessTargetRoot.WslHome, wslUncHome, ".hermes/antigravity_oauth.json", isAuth: true);

            TryAddFile("agent-sound", HarnessTargetRoot.WslHome, wslUncHome, ".local/bin/agent-sound", isAuth: false, isExecutable: true);
        }

        // 12. Windows Credential Manager (Antigravity OAuth keyring)
        var credentials = new List<HarnessWindowsCredential>();
        if (options.IncludeAuth && IncludeHarness("agy"))
        {
            var agyCred = credentialStore.ReadGeneric("agy", "gemini:antigravity");
            if (agyCred is not null) credentials.Add(agyCred);
        }

        files.Sort((a, b) =>
        {
            var c = string.Compare(a.Harness, b.Harness, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = a.TargetRoot.CompareTo(b.TargetRoot);
            if (c != 0) return c;
            return string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
        });

        var harnesses = files.Select(f => f.Harness)
            .Concat(credentials.Select(c => c.Harness))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new HarnessSnapshotPackage(
            CurrentSchemaVersion,
            snapshotId,
            string.IsNullOrWhiteSpace(options.Label) ? null : options.Label.Trim(),
            stamp,
            Environment.MachineName,
            Environment.UserName,
            wslDistro,
            wslUser,
            options.IncludeAuth,
            harnesses,
            files,
            credentials);
    }

    public HarnessRestoreReport Restore(
        HarnessSnapshotPackage package,
        HarnessRestoreOptions? options = null,
        string? rollbackBaseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        options ??= new HarnessRestoreOptions();

        var (wslUncHome, _, wslUser) = ResolveWslHome();
        var wslLinuxHome = string.IsNullOrWhiteSpace(wslUser) ? null : (wslUser == "root" ? "/root" : $"/home/{wslUser}");

        string? rollbackDir = null;
        string EnsureRollbackDir()
        {
            if (rollbackDir is not null) return rollbackDir;
            var baseDir = rollbackBaseDirectory ?? Path.Combine(localAppData, "CodexHistorySync", "harness-rollback");
            rollbackDir = Path.Combine(baseDir, DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(rollbackDir);
            return rollbackDir;
        }

        bool IncludeHarness(string harness) =>
            options.OnlyHarnesses is null || options.OnlyHarnesses.Count == 0 || options.OnlyHarnesses.Contains(harness);

        var items = new List<HarnessRestoreItem>();
        int written = 0, unchanged = 0, skipped = 0;

        foreach (var entry in package.Files)
        {
            if (!IncludeHarness(entry.Harness) || (entry.IsAuth && !options.IncludeAuth))
            {
                skipped++;
                continue;
            }

            var rootPath = ResolveTargetRoot(entry.TargetRoot, wslUncHome);
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                skipped++;
                items.Add(new HarnessRestoreItem(entry.Harness, $"{entry.TargetRoot}:{entry.RelativePath}", "skipped-no-target-root", entry.IsAuth));
                continue;
            }

            var targetPath = SafeCombine(rootPath, entry.RelativePath);
            var storedBytes = Convert.FromBase64String(entry.ContentBase64);
            var actualHash = Convert.ToHexStringLower(SHA256.HashData(storedBytes));
            if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Harness file '{entry.RelativePath}' failed SHA-256 verification.");

            var finalBytes = HarnessPathNormalizer.Expand(storedBytes, entry.PathNormalized, winHome, wslLinuxHome);

            if (File.Exists(targetPath))
            {
                try
                {
                    var existingBytes = File.ReadAllBytes(targetPath);
                    if (existingBytes.AsSpan().SequenceEqual(finalBytes))
                    {
                        unchanged++;
                        items.Add(new HarnessRestoreItem(entry.Harness, targetPath, "unchanged", entry.IsAuth));
                        continue;
                    }
                }
                catch (IOException)
                {
                    // Proceed to attempt backup + overwrite.
                }
            }

            if (options.DryRun)
            {
                written++;
                items.Add(new HarnessRestoreItem(entry.Harness, targetPath, File.Exists(targetPath) ? "would-update" : "would-create", entry.IsAuth));
                continue;
            }

            if (File.Exists(targetPath))
            {
                var backupPath = Path.Combine(EnsureRollbackDir(), entry.TargetRoot.ToString(), NormalizeRelativePath(entry.RelativePath).Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                File.Copy(targetPath, backupPath, overwrite: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            WriteFileSafely(targetPath, finalBytes);
            written++;
            items.Add(new HarnessRestoreItem(entry.Harness, targetPath, "written", entry.IsAuth));
        }

        int restoredCreds = 0, skippedCreds = 0;
        foreach (var cred in package.WindowsCredentials)
        {
            if (!options.IncludeAuth || !IncludeHarness(cred.Harness))
            {
                skippedCreds++;
                continue;
            }

            if (options.DryRun)
            {
                restoredCreds++;
                items.Add(new HarnessRestoreItem(cred.Harness, $"wincred:{cred.TargetName}", "would-restore-credential", IsAuth: true));
                continue;
            }

            credentialStore.WriteGeneric(cred);
            restoredCreds++;
            items.Add(new HarnessRestoreItem(cred.Harness, $"wincred:{cred.TargetName}", "restored-credential", IsAuth: true));
        }

        return new HarnessRestoreReport(
            package.SnapshotId,
            options.DryRun,
            rollbackDir,
            written,
            unchanged,
            skipped,
            restoredCreds,
            skippedCreds,
            items);
    }

    private string? ResolveTargetRoot(HarnessTargetRoot rootKind, string? wslUncHome) => rootKind switch
    {
        HarnessTargetRoot.WinHome => winHome,
        HarnessTargetRoot.WinLocalAppData => localAppData,
        HarnessTargetRoot.WinRoamingAppData => roamingAppData,
        HarnessTargetRoot.WslHome => wslUncHome,
        _ => null
    };

    private (string? UncHome, string? Distro, string? User) ResolveWslHome()
    {
        if (explicitWslUncHome is not null)
            return (explicitWslUncHome, explicitWslDistro, explicitWslUser);

        foreach (var hermesHome in HermesHomeDiscovery.WslHomes())
        {
            var normalized = hermesHome.TrimEnd('\\', '/');
            var parent = Path.GetDirectoryName(normalized);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) continue;
            var (distro, user) = ParseWslUncAccount(parent);
            return (parent, distro, user);
        }

        return (null, null, null);
    }

    internal static (string? Distro, string? User) ParseWslUncAccount(string uncAccountPath)
    {
        // Expected: \\wsl.localhost\<distro>\home\<user> or \\wsl.localhost\<distro>\root
        var trimmed = uncAccountPath.TrimStart('\\');
        var parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4 && parts[2].Equals("home", StringComparison.OrdinalIgnoreCase))
            return (parts[1], parts[3]);
        if (parts.Length >= 3 && parts[2].Equals("root", StringComparison.OrdinalIgnoreCase))
            return (parts[1], "root");
        return (null, null);
    }

    private static string SafeCombine(string rootPath, string relativePath)
    {
        var rel = NormalizeRelativePath(relativePath);
        if (Path.IsPathRooted(rel) || rel.Split('/').Any(seg => seg is "." or ".."))
            throw new InvalidDataException($"Unsafe relative path in harness snapshot: '{relativePath}'.");

        var fullRoot = Path.GetFullPath(rootPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(rootPath, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path escapes target root: '{relativePath}'.");
        return combined;
    }

    private static void WriteFileSafely(string targetPath, byte[] bytes)
    {
        var isUnc = targetPath.StartsWith(@"\\", StringComparison.Ordinal);
        if (isUnc)
        {
            File.WriteAllBytes(targetPath, bytes);
            return;
        }

        var tmpPath = targetPath + ".agent-sync-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); }
                catch (IOException) { }
            }
        }
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string SanitizeIdSegment(string raw)
    {
        var chars = raw.Trim().ToLowerInvariant()
            .Select(ch => (ch is >= 'a' and <= 'z' or >= '0' and <= '9') ? ch : '-')
            .ToArray();
        var joined = new string(chars).Trim('-');
        while (joined.Contains("--", StringComparison.Ordinal))
            joined = joined.Replace("--", "-", StringComparison.Ordinal);
        return string.IsNullOrEmpty(joined) ? "host" : (joined.Length > 32 ? joined[..32].TrimEnd('-') : joined);
    }
}
