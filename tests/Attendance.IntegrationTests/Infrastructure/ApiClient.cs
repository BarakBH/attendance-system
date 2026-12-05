using System.Net.Http.Json;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>
/// Browser-like API client: keeps cookies and sends the antiforgery token header on state-changing requests,
/// refreshing the token after login and logout exactly as the SPA does. Like the SPA, every Clock In / Clock Out
/// call is a new logical operation with a fresh <c>Idempotency-Key</c>, unless the test passes a specific key.
/// </summary>
public sealed class ApiClient(HttpClient http) : IDisposable
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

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

    /// <summary>Clock In with an explicit key (null: a fresh key).</summary>
    public Task<HttpResponseMessage> ClockInAsync(Guid? idempotencyKey = null) =>
        PostAsync("/api/attendance/me/clock-in", idempotencyKey: idempotencyKey);

    /// <summary>Clock Out of a shift with an explicit key (null: a fresh key).</summary>
    public Task<HttpResponseMessage> ClockOutAsync(Guid shiftId, Guid? idempotencyKey = null) =>
        PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out", idempotencyKey: idempotencyKey);

    /// <param name="idempotencyKey">Key for attendance mutations; a fresh one is generated when null.</param>
    /// <param name="configure">Lets a test replace headers (e.g. send a malformed or duplicated key).</param>
    public async Task<HttpResponseMessage> PostAsync(
        string url,
        object? body = null,
        bool includeAntiforgeryToken = true,
        Guid? idempotencyKey = null,
        Action<HttpRequestMessage>? configure = null)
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

        if (url.StartsWith("/api/attendance/me/", StringComparison.Ordinal))
        {
            request.Headers.Add(IdempotencyKeyHeader, (idempotencyKey ?? Guid.NewGuid()).ToString("D"));
        }

        configure?.Invoke(request);
        return await http.SendAsync(request);
    }

    public void Dispose() => http.Dispose();

    private sealed record TokenResponse(string RequestToken);
}
