using System.Diagnostics;
using CodexHistorySync.Core.Conversion;
using CodexHistorySync.Core.Hermes;

namespace CodexHistorySync.Core.Tests.Hermes;

public sealed class WslFactAttribute : FactAttribute
{
    public WslFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_SYNC_TEST_WSL")))
            Skip = @"Set AGENT_SYNC_TEST_WSL to a disposable directory like \\wsl.localhost\Ubuntu\tmp.";
    }
}

public sealed class HermesWslTests
{
    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\user\state.db")]
    [InlineData(@"\\WSL$\Ubuntu\home\user\state.db")]
    [InlineData(@"\\?\UNC\wsl.localhost\Ubuntu\home\user\state.db")]
    public void WslNeverAllowsWritableShadows(string path)
    {
        Assert.Equal(new HermesWslDatabase("Ubuntu", "/home/user/state.db"), HermesWslDatabase.FromPath(path));
        Assert.Throws<IOException>(() =>
        {
            using var shadow = HermesDatabaseShadow.Open(path, write: true, forceShadow: false);
        });
    }

    [WslFact]
    public async Task CopyAndDeleteKeepLiveWalAndOtherSessions()
    {
        var root = Environment.GetEnvironmentVariable("AGENT_SYNC_TEST_WSL")!;
        var home = new HermesPaths(Path.Combine(root, "hermes test " + Guid.NewGuid().ToString("N")));
        var database = home.DatabasePath(HermesPaths.DefaultProfileName);
        var parts = database.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(parts[0] is "wsl.localhost" or "wsl$");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "-d", parts[1], "--exec", "/usr/bin/python3", "-I", "-u", "-c", """
                import os, sqlite3, sys
                path = sys.argv[1]
                db = sqlite3.connect(path)
                db.execute('pragma journal_mode=wal')
                db.execute('create table sessions(id text primary key, title text unique)')
                db.execute('insert into sessions values (?, ?)', ('other', 'title'))
                db.commit()
                files = [path + x for x in ('', '-wal', '-shm')]
                before = [os.stat(f).st_ino for f in files]
                print('ready')
                for line in sys.stdin:
                    assert before == [os.stat(f).st_ino for f in files]
                    assert db.execute('pragma integrity_check').fetchone() == ('ok',)
                    assert db.execute('select title from sessions where id=?', ('other',)).fetchone() == ('title',)
                    print(db.execute('select count(*) from messages').fetchone()[0])
                db.close()
                """, "/" + string.Join('/', parts.Skip(2)) }
        };
        Directory.CreateDirectory(home.Home);
        using var holder = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            Assert.Equal("ready", await holder.StandardOutput.ReadLineAsync(timeout.Token));
            var writer = new HermesConversationWriter(home);
            var conversation = new PortableConversation(ConversationAgent.Codex, "test", "title", null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [new(ConversationRole.User, "тест ' 你好\n")]);
            var copy = await writer.WriteAsync(conversation, timeout.Token);
            Assert.True(File.Exists(database + "-wal"), "An open Linux connection lost its WAL");
            await holder.StandardInput.WriteLineAsync("check");
            Assert.Equal("1", await holder.StandardOutput.ReadLineAsync(timeout.Token));
            var row = HermesSessionDatabase.ReadOne(home, HermesPaths.DefaultProfileName, copy.SessionId)!;
            Assert.Contains(row.Session, cell => cell.Name == "title" && cell.Text == "title (copy)");
            Assert.Contains(Assert.Single(row.Messages), cell => cell.Name == "content" && cell.Text == "тест ' 你好\n");
            HermesSessionDatabase.Delete(home, HermesPaths.DefaultProfileName, copy.SessionId);
            await holder.StandardInput.WriteLineAsync("check");
            Assert.Equal("0", await holder.StandardOutput.ReadLineAsync(timeout.Token));
        }
        finally
        {
            holder.StandardInput.Close();
            if (!holder.WaitForExit(5000)) holder.Kill(entireProcessTree: true);
            Directory.Delete(home.Home, recursive: true);
        }
    }
}
