using System.Globalization;
using CodexHistorySync.Core.Annotations;
using CodexHistorySync.Core.Management;
using CodexHistorySync.Core.Search;
using Microsoft.Data.Sqlite;

namespace CodexHistorySync.Web;

/// <summary>
/// Indexes sessions into <see cref="SessionSearchIndex.DatabasePath"/> in small committed
/// batches with per-session fault isolation so one oversized transcript cannot OOM or abort
/// indexing of the remaining catalog.
/// </summary>
public static class BatchedSearchIndexer
{
    private const int BatchSize = 25;

    public static async Task EnsureCurrentBatchedAsync(
        SessionSearchIndex searchIndex,
        IReadOnlyList<ManagedSession> sessions,
        ISessionContentReader reader,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(searchIndex);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(reader);

        // Ensure schema exists using an empty snapshot only if the DB file does not exist yet.
        var dbPath = searchIndex.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var init = conn.CreateCommand())
        {
            init.CommandText =
                """
                PRAGMA journal_mode=WAL;
                PRAGMA busy_timeout=5000;
                PRAGMA foreign_keys=ON;
                CREATE TABLE IF NOT EXISTS sessions (
                    agent TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    title TEXT NOT NULL,
                    last_modified TEXT NOT NULL,
                    native_path TEXT NOT NULL,
                    digest_hash TEXT NOT NULL,
                    body TEXT NOT NULL,
                    PRIMARY KEY (agent, session_id)
                );
                CREATE VIRTUAL TABLE IF NOT EXISTS sessions_fts USING fts5(
                    title,
                    body,
                    session_id,
                    content='sessions',
                    content_rowid='rowid',
                    tokenize='unicode61'
                );
                CREATE TRIGGER IF NOT EXISTS sessions_ai AFTER INSERT ON sessions BEGIN
                    INSERT INTO sessions_fts(rowid, title, body, session_id)
                    VALUES (new.rowid, new.title, new.body, new.session_id);
                END;
                CREATE TRIGGER IF NOT EXISTS sessions_ad AFTER DELETE ON sessions BEGIN
                    INSERT INTO sessions_fts(sessions_fts, rowid, title, body, session_id)
                    VALUES ('delete', old.rowid, old.title, old.body, old.session_id);
                END;
                CREATE TRIGGER IF NOT EXISTS sessions_au AFTER UPDATE ON sessions BEGIN
                    INSERT INTO sessions_fts(sessions_fts, rowid, title, body, session_id)
                    VALUES ('delete', old.rowid, old.title, old.body, old.session_id);
                    INSERT INTO sessions_fts(rowid, title, body, session_id)
                    VALUES (new.rowid, new.title, new.body, new.session_id);
                END;
                """;
            await init.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var existing = new Dictionary<(ManagedAgent, string), (string Title, DateTimeOffset LastModified)>();
        await using (var select = conn.CreateCommand())
        {
            select.CommandText = "SELECT agent, session_id, title, last_modified FROM sessions;";
            await using var rows = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!Enum.TryParse<ManagedAgent>(rows.GetString(0), true, out var agent)) continue;
                if (!DateTimeOffset.TryParse(rows.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lm)) continue;
                existing[(agent, rows.GetString(1))] = (rows.GetString(2), lm);
            }
        }

        var present = new HashSet<(ManagedAgent, string)>(sessions.Count);
        var pending = new List<ManagedSession>();
        foreach (var s in sessions)
        {
            present.Add((s.Agent, s.SessionId));
            if (s.IsReadOnly || !s.CanRead) continue;
            var title = s.Annotation?.Title ?? s.Title;
            if (existing.TryGetValue((s.Agent, s.SessionId), out var stored) &&
                string.Equals(stored.Title, title, StringComparison.Ordinal) &&
                stored.LastModified == s.LastModifiedAt)
            {
                continue;
            }
            pending.Add(s);
        }

        var indexed = 0;
        for (var start = 0; start < pending.Count; start += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var end = Math.Min(start + BatchSize, pending.Count);
            onProgress?.Invoke($"Indexing search {start + 1}–{end} / {pending.Count}…");

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            for (var i = start; i < end; i++)
            {
                ct.ThrowIfCancellationRequested();
                var s = pending[i];
                var title = s.Annotation?.Title ?? s.Title;
                string body;
                string digestHash;
                try
                {
                    var conv = await reader.ReadAsync(s, ct).ConfigureAwait(false);
                    var digest = SessionDigest.Build(conv, SessionSearchIndex.MaximumBodyCharacters);
                    body = digest.Text;
                    digestHash = digest.Hash;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is OutOfMemoryException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Fallback: index at least title & metadata so this session stays searchable.
                    body = title;
                    digestHash = "fallback";
                    if (ex is OutOfMemoryException)
                    {
                        Console.Error.WriteLine($"BatchedSearchIndexer OOM reading {s.Agent}/{s.SessionId}; indexed title only.");
                        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    }
                }

                await using var upsert = conn.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText =
                    """
                    INSERT INTO sessions (agent, session_id, title, last_modified, native_path, digest_hash, body)
                    VALUES ($agent, $session_id, $title, $last_modified, $native_path, $digest_hash, $body)
                    ON CONFLICT(agent, session_id) DO UPDATE SET
                        title = excluded.title,
                        last_modified = excluded.last_modified,
                        native_path = excluded.native_path,
                        digest_hash = excluded.digest_hash,
                        body = excluded.body;
                    """;
                upsert.Parameters.AddWithValue("$agent", s.Agent.ToString());
                upsert.Parameters.AddWithValue("$session_id", s.SessionId);
                upsert.Parameters.AddWithValue("$title", title);
                upsert.Parameters.AddWithValue("$last_modified", s.LastModifiedAt.ToString("O", CultureInfo.InvariantCulture));
                upsert.Parameters.AddWithValue("$native_path", s.NativePath);
                upsert.Parameters.AddWithValue("$digest_hash", digestHash);
                upsert.Parameters.AddWithValue("$body", body);
                await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                indexed++;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            if (indexed % 50 == 0)
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }

        // Remove deleted sessions from FTS index
        var stale = existing.Keys.Where(k => !present.Contains(k)).ToArray();
        if (stale.Length > 0)
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var (agent, sid) in stale)
            {
                await using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM sessions WHERE agent = $agent AND session_id = $session_id;";
                del.Parameters.AddWithValue("$agent", agent.ToString());
                del.Parameters.AddWithValue("$session_id", sid);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }
}
