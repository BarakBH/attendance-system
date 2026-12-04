using Microsoft.AspNetCore.Identity;

namespace Attendance.Infrastructure.Identity;

/// <summary>Credentials only. Company membership, role and active state live on <c>Employee</c>.</summary>
public sealed class ApplicationUser : IdentityUser
{
}
