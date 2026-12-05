using Attendance.Application.Abstractions;
using Attendance.Application.Attendance;
using Attendance.Application.Time;
using Attendance.Domain.Attendance;
using Attendance.Domain.Common;
using Attendance.Domain.Employees;
using static Attendance.UnitTests.TestTimestamps;

namespace Attendance.UnitTests.Application;

/// <summary>
/// Decision table of the Clock In / Clock Out use cases (DECISIONS D1), against a scripted store: which path calls
/// the provider, which answers come from the ledger, and that no conflict is returned without resolving the key under lock.
/// </summary>
public sealed class AttendanceServiceTests
{
    private static readonly CurrentEmployee Employee = new(Guid.CreateVersion7(), Guid.CreateVersion7(), "user", EmployeeRole.Employee);
    private static readonly Guid Key = Guid.NewGuid();

    [Fact]
    public async Task Clock_in_with_provider_failure_never_reaches_the_store_write()
    {
        var store = new ScriptedStore();
        var service = new AttendanceService(store, new FakeTimeSource(TimeErrors.ProviderUnavailable));

        var result = await service.ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.Equal(TimeErrors.ProviderUnavailable, result.Error);
        Assert.Equal(0, store.ClockInCalls);
        Assert.Equal(2, store.LockFreeLookups); // initial lookup + final lookup after the provider failure
    }

