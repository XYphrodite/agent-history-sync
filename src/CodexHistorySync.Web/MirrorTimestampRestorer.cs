using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexHistorySync.Web;

/// <summary>
/// Restores real session last-modified timestamps onto mirrored files for agents whose
/// catalog source relies on filesystem mtime (Claude and Continue). Without this, freshly
/// pulled files all appear with "today" as their modification time.
/// </summary>
public static class MirrorTimestampRestorer
{
    private const int TailScanBytes = 64 * 1024;

    public static void RestoreTimestamps(MirrorWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        RestoreClaudeTimestamps(workspace.Claude.Projects);
        RestoreContinueTimestamps(workspace.Continue.Sessions, workspace.Continue.IndexFilePath);
    }

    private static void RestoreClaudeTimestamps(string projectsDir)
    {
        if (!Directory.Exists(projectsDir)) return;
        foreach (var file in Directory.EnumerateFiles(projectsDir, "*.jsonl", SearchOption.AllDirectories))
        {
            try
            {
                if (TryExtractLatestJsonlTimestamp(file) is { } ts)
                {
                    var utc = ts.UtcDateTime;
                    if (Math.Abs((File.GetLastWriteTimeUtc(file) - utc).TotalSeconds) > 5)
                        File.SetLastWriteTimeUtc(file, utc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void RestoreContinueTimestamps(string sessionsDir, string indexPath)
    {
        if (!Directory.Exists(sessionsDir)) return;
        var indexDates = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(indexPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(indexPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (!item.TryGetProperty("sessionId", out var sidEl) || sidEl.ValueKind != JsonValueKind.String) continue;
                        var sid = sidEl.GetString()!;
                        if (TryReadEpoch(item, "dateCreated") is { } dt)
                            indexDates[sid] = dt;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }

        foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(file), "sessions.json", StringComparison.OrdinalIgnoreCase)) continue;
            var sid = Path.GetFileNameWithoutExtension(file);
            try
            {
                DateTimeOffset? ts = indexDates.TryGetValue(sid, out var idxTs) ? idxTs : null;
                if (ts is null)
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    ts = TryReadEpoch(doc.RootElement, "dateCreated") ?? TryReadEpoch(doc.RootElement, "lastUpdated");
                }
                if (ts is { } found)
                {
                    var utc = found.UtcDateTime;
                    if (Math.Abs((File.GetLastWriteTimeUtc(file) - utc).TotalSeconds) > 5)
                        File.SetLastWriteTimeUtc(file, utc);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static DateTimeOffset? TryExtractLatestJsonlTimestamp(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = fs.Length;
        if (len == 0) return null;

        // First scan the tail (where the newest messages live); if none found, fall back to the head.
        var tailTs = ScanRangeForLatestTimestamp(fs, Math.Max(0, len - TailScanBytes), (int)Math.Min(len, TailScanBytes));
        if (tailTs is not null) return tailTs;
        if (len > TailScanBytes)
            return ScanRangeForLatestTimestamp(fs, 0, TailScanBytes);
        return null;
    }

    private static DateTimeOffset? ScanRangeForLatestTimestamp(FileStream fs, long offset, int count)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = fs.Read(buf, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        var text = Encoding.UTF8.GetString(buf, 0, read);
        DateTimeOffset? latest = null;
        var idx = 0;
        const string needle = "\"timestamp\"";
        while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            idx += needle.Length;
            while (idx < text.Length && (text[idx] == ' ' || text[idx] == ':')) idx++;
            if (idx < text.Length && text[idx] == '"')
            {
                idx++;
                var end = text.IndexOf('"', idx);
                if (end > idx && end - idx <= 64)
                {
                    var slice = text.AsSpan(idx, end - idx);
                    if (DateTimeOffset.TryParse(slice, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) &&
                        (latest is null || dt > latest))
                    {
                        latest = dt;
                    }
                }
            }
        }
        return latest;
    }

    private static DateTimeOffset? TryReadEpoch(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var val)) return null;
        long ms;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out ms)) { }
        else if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ms)) { }
        else if (val.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(val.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto;
        else return null;

        if (ms <= 0) return null;
        return ms > 1_000_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : DateTimeOffset.FromUnixTimeSeconds(ms);
    }
}
