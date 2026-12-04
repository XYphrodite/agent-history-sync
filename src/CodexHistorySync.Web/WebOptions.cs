using CodexHistorySync.Remote;

namespace CodexHistorySync.Web;

public sealed class WebReaderOptions
{
    public string? RepositoryUrl { get; init; }
    public string? PassphraseFile { get; init; }
    public string? KeyFile { get; init; }
    public string DataDirectory { get; init; } = "/data";
    public string? SessionsDirectoryOverride { get; init; }
    public string? AppDataDirectoryOverride { get; init; }
    public string AllowedHosts { get; init; } = "localhost;127.0.0.1;[::1]";
    public int PollIntervalSeconds { get; init; } = 60;
    public bool EnableBackgroundSync { get; init; } = true;

    public HashSet<string> ParseAllowedHosts()
    {
        var hosts = (AllowedHosts ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0 || hosts.Any(x => x.Contains('*', StringComparison.Ordinal) || Uri.CheckHostName(x.Trim('[', ']')) == UriHostNameType.Unknown))
            throw new InvalidDataException("Explicit Web:AllowedHosts host names are required; wildcards are not allowed.");
        foreach (var host in hosts)
            _ = new StoreEndpoint($"https://{host}/v1/repositories/host-check");
        return hosts.Select(x => x.Trim('[', ']')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static WebReaderOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Web");
        var poll = int.TryParse(section["PollIntervalSeconds"], out var parsedPoll) && parsedPoll >= 5
            ? parsedPoll
            : 60;
        var bg = !bool.TryParse(section["EnableBackgroundSync"], out var parsedBg) || parsedBg;
        return new WebReaderOptions
        {
            RepositoryUrl = section["RepositoryUrl"],
            PassphraseFile = section["PassphraseFile"],
            KeyFile = section["KeyFile"],
            DataDirectory = string.IsNullOrWhiteSpace(section["DataDirectory"]) ? "/data" : section["DataDirectory"]!,
            SessionsDirectoryOverride = section["SessionsDirectoryOverride"],
            AppDataDirectoryOverride = section["AppDataDirectoryOverride"],
            AllowedHosts = string.IsNullOrWhiteSpace(section["AllowedHosts"])
                ? "localhost;127.0.0.1;[::1]"
                : section["AllowedHosts"]!,
            PollIntervalSeconds = poll,
            EnableBackgroundSync = bg
        };
    }
}
