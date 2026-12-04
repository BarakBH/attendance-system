using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;
using static Attendance.UnitTests.TestTimestamps;

namespace Attendance.UnitTests.Application;

public sealed class AttendanceServiceTests
{
    private static readonly CurrentEmployee Employee = new(Guid.CreateVersion7(), Guid.CreateVersion7(), "user", EmployeeRole.Employee);

    [Fact]
    public async Task Clock_in_with_provider_failure_never_reaches_the_store()
    {
        var store = new FakeStore();
        var service = new AttendanceService(store, new FakeTimeSource(TimeErrors.ProviderUnavailable));

        var result = await service.ClockInAsync(Employee, CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.Equal(0, store.ClockInCalls);
    }

    [Fact]
    public async Task Clock_in_when_already_clocked_in_does_not_call_the_provider()
    {
        var time = new FakeTimeSource(At(Utc(2026, 12, 5, 8, 0)));
        var service = new AttendanceService(new FakeStore { HasOpenShift = true }, time);

        var result = await service.ClockInAsync(Employee, CancellationToken.None);

        Assert.Equal(AttendanceErrors.AlreadyClockedIn, result.Error);
        Assert.Equal(0, time.Calls);
    }

    [Fact]
    public async Task Clock_in_passes_the_provider_timestamp_unchanged_to_the_store()
    {
        var timestamp = At(Utc(2026, 12, 5, 8, 0, 1));
        var store = new FakeStore();
        var service = new AttendanceService(store, new FakeTimeSource(timestamp));

        var result = await service.ClockInAsync(Employee, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Same(timestamp, store.LastTimestamp);
        Assert.Equal(timestamp.UtcInstant, result.Value.ClockInUtc);
    }

    [Theory]
    [InlineData(ShiftState.NotFound, "attendance.shift_not_found")]
    [InlineData(ShiftState.Closed, "attendance.shift_already_closed")]
    public async Task Clock_out_precheck_failures_do_not_call_the_provider(ShiftState state, string expectedCode)
    {
        var time = new FakeTimeSource(At(Utc(2026, 12, 5, 16, 0)));
        var service = new AttendanceService(new FakeStore { ShiftState = state }, time);

        var result = await service.ClockOutAsync(Employee, Guid.CreateVersion7(), CancellationToken.None);

        Assert.Equal(expectedCode, result.Error!.Code);
        Assert.Equal(0, time.Calls);
    }

    [Fact]
    public async Task Clock_out_with_invalid_provider_response_never_reaches_the_store()
    {
        var store = new FakeStore { ShiftState = ShiftState.Open };
        var service = new AttendanceService(store, new FakeTimeSource(TimeErrors.InvalidProviderResponse));

        var result = await service.ClockOutAsync(Employee, Guid.CreateVersion7(), CancellationToken.None);

        Assert.Equal(TimeErrors.InvalidProviderResponse, result.Error);
        Assert.Equal(0, store.ClockOutCalls);
    }

    private sealed class FakeTimeSource : IExternalTimeSource
    {
        private readonly Result<AttendanceTimestamp> _result;

        public FakeTimeSource(AttendanceTimestamp timestamp) => _result = timestamp;

        public FakeTimeSource(DomainError error) => _result = error;

        public int Calls { get; private set; }

        public Task<Result<AttendanceTimestamp>> GetCurrentTimeAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_result);
        }
    }

    private sealed class FakeStore : IAttendanceStore
    {
        public bool HasOpenShift { get; init; }

        public ShiftState ShiftState { get; init; } = ShiftState.Open;

        public int ClockInCalls { get; private set; }

        public int ClockOutCalls { get; private set; }

        public AttendanceTimestamp? LastTimestamp { get; private set; }

        public Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) => Task.FromResult(HasOpenShift);

        public Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken) => Task.FromResult(ShiftState);

        public Task<Result<WorkShift>> ClockInAsync(Guid companyId, Guid employeeId, AttendanceTimestamp clockIn, CancellationToken cancellationToken)
        {
            ClockInCalls++;
            LastTimestamp = clockIn;
            return Task.FromResult<Result<WorkShift>>(WorkShift.Open(companyId, employeeId, clockIn, null).Value);
        }

        public Task<Result<WorkShift>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, AttendanceTimestamp clockOut, CancellationToken cancellationToken)
        {
            ClockOutCalls++;
            throw new NotSupportedException();
        }
    }
}
