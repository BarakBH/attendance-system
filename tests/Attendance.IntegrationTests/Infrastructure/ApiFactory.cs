using Attendance.Application.Time;
using Attendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.MsSql;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>
/// Hosts the real API against a disposable SQL Server 2022 container. Runs in the "Testing" environment:
/// no demo seed, production cookie policy (Secure=Always; tests use an https base address).
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public string ConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        await _sql.StartAsync();
        ConnectionString = new SqlConnectionStringBuilder(_sql.GetConnectionString()) { InitialCatalog = "AttendanceTests" }.ConnectionString;
        StartHost();
    }

    /// <summary>Starts the host, which applies migrations. In-memory TestServer by default.</summary>
    protected virtual void StartHost() => _ = Server;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Attendance", ConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Seed:Enabled", "false");
        builder.UseSetting("RateLimiting:LoginPermitsPerMinute", "100000");

        // Deterministic tests never call the real provider (see the explicit LiveProvider smoke test).
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IExternalTimeSource>();
            services.AddSingleton<IExternalTimeSource>(Time);
            services.ConfigureDbContext<AttendanceDbContext>(options => options.AddInterceptors(Commands));
        });
    }

    public FakeExternalTimeSource Time { get; } = new();

    /// <summary>Test-only command interceptor for deterministic race and rollback scenarios.</summary>
    public TestCommandInterceptor Commands { get; } = new();

    public ApiClient CreateApiClient() =>
        new(CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        }));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _sql.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

[CollectionDefinition(Name)]
public sealed class ApiFixtureDefinition : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
