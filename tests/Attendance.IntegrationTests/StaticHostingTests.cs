using System.Net;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Attendance.IntegrationTests;

/// <summary>
/// Same-origin hosting of the compiled SPA (DECISIONS D17), against a temporary web root that mimics Vite's output:
/// cache policy, Content-Security-Policy, and no SPA fallback (unknown paths, especially under /api, stay 404 problems).
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
public sealed class StaticHostingTests : IDisposable
{
    private const string IndexHtml = "<!doctype html><html><body><div id=\"root\"></div><script type=\"module\" src=\"/assets/index-abc123.js\"></script></body></html>";

    private readonly string _webRoot = Directory.CreateTempSubdirectory("attendance-wwwroot-").FullName;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;

    public StaticHostingTests(ApiFactory factory)
    {
        Directory.CreateDirectory(Path.Combine(_webRoot, "assets"));
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), IndexHtml);
        File.WriteAllText(Path.Combine(_webRoot, "assets", "index-abc123.js"), "export {};");

        _host = factory.WithWebHostBuilder(builder => builder.UseWebRoot(_webRoot));
        _client = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    [Fact]
    public async Task Root_serves_index_html_that_is_revalidated_and_protected_by_csp()
    {
        using var response = await _client.GetAsync(new Uri("/", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<div id=\"root\">", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(response.Headers.CacheControl?.NoCache);
        var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hashed_assets_are_cached_immutably()
    {
        using var response = await _client.GetAsync(new Uri("/assets/index-abc123.js", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("/api/does-not-exist")]
    [InlineData("/api/attendance/me/unknown")]
    public async Task Unknown_api_routes_return_problem_details_not_the_spa(string path)
    {
        using var response = await _client.GetAsync(new Uri(path, UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("<div id=\"root\">", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Unknown_non_api_paths_are_not_rewritten_to_the_spa()
    {
        using var response = await _client.GetAsync(new Uri("/employees/123", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Api_responses_carry_no_csp_and_are_not_stored()
    {
        using var response = await _client.GetAsync(new Uri("/api/auth/antiforgery", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        Directory.Delete(_webRoot, recursive: true);
    }
}
