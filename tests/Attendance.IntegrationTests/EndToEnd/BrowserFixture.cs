using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Attendance.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Attendance.IntegrationTests.EndToEnd;

/// <summary>
/// The real API on Kestrel over HTTPS (an in-memory, self-signed loopback certificate), serving the compiled SPA from
/// <c>frontend/dist</c> through the production static hosting (D17). Everything else is the integration-test host:
/// Testcontainers SQL Server, the Testing environment with the production cookie policy (Secure=Always), and the
/// test-only fake time source. The real time provider is never called.
/// </summary>
public sealed class BrowserApiFactory : ApiFactory
{
    public string BaseUrl { get; private set; } = string.Empty;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseWebRoot(BrowserFixture.FrontendDist());
    }

    protected override void StartHost()
    {
        var certificate = CreateLoopbackCertificate();
        UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        StartServer();
        BaseUrl = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    private static X509Certificate2 CreateLoopbackCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        // Re-import so the private key is usable by SChannel on Windows.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }
}

/// <summary>
/// One browser host and one headless Chromium for the whole E2E collection; each test uses a fresh context.
/// Started lazily by the first test that actually runs: xUnit creates collection fixtures even when every test in the
/// collection is explicit and therefore not run, and the default test run must not start SQL Server or Chromium.
/// </summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private IPlaywright? _playwright;
    private bool _started;

    public BrowserApiFactory Host { get; } = new();

    public IBrowser Browser { get; private set; } = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async Task EnsureStartedAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            if (!_started)
            {
                await StartAsync();
                _started = true;
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task StartAsync()
    {
        // Installs Chromium on first use (no-op when present; CI installs it with system dependencies beforehand).
        var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Playwright browser installation failed with exit code {exitCode}.");
        }

        await Host.InitializeAsync();
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
    }

    public async ValueTask DisposeAsync()
    {
        if (Browser is not null)
        {
            await Browser.DisposeAsync();
        }

        _playwright?.Dispose();
        await Host.DisposeAsync();
        _startLock.Dispose();
    }

    /// <summary>The compiled SPA (<c>npm run build</c>); the suite fails fast with instructions if it is missing.</summary>
    public static string FrontendDist()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Attendance.slnx")))
        {
            directory = directory.Parent;
        }

        var dist = directory is null ? null : Path.Combine(directory.FullName, "frontend", "dist");
        if (dist is null || !File.Exists(Path.Combine(dist, "index.html")))
        {
            throw new InvalidOperationException("frontend/dist/index.html not found. Build the SPA first: cd frontend && npm ci && npm run build");
        }

        return dist;
    }
}

[CollectionDefinition(Name)]
public sealed class BrowserFixtureDefinition : ICollectionFixture<BrowserFixture>
{
    public const string Name = "e2e";
}