    [Fact]
    public async Task Clock_in_passes_the_provider_timestamp_unchanged_to_the_store()
    {
        var timestamp = At(Utc(2026, 12, 5, 8, 0, 1));
        var store = new ScriptedStore();
        var service = new AttendanceService(store, new FakeTimeSource(timestamp));

        var result = await service.ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.Replayed);
        Assert.Same(timestamp, store.LastTimestamp);
        Assert.Equal(Key, store.LastKey);
        Assert.Equal(timestamp.UtcInstant, result.Value.Shift.ClockInUtc);
    }

    [Fact]
    public async Task Committed_key_is_replayed_without_calling_the_provider_or_writing()
    {
        var store = new ScriptedStore();
        var shift = store.AddShift();
        store.LockFreeLedger = new AttendanceRequestRecord(AttendanceOperation.ClockIn, shift.Id);
        var time = new FakeTimeSource(TimeErrors.ProviderUnavailable); // a replay must not need the provider

        var result = await new AttendanceService(store, time).ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.True(result.Value.Replayed);
        Assert.Equal(shift.Id, result.Value.Shift.Id);
        Assert.Equal(0, time.Calls);
        Assert.Equal(0, store.ClockInCalls);
    }

    [Theory]
    [InlineData(AttendanceOperation.ClockOut)] // key used for Clock Out, now sent to Clock In
    public async Task Key_reused_for_a_different_operation_is_rejected(AttendanceOperation committedOperation)
    {
        var store = new ScriptedStore();
        var shift = store.AddShift();
        store.LockFreeLedger = new AttendanceRequestRecord(committedOperation, shift.Id);
        var time = new FakeTimeSource(At(Utc(2026, 12, 5, 8, 0)));

        var result = await new AttendanceService(store, time).ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.Equal(AttendanceErrors.IdempotencyKeyReused, result.Error);
        Assert.Equal(0, time.Calls);
    }

    [Fact]
    public async Task Clock_out_key_reused_for_a_different_shift_is_rejected()
    {
        var store = new ScriptedStore();
        var first = store.AddShift();
        store.LockFreeLedger = new AttendanceRequestRecord(AttendanceOperation.ClockOut, first.Id);

        var result = await new AttendanceService(store, new FakeTimeSource(At(Utc(2026, 12, 5, 16, 0))))
            .ClockOutAsync(Employee, Guid.CreateVersion7(), Key, CancellationToken.None);

        Assert.Equal(AttendanceErrors.IdempotencyKeyReused, result.Error);
    }

    [Fact]
    public async Task Pre_check_conflict_without_committed_key_is_answered_only_after_lock_resolution()
    {
        var store = new ScriptedStore { HasOpenShift = true };
        var time = new FakeTimeSource(At(Utc(2026, 12, 5, 8, 0)));

        var result = await new AttendanceService(store, time).ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.Equal(AttendanceErrors.AlreadyClockedIn, result.Error);
        Assert.Equal(1, store.LockedLookups);
        Assert.Equal(0, time.Calls);
    }

    [Fact]
    public async Task Race_same_key_committed_between_lookup_and_pre_check_is_replayed_not_409()
    {
        // Request B: lock-free lookup misses; request A (same key) commits; B's pre-check then sees A's open shift.
        var store = new ScriptedStore { HasOpenShift = true };
        var shiftOfA = store.AddShift();
        store.LockedLedger = new AttendanceRequestRecord(AttendanceOperation.ClockIn, shiftOfA.Id);

        var result = await new AttendanceService(store, new FakeTimeSource(At(Utc(2026, 12, 5, 8, 0))))
            .ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.Replayed);
        Assert.Equal(shiftOfA.Id, result.Value.Shift.Id);
    }

    [Theory]
    [InlineData(ShiftState.NotFound, "attendance.shift_not_found")]
    [InlineData(ShiftState.Closed, "attendance.shift_already_closed")]
    public async Task Clock_out_pre_check_failures_resolve_under_lock_and_do_not_call_the_provider(ShiftState state, string expectedCode)
    {
        var store = new ScriptedStore { ShiftState = state };
        var time = new FakeTimeSource(At(Utc(2026, 12, 5, 16, 0)));

        var result = await new AttendanceService(store, time).ClockOutAsync(Employee, Guid.CreateVersion7(), Key, CancellationToken.None);

        Assert.Equal(expectedCode, result.Error!.Code);
        Assert.Equal(1, store.LockedLookups);
        Assert.Equal(0, time.Calls);
    }

    [Fact]
    public async Task Provider_failure_replays_a_same_key_request_that_committed_meanwhile()
    {
        var store = new ScriptedStore();
        var shift = store.AddShift();
        store.LedgerAfterFirstLookup = new AttendanceRequestRecord(AttendanceOperation.ClockIn, shift.Id);

        var result = await new AttendanceService(store, new FakeTimeSource(TimeErrors.ProviderUnavailable))
            .ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.True(result.Value.Replayed);
        Assert.Equal(shift.Id, result.Value.Shift.Id);
    }

    [Fact]
    public async Task Store_reporting_an_already_committed_key_is_replayed()
    {
        var store = new ScriptedStore();
        var shift = store.AddShift();
        store.WriteResult = AttendanceWrite.AlreadyCommitted(new AttendanceRequestRecord(AttendanceOperation.ClockIn, shift.Id));

        var result = await new AttendanceService(store, new FakeTimeSource(At(Utc(2026, 12, 5, 8, 0))))
            .ClockInAsync(Employee, Key, CancellationToken.None);

        Assert.True(result.Value.Replayed);
        Assert.Equal(shift.Id, result.Value.Shift.Id);
    }

    [Fact]
    public async Task Clock_out_with_invalid_provider_response_never_reaches_the_store_write()
    {
        var store = new ScriptedStore { ShiftState = ShiftState.Open };
        var service = new AttendanceService(store, new FakeTimeSource(TimeErrors.InvalidProviderResponse));

        var result = await service.ClockOutAsync(Employee, Guid.CreateVersion7(), Key, CancellationToken.None);

        Assert.Equal(TimeErrors.InvalidProviderResponse, result.Error);
        Assert.Equal(0, store.ClockOutCalls);
    }

    [Theory]
    [InlineData(AttendanceOperation.ClockIn, AttendanceOperation.ClockIn, false, true)]
    [InlineData(AttendanceOperation.ClockOut, AttendanceOperation.ClockOut, true, true)]
    [InlineData(AttendanceOperation.ClockOut, AttendanceOperation.ClockOut, false, false)]
    [InlineData(AttendanceOperation.ClockIn, AttendanceOperation.ClockOut, true, false)]
    [InlineData(AttendanceOperation.ClockOut, AttendanceOperation.ClockIn, true, false)]
    public void Compatibility_rule(AttendanceOperation committed, AttendanceOperation requested, bool sameShift, bool expected)
    {
        var shiftId = Guid.CreateVersion7();
        var target = sameShift ? shiftId : Guid.CreateVersion7();

        Assert.Equal(expected, AttendanceService.IsCompatible(new AttendanceRequestRecord(committed, shiftId), requested, requested == AttendanceOperation.ClockIn ? null : target));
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

    private sealed class ScriptedStore : IAttendanceStore
    {
        private readonly Dictionary<Guid, WorkShift> _shifts = [];

        public bool HasOpenShift { get; init; }

        public ShiftState ShiftState { get; init; } = ShiftState.Open;

        /// <summary>What the lock-free ledger lookup returns.</summary>
        public AttendanceRequestRecord? LockFreeLedger { get; set; }

        /// <summary>What the lookup under the employee lock returns.</summary>
        public AttendanceRequestRecord? LockedLedger { get; set; }

        /// <summary>Simulates a same-key commit by another request after the first lock-free lookup.</summary>
        public AttendanceRequestRecord? LedgerAfterFirstLookup { get; set; }

        public AttendanceWrite? WriteResult { get; set; }

        public int LockFreeLookups { get; private set; }

        public int LockedLookups { get; private set; }

        public int ClockInCalls { get; private set; }

        public int ClockOutCalls { get; private set; }

        public AttendanceTimestamp? LastTimestamp { get; private set; }

        public Guid? LastKey { get; private set; }

        public WorkShift AddShift()
        {
            var shift = WorkShift.Open(Employee.CompanyId, Employee.EmployeeId, At(Utc(2026, 12, 5, 7, 0)), null).Value;
            _shifts[shift.Id] = shift;
            return shift;
        }

        public Task<AttendanceRequestRecord?> FindRequestAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken)
        {
            LockFreeLookups++;
            var result = LockFreeLookups > 1 && LedgerAfterFirstLookup is not null ? LedgerAfterFirstLookup : LockFreeLedger;
            return Task.FromResult(result);
        }

        public Task<AttendanceRequestRecord?> FindRequestUnderLockAsync(Guid companyId, Guid employeeId, Guid requestKey, CancellationToken cancellationToken)
        {
            LockedLookups++;
            return Task.FromResult(LockedLedger);
        }

        public Task<bool> HasOpenShiftAsync(Guid companyId, Guid employeeId, CancellationToken cancellationToken) => Task.FromResult(HasOpenShift);

        public Task<ShiftState> GetShiftStateAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken) => Task.FromResult(ShiftState);

        public Task<WorkShift?> GetShiftAsync(Guid companyId, Guid employeeId, Guid shiftId, CancellationToken cancellationToken) =>
            Task.FromResult(_shifts.GetValueOrDefault(shiftId));

        public Task<Result<AttendanceWrite>> ClockInAsync(Guid companyId, Guid employeeId, Guid requestKey, AttendanceTimestamp clockIn, CancellationToken cancellationToken)
        {
            ClockInCalls++;
            LastTimestamp = clockIn;
            LastKey = requestKey;
            var write = WriteResult ?? AttendanceWrite.Recorded(WorkShift.Open(companyId, employeeId, clockIn, null).Value);
            return Task.FromResult<Result<AttendanceWrite>>(write);
        }

        public Task<Result<AttendanceWrite>> ClockOutAsync(Guid companyId, Guid employeeId, Guid shiftId, Guid requestKey, AttendanceTimestamp clockOut, CancellationToken cancellationToken)
        {
            ClockOutCalls++;
            throw new NotSupportedException();
        }
    }
}
