using System.Text;

namespace CodexHistorySync.Core.Harness;

/// <summary>
/// Normalizes machine-specific home directory paths in UTF-8 text config/hook/script files into
/// portable placeholders on backup, and expands them back to the destination machine's paths on
/// restore. Binary files are left untouched.
/// </summary>
public static class HarnessPathNormalizer
{
    public const string WinHomeToken = "{{WIN_HOME}}";
    public const string WinHomeJsonToken = "{{WIN_HOME_JSON}}";
    public const string WinHomeSlashToken = "{{WIN_HOME_SLASH}}";
    public const string WslWinHomeToken = "{{WSL_WIN_HOME}}";
    public const string WslHomeToken = "{{WSL_HOME}}";

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".yaml", ".yml", ".toml", ".md", ".txt", ".py", ".js", ".mjs", ".cjs",
        ".ts", ".sh", ".cmd", ".bat", ".ps1", ".env", ".cfg", ".ini", ".conf"
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UTF8Encoding Utf8NoBom = new(false, false);

    public static bool IsNormalizableFile(string relativePath, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return false;
        if (bytes.IndexOf((byte)0) >= 0) return false;

        var fileName = Path.GetFileName(relativePath);
        var ext = Path.GetExtension(fileName);
        var isKnownName = fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                          fileName.Equals("agent-sound", StringComparison.OrdinalIgnoreCase);
        if (!isKnownName && !TextExtensions.Contains(ext)) return false;

        try
        {
            var span = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                ? bytes[3..]
                : bytes;
            _ = StrictUtf8.GetString(span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static (byte[] Bytes, bool Normalized) Normalize(
        string relativePath,
        byte[] rawBytes,
        string winHome,
        string? wslLinuxHome)
    {
        if (!IsNormalizableFile(relativePath, rawBytes))
            return (rawBytes, false);

        var hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
        var text = hasBom
            ? StrictUtf8.GetString(rawBytes, 3, rawBytes.Length - 3)
            : StrictUtf8.GetString(rawBytes);

        var trimmedWin = TrimTrailingSeparators(winHome);
        var updated = text;

        if (!string.IsNullOrWhiteSpace(trimmedWin))
        {
            var winJson = trimmedWin.Replace(@"\", @"\\", StringComparison.Ordinal);
            var winSlash = trimmedWin.Replace('\\', '/');
            var wslWin = ToWslMountPath(trimmedWin);

            // Replace double-backslash JSON paths before single-backslash paths.
            updated = ReplaceOrdinalIgnoreCase(updated, winJson, WinHomeJsonToken);
            updated = ReplaceOrdinalIgnoreCase(updated, trimmedWin, WinHomeToken);
            updated = ReplaceOrdinalIgnoreCase(updated, winSlash, WinHomeSlashToken);
            if (!string.IsNullOrWhiteSpace(wslWin))
                updated = ReplaceOrdinalIgnoreCase(updated, wslWin, WslWinHomeToken);
        }

        if (!string.IsNullOrWhiteSpace(wslLinuxHome))
        {
            var trimmedWsl = wslLinuxHome.TrimEnd('/');
            if (trimmedWsl.Length > 1)
                updated = updated.Replace(trimmedWsl, WslHomeToken, StringComparison.Ordinal);
        }

        if (string.Equals(updated, text, StringComparison.Ordinal))
            return (rawBytes, false);

        var outBytes = hasBom ? Encoding.UTF8.GetPreamble().Concat(Utf8NoBom.GetBytes(updated)).ToArray() : Utf8NoBom.GetBytes(updated);
        return (outBytes, true);
    }

    public static byte[] Expand(byte[] storedBytes, bool pathNormalized, string winHome, string? wslLinuxHome)
    {
        if (!pathNormalized) return storedBytes;

        var hasBom = storedBytes.Length >= 3 && storedBytes[0] == 0xEF && storedBytes[1] == 0xBB && storedBytes[2] == 0xBF;
        var text = hasBom
            ? StrictUtf8.GetString(storedBytes, 3, storedBytes.Length - 3)
            : StrictUtf8.GetString(storedBytes);

        var trimmedWin = TrimTrailingSeparators(winHome);
        var updated = text;

        if (!string.IsNullOrWhiteSpace(trimmedWin))
        {
            var winJson = trimmedWin.Replace(@"\", @"\\", StringComparison.Ordinal);
            var winSlash = trimmedWin.Replace('\\', '/');
            var wslWin = ToWslMountPath(trimmedWin);

            updated = updated.Replace(WinHomeJsonToken, winJson, StringComparison.Ordinal);
            updated = updated.Replace(WinHomeToken, trimmedWin, StringComparison.Ordinal);
            updated = updated.Replace(WinHomeSlashToken, winSlash, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(wslWin))
                updated = updated.Replace(WslWinHomeToken, wslWin, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(wslLinuxHome))
        {
            var trimmedWsl = wslLinuxHome.TrimEnd('/');
            if (trimmedWsl.Length > 1)
                updated = updated.Replace(WslHomeToken, trimmedWsl, StringComparison.Ordinal);
        }

        return hasBom ? Encoding.UTF8.GetPreamble().Concat(Utf8NoBom.GetBytes(updated)).ToArray() : Utf8NoBom.GetBytes(updated);
    }

    internal static string? ToWslMountPath(string windowsPath)
    {
        if (windowsPath.Length < 3 || windowsPath[1] != ':' || (windowsPath[2] != '\\' && windowsPath[2] != '/'))
            return null;
        var drive = char.ToLowerInvariant(windowsPath[0]);
        var rest = windowsPath[2..].Replace('\\', '/');
        return $"/mnt/{drive}{rest}";
    }

    private static string TrimTrailingSeparators(string path) =>
        path.TrimEnd('\\', '/');

    private static string ReplaceOrdinalIgnoreCase(string input, string oldValue, string newValue)
    {
        if (string.IsNullOrEmpty(oldValue) || input.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase) < 0)
            return input;

        var sb = new StringBuilder(input.Length);
        var pos = 0;
        while (pos < input.Length)
        {
            var idx = input.IndexOf(oldValue, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                sb.Append(input, pos, input.Length - pos);
                break;
            }
            sb.Append(input, pos, idx - pos);
            sb.Append(newValue);
            pos = idx + oldValue.Length;
        }
        return sb.ToString();
    }
}
