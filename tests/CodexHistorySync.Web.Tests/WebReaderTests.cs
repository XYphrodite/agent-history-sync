using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexHistorySync.Cli;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Web;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodexHistorySync.Web.Tests;

public sealed class WebReaderTests
{
    [Fact]
    public async Task ManifestAuthenticator_AcceptsPassphraseAndMasterKey_RejectsWrongPassphrase()
    {
        var crypto = new RepositoryCrypto();
        var repoId = "517e3dbee5b67d4b847f8ef507f86e52";
        var (manifest, masterKey) = await RepositoryManifestAuthenticator.CreateAsync(
            repoId, "correct-horse-battery".AsMemory(), crypto, CancellationToken.None);

        var viaPass = await ManifestAuthenticator.AuthenticateWithPassphraseAsync(
            manifest, "correct-horse-battery".AsMemory(), crypto, CancellationToken.None);
        Assert.Equal(repoId, viaPass.Manifest.RepositoryId);
        Assert.Equal(masterKey, viaPass.MasterKey);

        var viaKey = ManifestAuthenticator.AuthenticateWithMasterKey(manifest, masterKey);
        Assert.Equal(repoId, viaKey.Manifest.RepositoryId);

        await Assert.ThrowsAsync<CryptographicException>(() =>
            ManifestAuthenticator.AuthenticateWithPassphraseAsync(
                manifest, "wrong-passphrase".AsMemory(), crypto, CancellationToken.None));

        var tmpKey = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tmpKey, Convert.ToHexString(masterKey));
            Assert.Equal(masterKey, ManifestAuthenticator.ReadMasterKeyFile(tmpKey));
        }
        finally
        {
            File.Delete(tmpKey);
        }
    }

    [Fact]
    public async Task WebApi_ListsSearchesReadsRichTraceExportsAndEnforcesSecurityHeaders()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "agent-sync-web-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var sessionsDir = Path.Combine(dataDir, "sessions");
            var codexSessionsDir = Path.Combine(sessionsDir, "codex", "sessions", "2026", "10", "15");
            Directory.CreateDirectory(codexSessionsDir);

            var codexId = "019f17f5-420c-7030-9c5f-a3d219747a6c";
            var codexPath = Path.Combine(codexSessionsDir, $"rollout-2026-10-15T10-00-00-{codexId}.jsonl");
            var codexLines = new[]
            {
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:00Z",
                    type = "session_meta",
                    payload = new { id = codexId, timestamp = "2026-10-15T10:00:00Z", cwd = "/workspace/demo" }
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:01Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "message",
                        role = "user",
                        content = new[] { new { type = "input_text", text = "Inspect quantum_widget config" } }
                    }
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:02Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "reasoning",
                        summary = new[] { new { type = "summary_text", text = "Checking the widget file first." } }
                    }
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:03Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "function_call",
                        name = "read_file",
                        call_id = "call_1",
                        arguments = "{\"path\":\"widget.json\"}"
                    }
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:04Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "function_call_output",
                        call_id = "call_1",
                        output = "{\"ok\":true}"
                    }
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = "2026-10-15T10:00:05Z",
                    type = "response_item",
                    payload = new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[] { new { type = "output_text", text = "The quantum_widget config is valid." } }
                    }
                })
            };
            await File.WriteAllLinesAsync(codexPath, codexLines, new UTF8Encoding(false));

            var claudeProjDir = Path.Combine(sessionsDir, "claude", "projects", "c--workspace-demo");
            Directory.CreateDirectory(claudeProjDir);
            var claudeId = "004f1f90-1445-4eab-97e5-198d2b1f5d47";
            var claudePath = Path.Combine(claudeProjDir, $"{claudeId}.jsonl");
            var claudeLines = new[]
            {
                JsonSerializer.Serialize(new
                {
                    type = "user",
                    sessionId = claudeId,
                    cwd = "C:\\workspace\\demo",
                    timestamp = "2026-09-01T12:00:00Z",
                    message = new { role = "user", content = "Check legacy_alpha deployment" }
                }),
                JsonSerializer.Serialize(new
                {
                    type = "assistant",
                    sessionId = claudeId,
                    cwd = "C:\\workspace\\demo",
                    timestamp = "2026-09-01T12:00:05Z",
                    message = new
                    {
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "thinking", thinking = "Inspecting deployment manifest." },
                            new { type = "tool_use", id = "tu_1", name = "Bash", input = new { command = "ls" } },
                            new { type = "text", text = "legacy_alpha looks healthy." }
                        }
                    }
                })
            };
            await File.WriteAllLinesAsync(claudePath, claudeLines, new UTF8Encoding(false));
            // Deliberately leave claudePath with today's mtime to verify MirrorTimestampRestorer
            // recovers its embedded 2026-09-01 timestamp for sorting and date filters.
            File.SetLastWriteTimeUtc(codexPath, new DateTime(2026, 10, 15, 10, 0, 5, DateTimeKind.Utc));

            await using var app = WebReaderApplication.Build([], builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["urls"] = "http://127.0.0.1:0",
                    ["Web:DataDirectory"] = dataDir,
                    ["Web:AllowedHosts"] = "127.0.0.1;localhost",
                    ["Web:EnableBackgroundSync"] = "false"
                });
            });

            await app.StartAsync();
            try
            {
                var mirror = app.Services.GetRequiredService<SessionMirrorService>();
                await mirror.RefreshCatalogAsync(CancellationToken.None);

                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
                using var http = new HttpClient { BaseAddress = new Uri(address) };

                // Health & ready
                var health = await http.GetAsync("/healthz");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                Assert.Equal("nosniff", health.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.True(health.Headers.Contains("Content-Security-Policy"));

                var ready = await http.GetAsync("/readyz");
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

                // Foreign Host rejected
                using (var badHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
                {
                    badHostReq.Headers.Host = "evil.example";
                    var badHostRes = await http.SendAsync(badHostReq);
                    Assert.Equal(HttpStatusCode.Forbidden, badHostRes.StatusCode);
                }

                // POST /api/sync requires X-Requested-With
                var noHeaderSync = await http.PostAsync("/api/sync", null);
                Assert.Equal(HttpStatusCode.Forbidden, noHeaderSync.StatusCode);

                using (var okSyncReq = new HttpRequestMessage(HttpMethod.Post, "/api/sync"))
                {
                    okSyncReq.Headers.Add("X-Requested-With", "agent-sync-web");
                    var okSyncRes = await http.SendAsync(okSyncReq);
                    Assert.Equal(HttpStatusCode.OK, okSyncRes.StatusCode);
                }

                // List all sessions
                var list = await http.GetFromJsonAsync<SessionListResponse>("/api/sessions");
                Assert.NotNull(list);
                Assert.Equal(2, list!.Total);

                // Full-text search
                var search = await http.GetFromJsonAsync<SessionListResponse>("/api/sessions?q=quantum_widget");
                Assert.NotNull(search);
                Assert.Equal(1, search!.Total);
                Assert.Equal("Codex", search.Items[0].Agent);

                // Date filter
                var oldOnly = await http.GetFromJsonAsync<SessionListResponse>("/api/sessions?to=2026-09-30");
                Assert.NotNull(oldOnly);
                Assert.Equal(1, oldOnly!.Total);
                Assert.Equal("Claude", oldOnly.Items[0].Agent);

                // Rich Codex trace (user + thinking + tool_call + tool_result + assistant)
                using var codexDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/sessions/Codex/{codexId}"));
                var codexKinds = codexDoc.RootElement.GetProperty("entries").EnumerateArray()
                    .Select(e => e.GetProperty("kind").GetString()!).ToArray();
                Assert.Equal<string>(["user", "thinking", "tool_call", "tool_result", "assistant"], codexKinds);

                // Rich Claude trace (user + thinking + tool_call + assistant)
                using var claudeDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/sessions/Claude/{claudeId}"));
                var claudeKinds = claudeDoc.RootElement.GetProperty("entries").EnumerateArray()
                    .Select(e => e.GetProperty("kind").GetString()!).ToArray();
                Assert.Equal<string>(["user", "thinking", "tool_call", "assistant"], claudeKinds);

                // Export Markdown & JSON
                var md = await http.GetStringAsync($"/api/sessions/Codex/{codexId}/export?format=md");
                Assert.Contains("quantum_widget", md);
                Assert.Contains("<details><summary>Thinking</summary>", md);
                Assert.Contains("read_file", md);

                var jsonExport = await http.GetStringAsync($"/api/sessions/Codex/{codexId}/export?format=json");
                using var exportedDoc = JsonDocument.Parse(jsonExport);
                Assert.Equal(5, exportedDoc.RootElement.GetProperty("entries").GetArrayLength());

                // SPA deep link fallback
                var deepLink = await http.GetAsync($"/session/Codex/{codexId}");
                Assert.Equal(HttpStatusCode.OK, deepLink.StatusCode);
                var html = await deepLink.Content.ReadAsStringAsync();
                Assert.Contains("agent-sync", html);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
