using CodexHistorySync.Web;

if (args is ["--health-check"])
{
    try
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
        using var response = await http.GetAsync("http://127.0.0.1:8080/healthz");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        return 1;
    }
}

try
{
    await using var app = WebReaderApplication.Build(args);
    await app.RunAsync();
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Web session reader failed to start ({exception.GetType().Name}). Check configuration.");
    return 1;
}
