using System.Globalization;
using System.Text;
using System.Text.Json;
using CodexHistorySync.Core.IO;
using CodexHistorySync.Core.Management;
using CodexHistorySync.Core.Viewing;

namespace CodexHistorySync.Web;

public static class WebReaderApplication
{
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var baseWwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var webOptions = Directory.Exists(baseWwwroot)
            ? new WebApplicationOptions { Args = args, WebRootPath = baseWwwroot }
            : new WebApplicationOptions { Args = args };
        var builder = WebApplication.CreateBuilder(webOptions);
        configure?.Invoke(builder);

        builder.Logging.ClearProviders();
        builder.WebHost.UseSetting(WebHostDefaults.SuppressStatusMessagesKey, "true");
        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
            builder.WebHost.UseUrls("http://127.0.0.1:8080");

        var options = WebReaderOptions.FromConfiguration(builder.Configuration);
        var allowedHosts = options.ParseAllowedHosts();

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<MirrorWorkspace>();
        builder.Services.AddSingleton<SessionMirrorService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionMirrorService>());

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; object-src 'none'; frame-ancestors 'none'; base-uri 'self'";

            var host = context.Request.Host.Host.Trim('[', ']');
            if (!allowedHosts.Contains(host))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.CacheControl = "no-store";
                // Require explicit same-origin custom header for state-changing POST requests.
                if (HttpMethods.IsPost(context.Request.Method) &&
                    !string.Equals(context.Request.Headers["X-Requested-With"], "agent-sync-web", StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        });

        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapGet("/healthz", () => Results.Ok(new { status = "alive" }));
        app.MapGet("/readyz", (SessionMirrorService mirror) =>
        {
            var st = mirror.GetStatus();
            return st.IsReady
                ? Results.Ok(new { status = "ready", sessions = st.TotalSessions, revision = st.LastRevision })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        var api = app.MapGroup("/api");

        api.MapGet("/status", (SessionMirrorService mirror) => Results.Ok(mirror.GetStatus()));

        api.MapPost("/sync", (SessionMirrorService mirror) =>
        {
            var triggered = mirror.TriggerSync();
            return Results.Ok(new { triggered });
        });

        api.MapGet("/sessions", async (
            string? agent,
            string? q,
            string? from,
            string? to,
            int? offset,
            int? limit,
            SessionMirrorService mirror,
            CancellationToken ct) =>
        {
            DateTimeOffset? fromDt = ParseDateBound(from, endOfDay: false);
            DateTimeOffset? toDt = ParseDateBound(to, endOfDay: true);
            var response = await mirror.QuerySessionsAsync(agent, q, fromDt, toDt, offset ?? 0, limit ?? 50, ct)
                .ConfigureAwait(false);
            return Results.Ok(response);
        });

        api.MapGet("/sessions/{agent}/{sessionId}", async (
            string agent,
            string sessionId,
            SessionMirrorService mirror,
            CancellationToken ct) =>
        {
            if (!TryResolveSession(mirror, agent, sessionId, out var session))
                return Results.NotFound(new { error = "Session not found." });

            try
            {
                var trace = await mirror.ReadTraceAsync(session, ct).ConfigureAwait(false);
                var canHaveSubagents = session.Agent is ManagedAgent.Codex or ManagedAgent.Muse or ManagedAgent.Antigravity;
                return Results.Ok(new
                {
                    agent = session.Agent.ToString(),
                    sessionId = session.SessionId,
                    title = session.Annotation?.Title ?? session.Title,
                    description = session.Annotation?.Description,
                    lastModifiedAt = session.LastModifiedAt,
                    canHaveSubagents,
                    warnings = trace.Warnings,
                    entries = trace.Entries.Select(e => new
                    {
                        index = e.Index,
                        kind = e.KindName,
                        label = e.Label,
                        text = e.Text,
                        timestamp = e.Timestamp,
                        callId = e.CallId
                    })
                });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Unable to read session trace." }, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        api.MapGet("/sessions/{agent}/{sessionId}/family", async (
            string agent,
            string sessionId,
            SessionMirrorService mirror,
            CancellationToken ct) =>
        {
            if (!TryResolveSession(mirror, agent, sessionId, out var session))
                return Results.NotFound(new { error = "Session not found." });

            var thread = await mirror.ReadFamilyAsync(session, ct).ConfigureAwait(false);
            return Results.Ok(MapThread(thread));
        });

        api.MapGet("/sessions/{agent}/{sessionId}/export", async (
            string agent,
            string sessionId,
            string? format,
            SessionMirrorService mirror,
            CancellationToken ct) =>
        {
            if (!TryResolveSession(mirror, agent, sessionId, out var session))
                return Results.NotFound(new { error = "Session not found." });

            var trace = await mirror.ReadTraceAsync(session, ct).ConfigureAwait(false);
            var safeBase = SanitizeDownloadName($"{session.Agent.ToString().ToLowerInvariant()}-{session.SessionId}");
            var fmt = (format ?? "md").Trim().ToLowerInvariant();

            if (fmt == "json")
            {
                var payload = new
                {
                    agent = session.Agent.ToString(),
                    sessionId = session.SessionId,
                    title = session.Annotation?.Title ?? session.Title,
                    description = session.Annotation?.Description,
                    lastModifiedAt = session.LastModifiedAt,
                    warnings = trace.Warnings,
                    entries = trace.Entries.Select(e => new
                    {
                        index = e.Index,
                        kind = e.KindName,
                        label = e.Label,
                        text = e.Text,
                        timestamp = e.Timestamp,
                        callId = e.CallId
                    })
                };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, PrettyJson);
                return Results.File(bytes, "application/json; charset=utf-8", safeBase + ".json");
            }

            var md = RichTraceReader.RenderMarkdown(trace);
            return Results.File(Encoding.UTF8.GetBytes(md), "text/markdown; charset=utf-8", safeBase + ".md");
        });

        // SPA fallback for deep links like /session/Codex/<id>
        app.MapFallbackToFile("index.html");

        return app;
    }

    private static bool TryResolveSession(SessionMirrorService mirror, string agent, string sessionId, out ManagedSession session)
    {
        session = null!;
        if (!Enum.TryParse<ManagedAgent>(agent, ignoreCase: true, out var parsedAgent))
            return false;
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256)
            return false;
        return mirror.TryGetSession(parsedAgent, sessionId, out session);
    }

    private static DateTimeOffset? ParseDateBound(string? raw, bool endOfDay)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return endOfDay
                ? new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 59, 59, 999)), TimeSpan.Zero)
                : new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }
        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : null;
    }

    private static object MapThread(SessionThread thread) => new
    {
        agent = thread.Session.Agent.ToString(),
        sessionId = thread.Session.SessionId,
        title = thread.Session.Annotation?.Title ?? thread.Session.Title,
        lastModifiedAt = thread.Session.LastModifiedAt,
        canRead = thread.Session.CanRead,
        children = thread.Children.Select(MapThread).ToArray()
    };

    private static string SanitizeDownloadName(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        var candidate = sb.ToString().Trim('.');
        if (candidate.Length == 0) candidate = "session";
        if (candidate.Length > 120) candidate = candidate[..120];
        try { PathSafety.ValidateFileComponent(candidate, nameof(input)); return candidate; }
        catch { return "session"; }
    }
}
