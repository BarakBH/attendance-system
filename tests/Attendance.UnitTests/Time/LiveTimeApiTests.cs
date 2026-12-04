using Attendance.Application.Time;
using Attendance.Domain.Common;
using Attendance.Infrastructure.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.UnitTests.Time;

/// <summary>
/// Explicit smoke test against the real TimeAPI.io endpoint. Never part of the default test run
/// (Explicit = true). Run with: dotnet test tests/Attendance.UnitTests -- xUnit.Explicit=only
/// </summary>
public sealed class LiveTimeApiTests
{
    [Fact(Explicit = true)]
    [Trait("Category", "LiveProvider")]
    public async Task Real_provider_returns_valid_zurich_timestamp()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TimeProvider:BaseUrl"] = "https://timeapi.io" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddSingleton(TimeProvider.System); // diagnostics (skew logging) only
        services.AddExternalTimeSource();
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IExternalTimeSource>().GetCurrentTimeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(DateTimeKind.Utc, result.Value.UtcInstant.Kind);
        Assert.Equal((int)ZurichTime.OffsetAt(result.Value.UtcInstant).TotalSeconds, result.Value.UtcOffsetSeconds);
        Assert.Equal("timeapi.io", result.Value.Source);
    }
}
