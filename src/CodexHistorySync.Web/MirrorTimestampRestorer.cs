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
        RestoreGrokTimestamps(workspace.Grok.Sessions);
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

    private static void RestoreGrokTimestamps(string sessionsDir)
    {
        if (!Directory.Exists(sessionsDir)) return;
        foreach (var chatFile in Directory.EnumerateFiles(sessionsDir, "chat_history.jsonl", SearchOption.AllDirectories))
        {
            try
            {
                var dir = Path.GetDirectoryName(chatFile);
                if (dir is null) continue;
                var summaryFile = Path.Combine(dir, "summary.json");
                var ts = TryExtractLatestJsonlTimestamp(chatFile);
                if (ts is null && File.Exists(summaryFile))
                    ts = TryExtractLatestJsonlTimestamp(summaryFile);
                if (ts is null)
                {
                    var sid = Path.GetFileName(dir);
                    ts = TryExtractUuidV7Timestamp(sid);
                }
                if (ts is { } found)
                {
                    var utc = found.UtcDateTime;
                    if (Math.Abs((File.GetLastWriteTimeUtc(chatFile) - utc).TotalSeconds) > 5)
                        File.SetLastWriteTimeUtc(chatFile, utc);
                    if (File.Exists(summaryFile) && Math.Abs((File.GetLastWriteTimeUtc(summaryFile) - utc).TotalSeconds) > 5)
                        File.SetLastWriteTimeUtc(summaryFile, utc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static DateTimeOffset? TryExtractLatestJsonlTimestamp(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = fs.Length;
        if (len == 0) return null;

        // Walk backward in 64 KiB chunks from EOF so normal files read 1 chunk,
        // while files ending with large non-timestamped payloads still find their real timestamp.
        var pos = len;
        while (pos > 0)
        {
            var start = Math.Max(0, pos - TailScanBytes);
            // Overlap by 128 bytes so a timestamp straddling a chunk boundary is never split.
            var count = (int)Math.Min(len - start, TailScanBytes + 128);
            var ts = ScanRangeForLatestTimestamp(fs, start, count);
            if (ts is not null) return ts;
            pos = start;
        }
        return null;
    }

    private static DateTimeOffset? TryExtractUuidV7Timestamp(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out var guid)) return null;
        Span<byte> bytes = stackalloc byte[16];
        if (!guid.TryWriteBytes(bytes, bigEndian: true, out _)) return null;
        // UUIDv7 has version nibble == 7 in byte 6 high nibble, and 48-bit Unix ms in bytes 0..5.
        if ((bytes[6] >> 4) != 7) return null;
        long ms = ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24) |
                  ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5];
        if (ms < 1_577_836_800_000L || ms > 4_102_444_800_000L) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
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
