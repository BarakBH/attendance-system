using System.Net.Http.Json;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>
/// Browser-like API client: keeps cookies and sends the antiforgery token header on state-changing requests,
/// refreshing the token after login and logout exactly as the SPA does.
/// </summary>
public sealed class ApiClient(HttpClient http) : IDisposable
{
    public string? AntiforgeryToken { get; set; }

    public HttpClient Http => http;

    public async Task RefreshAntiforgeryTokenAsync()
    {
        var response = await http.GetFromJsonAsync<TokenResponse>("/api/auth/antiforgery");
        AntiforgeryToken = response!.RequestToken;
    }

    public async Task<HttpResponseMessage> LoginAsync(string email, string password)
    {
        await RefreshAntiforgeryTokenAsync();
        var response = await PostAsync("/api/auth/login", new { email, password });
        await RefreshAntiforgeryTokenAsync();
        return response;
    }

    public async Task<HttpResponseMessage> LogoutAsync()
    {
        var response = await PostAsync("/api/auth/logout");
        await RefreshAntiforgeryTokenAsync();
        return response;
    }

    public Task<HttpResponseMessage> GetAsync(string url) => http.GetAsync(new Uri(url, UriKind.Relative));

    public async Task<HttpResponseMessage> PostAsync(string url, object? body = null, bool includeAntiforgeryToken = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (includeAntiforgeryToken && AntiforgeryToken is not null)
        {
            request.Headers.Add("X-XSRF-TOKEN", AntiforgeryToken);
        }

        return await http.SendAsync(request);
    }

    public void Dispose() => http.Dispose();

    private sealed record TokenResponse(string RequestToken);
}
