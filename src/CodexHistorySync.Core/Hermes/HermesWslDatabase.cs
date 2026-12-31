using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexHistorySync.Core.Hermes;

/// <summary>Only Linux SQLite may mutate a WSL database. Never replace a live database or its sidecars.</summary>
internal sealed record HermesWslDatabase(string Distribution, string LinuxPath)
{
    public static HermesWslDatabase? FromPath(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var unc = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? path[8..] : path[2..];
        var parts = unc.Split('\\');
        if (!parts[0].Equals("wsl.localhost", StringComparison.OrdinalIgnoreCase) &&
            !parts[0].Equals("wsl$", StringComparison.OrdinalIgnoreCase)) return null;
        if (parts.Length < 3 || parts[1].StartsWith('-') || parts.Any(part => part is "" or "." or ".." || part.Contains('/', StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid WSL database path.");
        return new HermesWslDatabase(parts[1], "/" + string.Join('/', parts.Skip(2)));
    }

    public bool Write(HermesSnapshot snapshot, bool createOnly) =>
        Run(createOnly ? "create" : "replace", HermesSessionPackage.Serialize(snapshot)) != "exists";

    public void Delete(string sessionId) => Run("delete", JsonSerializer.SerializeToUtf8Bytes(new { id = sessionId }));

    private string Run(string operation, byte[] payload)
    {
        using var script = new StreamReader(typeof(HermesWslDatabase).Assembly.GetManifestResourceStream("Hermes.write_session.py")!);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--distribution", Distribution, "--cd", "/", "--exec", "/usr/bin/python3", "-I", "-S",
                "-c", script.ReadToEnd(), operation, LinuxPath }
        };
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new IOException("Could not start WSL for Hermes.", error);
        }

        // Only the fixed helper goes on the command line. Send the session over stdin and
        // require an explicit acknowledgement after commit, even if wsl.exe exits with 0.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var registration = timeout.Token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using (var input = process.StandardInput.BaseStream) input.Write(payload);
        process.WaitForExit();
        errors.GetAwaiter().GetResult();
        var status = output.GetAwaiter().GetResult().Trim();
        if (process.ExitCode == 0)
        {
            if (status == "ok" || (operation == "create" && status == "exists")) return status;
            if (status == "title")
                throw new IOException("Hermes session title already exists.", new SqliteException("UNIQUE constraint failed: sessions.title", 19));
            if (status.StartsWith("SQLITE_", StringComparison.Ordinal) && status.All(c => char.IsAsciiLetterUpper(c) || c == '_'))
                throw new IOException($"Hermes WSL database update failed: {status}.");
        }
        throw new IOException("Hermes WSL database update failed. Check Python 3 and SQLite in the distribution.");
    }
}
