using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Attendance.Infrastructure.Identity;
using Attendance.Infrastructure.Persistence;
using Attendance.Infrastructure.Time;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Attendance.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Attendance";

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. Set it with " +
                $"'dotnet user-secrets set \"ConnectionStrings:{ConnectionStringName}\" \"...\" --project src/Attendance.Api' " +
                $"or the environment variable 'ConnectionStrings__{ConnectionStringName}' (see README).");
        }

        // No retrying execution strategy: attendance operations use explicit, short transactions
        // whose outcome must not be replayed implicitly.
        services.AddDbContext<AttendanceDbContext>(options => options.UseSqlServer(connectionString));

        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequiredLength = 10;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<AttendanceDbContext>()
            .AddSignInManager();

        // Audit metadata only (CreatedAtUtc etc.). Attendance timestamps come exclusively from IExternalTimeSource.
        services.AddSingleton(TimeProvider.System);

        services.AddScoped<IEmployeeProvisioner, EmployeeProvisioner>();
        services.AddScoped<AccountService>();
        services.AddScoped<IAttendanceStore, AttendanceStore>();
        services.AddScoped<IAttendanceQueries, AttendanceQueries>();
        services.AddScoped<IEmployeeDirectory, EmployeeDirectory>();
        services.AddExternalTimeSource();
        services.AddScoped<DevelopmentDataSeeder>();
        services.AddOptions<SeedOptions>().BindConfiguration(SeedOptions.SectionName);

        return services;
    }

    /// <summary>Applies migrations when explicitly enabled and seeds demo data in Development only.</summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, IConfiguration configuration, IHostEnvironment environment, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();

        if (configuration.GetValue<bool>("Database:MigrateOnStartup"))
        {
            var db = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
            await db.Database.MigrateAsync(cancellationToken);
        }

        if (environment.IsDevelopment() && configuration.GetValue<bool>($"{SeedOptions.SectionName}:Enabled"))
        {
            await scope.ServiceProvider.GetRequiredService<DevelopmentDataSeeder>().SeedAsync(cancellationToken);
        }
    }
}
