using Attendance.Application.Attendance;
using Attendance.Application.Employees;
using Microsoft.Extensions.DependencyInjection;

namespace Attendance.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<AttendanceService>();
        services.AddScoped<EmployeeAdminService>();
        return services;
    }
}
