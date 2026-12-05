using System.Diagnostics.Metrics;
using System.Net;
using Attendance.Api;
using Attendance.Application.Time;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Attendance.IntegrationTests;

/// <summary>
/// D15: every Clock In / Clock Out request produces exactly one <c>attendance.mutations</c> measurement with a
/// bounded outcome, measured through the real endpoints, authentication and SQL Server.
/// </summary>
[Collection(ApiFixtureDefinition.Name)]
public sealed class AttendanceMetricsTests(ApiFactory factory) : ApiTestBase(factory), IDisposable
{
    private static readonly string[] AllowedTags = ["operation", "outcome", "error.type"];

    private readonly MetricCollector<long> _collector =
        new(factory.Services.GetRequiredService<IMeterFactory>(), AttendanceMetrics.MeterName, AttendanceMetrics.MutationsInstrument);

    public void Dispose() => _collector.Dispose();

    private (string Operation, string Outcome, string? ErrorType)[] Measurements() =>
        _collector.GetMeasurementSnapshot().Select(m =>
        {
            Assert.Equal(1, m.Value);
            Assert.All(m.Tags.Keys, key => Assert.Contains(key, AllowedTags)); // never IDs, keys, emails or messages
            return ((string)m.Tags["operation"]!, (string)m.Tags["outcome"]!, m.Tags.TryGetValue("error.type", out var e) ? (string?)e : null);
        }).ToArray();

    [Fact]
    public async Task Recorded_replayed_and_rejected_requests_are_counted_by_outcome()
    {
        var (client, _) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var inKey = Guid.NewGuid();

        var shiftId = await ClockInAsync(client, inKey);
        using (var replay = await client.ClockInAsync(inKey))
        {
            Assert.True(IsReplay(replay));
        }

        using (var conflict = await client.ClockInAsync())
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        await ClockOutAsync(client, shiftId);
        using (var invalidKey = await client.PostAsync($"/api/attendance/me/shifts/{shiftId}/clock-out", configure: r => r.Headers.Remove(ApiClient.IdempotencyKeyHeader)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidKey.StatusCode);
        }

        Assert.Equal(
            [
                ("clock_in", "recorded", null),
                ("clock_in", "replayed", null),
                ("clock_in", "rejected", "attendance.already_clocked_in"),
                ("clock_out", "recorded", null),
                ("clock_out", "rejected", "request.idempotency_key_invalid"),
            ],
            Measurements());
    }

    [Fact]
    public async Task Provider_failures_are_distinguished_from_business_rejections()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        Time.FailWith(TimeErrors.ProviderUnavailable);

        using var response = await client.ClockInAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([("clock_in", "provider_failure", "time.provider_unavailable")], Measurements());
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    [Fact]
    public async Task A_request_abandoned_by_the_client_is_counted_as_cancelled_and_records_nothing()
    {
        var (client, employee) = await SignInNewAsync(await Factory.CreateCompanyAsync());
        var reachedProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Time.BeforeReturn(async ct =>
        {
            reachedProvider.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // held until the request is aborted
        });

        using var cts = new CancellationTokenSource();
        var request = client.Http.SendAsync(NewClockIn(client), cts.Token);
        await reachedProvider.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await _collector.WaitForMeasurementsAsync(1, TimeSpan.FromSeconds(10));
        Assert.Equal([("clock_in", "cancelled", null)], Measurements());
        Assert.Empty(await ShiftsOfAsync(employee.Id));
    }

    private static HttpRequestMessage NewClockIn(ApiClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/attendance/me/clock-in");
        request.Headers.Add("X-XSRF-TOKEN", client.AntiforgeryToken);
        request.Headers.Add(ApiClient.IdempotencyKeyHeader, Guid.NewGuid().ToString("D"));
        return request;
    }
}
