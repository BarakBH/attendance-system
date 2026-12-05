using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Attendance.Application.Time;
using Attendance.Infrastructure.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Attendance.UnitTests.Time;

/// <summary>
/// Builds the production TimeAPI.io client registration (typed HttpClient + resilience pipeline + options)
/// with a stub primary handler, so retries, timeouts and validation are exercised exactly as configured.
/// </summary>
internal sealed class TimeSourceHarness : IDisposable
{
    private readonly ServiceProvider _provider;

    public TimeSourceHarness(
        Func<int, CancellationToken, Task<HttpResponseMessage>> respond,
        DateTimeOffset? serverNow = null,
        Dictionary<string, string?>? settings = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TimeProvider:BaseUrl"] = "https://timeapi.test",
                ["TimeProvider:AttemptTimeout"] = "00:00:00.500",
                ["TimeProvider:TotalTimeout"] = "00:00:01.500",
                ["TimeProvider:MaxRetries"] = "1",
                ["TimeProvider:RetryDelay"] = "00:00:00.010",
            }.Concat(settings ?? []).ToDictionary(kv => kv.Key, kv => kv.Value))
            .Build();

        Handler = new StubHandler(respond);
        var handler = Handler;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging(b => b.AddProvider(Logs).SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(serverNow ?? new DateTimeOffset(2026, 12, 5, 7, 10, 22, TimeSpan.Zero)));
        services.AddExternalTimeSource().ConfigurePrimaryHttpMessageHandler(() => handler);
        _provider = services.BuildServiceProvider();
    }

    public StubHandler Handler { get; }

    public CapturingLoggerProvider Logs { get; } = new();

    public IServiceProvider Services => _provider;

    public IExternalTimeSource Source => _provider.GetRequiredService<IExternalTimeSource>();

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static string ZoneBody(string dateTime, int offsetSeconds, string timezone = "Europe/Zurich") =>
        $$"""{"date_time":"{{dateTime}}","date":"x","time":"x","day_of_week":"x","dst_active":false,"timezone":"{{timezone}}","utc_offset_seconds":{{offsetSeconds}}}""";

    public void Dispose() => _provider.Dispose();

    internal sealed class StubHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            return respond(Interlocked.Increment(ref _calls), cancellationToken);
        }
    }

    internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>Response body that never finishes within the test's timeout (simulates a stalled body stream).</summary>
    internal sealed class StallingContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await Task.Delay(TimeSpan.FromSeconds(30));

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
