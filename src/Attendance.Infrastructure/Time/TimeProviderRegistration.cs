using System.Net;
using Attendance.Application.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace Attendance.Infrastructure.Time;

public static class TimeProviderRegistration
{
    /// <summary>
    /// Registers the TimeAPI.io typed client with bounded resilience: per-attempt timeout and a small number
    /// of jittered retries for transient failures. The overall operation bound is enforced by the client itself.
    /// </summary>
    public static IHttpClientBuilder AddExternalTimeSource(this IServiceCollection services)
    {
        services.AddOptions<TimeProviderOptions>()
            .BindConfiguration(TimeProviderOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMetrics();
        services.TryAddSingleton<TimeProviderMetrics>();

        var builder = services.AddHttpClient<IExternalTimeSource, TimeApiIoTimeSource>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<TimeProviderOptions>>().Value;
            client.BaseAddress = options.BaseUrl;
            client.Timeout = options.TotalTimeout + TimeSpan.FromSeconds(1); // safety net; the client enforces TotalTimeout
            client.MaxResponseContentBufferSize = 64 * 1024;
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AttendanceSystem/1.0");
        });

        builder.AddResilienceHandler("time-provider", (pipeline, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<TimeProviderOptions>>().Value;

            if (options.MaxRetries > 0)
            {
                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = options.MaxRetries,
                    Delay = options.RetryDelay,
                    BackoffType = DelayBackoffType.Constant,
                    UseJitter = true,
                    // Do not wait for long Retry-After values; the total timeout bounds the operation anyway.
                    ShouldRetryAfterHeader = false,
                    ShouldHandle = args => ValueTask.FromResult(IsTransient(args.Outcome)),
                });
            }

            pipeline.AddTimeout(options.AttemptTimeout);
        });

        return builder;
    }

    private static bool IsTransient(Outcome<HttpResponseMessage> outcome) =>
        outcome.Exception is HttpRequestException or Polly.Timeout.TimeoutRejectedException
        || outcome.Result is { } response
            && ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
}
