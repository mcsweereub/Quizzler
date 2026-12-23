using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Quizzler.Data;
using Quizzler.Web;

namespace Quizzler.Tests.Web;

/// <summary>The MyHub backend end to end: a real loopback server on a free port, with a scratch database.</summary>
public sealed class ServerTests : IAsyncLifetime
{
    private const string Token = "test-token-0123456789abcdef";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quizzler-web-test-{Guid.NewGuid():N}.db");
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        StudyHostTests.Import(QuizDatabase.Open(_path), StudyHostTests.Concept("t-0001"));
        _app = QuizzlerServer.Build(new ServerOptions(0, _path, null, Token, []));
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        File.Delete(_path);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? token = Token)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Add(HubContract.TokenHeader, token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    [Fact]
    public async Task Health_needs_no_token_and_names_the_app()
    {
        var health = await _http.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("ok", health.GetProperty("status").GetString());
        Assert.Equal("quizzler", health.GetProperty("app").GetString());
    }

    [Fact]
    public async Task The_api_needs_the_token_in_the_header()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, "/api/state", token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, "/api/state", token: "wrong-token-0123456789"))).StatusCode);
        // Never accepted in the URL.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, $"/api/state?token={Token}", token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Request(HttpMethod.Get, "/api/state"))).StatusCode);
    }

    [Fact]
    public async Task A_non_loopback_host_is_refused()
    {
        var request = Request(HttpMethod.Get, "/health");
        request.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await _http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task The_page_shell_is_served_without_the_token_with_security_headers()
    {
        var page = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("/app.js", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());

        foreach (var file in new[] { "/app.js", "/hub-kit.css", "/app.css", "/favicon.svg" })
            Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync(file)).StatusCode);

        var api = await _http.SendAsync(Request(HttpMethod.Get, "/api/state"));
        Assert.Equal("no-store", api.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task A_full_answer_round_trip_and_readable_errors()
    {
        var started = await Send("/api/session/start", new { filter = (object?)null });
        Assert.Equal("question", started.GetProperty("phase").GetString());
        var options = started.GetProperty("question").GetProperty("options").EnumerateArray().Select(o => o.GetString()).ToList();

        var stale = await _http.SendAsync(Request(HttpMethod.Post, "/api/answer/choice", new { questionId = "nope", index = 0 }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var error = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("current one", error.GetProperty("error").GetProperty("message").GetString());

        var feedback = await Send("/api/answer/choice", new { questionId = "t-0001", index = options.IndexOf("sealed") });
        Assert.Equal("correct", feedback.GetProperty("feedback").GetProperty("state").GetString());

        var finished = await Send("/api/complete", new { questionId = "t-0001", outcome = "easy" });
        Assert.Equal("finished", finished.GetProperty("phase").GetString());

        var stats = await _http.SendAsync(Request(HttpMethod.Get, "/api/stats"));
        Assert.Equal(1, (await stats.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("answeredToday").GetInt32());
    }

    private async Task<JsonElement> Send(string path, object body)
    {
        var response = await _http.SendAsync(Request(HttpMethod.Post, path, body));
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}

public sealed class HubContractTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.1:5000", true)]
    [InlineData("localhost:80", true)]
    [InlineData("[::1]:80", true)]
    [InlineData("127.0.0.1.attacker.example", false)]
    [InlineData("attacker.example", false)]
    [InlineData("", false)]
    public void Only_loopback_hosts_are_allowed(string host, bool allowed) => Assert.Equal(allowed, HubContract.IsLoopbackHost(host));

    [Fact]
    public void Origins_must_be_http_loopback()
    {
        var origins = HubContract.ParseOrigins("http://127.0.0.1:47600, https://localhost:1/, http://evil.example, file:///c:/x, http://127.0.0.1:1/path");
        Assert.Equal(["http://127.0.0.1:47600", "https://localhost:1"], origins);
        Assert.Empty(HubContract.ParseOrigins(""));
    }

    [Fact]
    public void Tokens_compare_exactly()
    {
        Assert.True(HubContract.TokenMatches("abcdefghijklmnop", "abcdefghijklmnop"));
        Assert.False(HubContract.TokenMatches("abcdefghijklmnoq", "abcdefghijklmnop"));
        Assert.False(HubContract.TokenMatches(null, "abcdefghijklmnop"));
        Assert.True(HubContract.NewToken().Length >= HubContract.MinTokenLength);
    }

    [Fact]
    public async Task Health_reports_the_app_id_the_manifest_uses()
    {
        var path = Path.Combine(Path.GetTempPath(), $"quizzler-web-test-{Guid.NewGuid():N}.db");
        try
        {
            await using (var app = QuizzlerServer.Build(new ServerOptions(0, path, null, "test-token-0123456789abcdef", [], "quizzler-dev")))
            {
                await app.StartAsync();
                using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
                var health = await http.GetFromJsonAsync<JsonElement>("/health");
                Assert.Equal("quizzler-dev", health.GetProperty("app").GetString());
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_short_token_is_refused() =>
        Assert.Throws<ArgumentException>(() => QuizzlerServer.Build(new ServerOptions(0, Path.Combine(Path.GetTempPath(), $"q-{Guid.NewGuid():N}.db"), null, "short", [])));
}
