using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Attendance.IntegrationTests.Infrastructure;

/// <summary>
/// Test-only EF Core command interceptor (registered by <see cref="ApiFactory"/>) used to make race and failure
/// scenarios deterministic: hold the next command carrying a query tag at a gate, or fail the next matching command
/// <em>after</em> SQL Server executed it (so the surrounding transaction must roll it back). One-shot and reset per test.
/// </summary>
public sealed class TestCommandInterceptor : DbCommandInterceptor
{
    private string? _holdTag;
    private Func<CancellationToken, Task>? _holdHook;
    private string? _failAfterFragment;

    public void Reset()
    {
        Volatile.Write(ref _holdHook, null);
        Volatile.Write(ref _holdTag, null);
        Volatile.Write(ref _failAfterFragment, null);
    }

    /// <summary>The next command whose text contains <paramref name="tag"/> runs <paramref name="hook"/> before executing.</summary>
    public void HoldNextTagged(string tag, Func<CancellationToken, Task> hook)
    {
        Volatile.Write(ref _holdTag, tag);
        Volatile.Write(ref _holdHook, hook);
    }

    /// <summary>The next command whose text contains <paramref name="fragment"/> throws after it has been executed.</summary>
    public void FailAfterNext(string fragment) => Volatile.Write(ref _failAfterFragment, fragment);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await HoldIfTaggedAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await HoldIfTaggedAsync(command, cancellationToken);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        FailIfMatching(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        FailIfMatching(command);
        return ValueTask.FromResult(result);
    }

    private void FailIfMatching(DbCommand command)
    {
        var fragment = Volatile.Read(ref _failAfterFragment);
        if (fragment is not null
            && command.CommandText.Contains(fragment, StringComparison.Ordinal)
            && Interlocked.CompareExchange(ref _failAfterFragment, null, fragment) == fragment)
        {
            throw new InvalidOperationException($"Injected test failure after executing a command containing '{fragment}'.");
        }
    }

    private async Task HoldIfTaggedAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var tag = Volatile.Read(ref _holdTag);
        if (tag is null || !command.CommandText.Contains(tag, StringComparison.Ordinal))
        {
            return;
        }

        var hook = Interlocked.Exchange(ref _holdHook, null);
        if (hook is not null)
        {
            Volatile.Write(ref _holdTag, null);
            await hook(cancellationToken);
        }
    }
}
