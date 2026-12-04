namespace Attendance.Domain.Companies;

/// <summary>A tenant. Companies are provisioned out of band (development seed) and never deleted.</summary>
public sealed class Company
{
    private Company() { }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = string.Empty;

    /// <summary>Audit metadata (server clock); not an attendance timestamp.</summary>
    public DateTime CreatedAtUtc { get; private set; }

    public static Company Create(string name, DateTime createdAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new Company { Id = Guid.CreateVersion7(), Name = name.Trim(), CreatedAtUtc = createdAtUtc };
    }
}
