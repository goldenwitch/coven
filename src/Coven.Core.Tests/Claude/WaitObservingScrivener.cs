// SPDX-License-Identifier: BUSL-1.1

using Coven.Agents.Claude;

namespace Coven.Core.Tests.Claude;

/// <summary>
/// Delegates to an inner journal and completes <see cref="ToolResultWaitsRegistered"/> once the expected number of
/// <see cref="ClaudeToolResult"/> waits are in flight at the same time.
/// </summary>
internal sealed class WaitObservingScrivener(IScrivener<ClaudeEntry> inner, int expectedConcurrentWaits) : IScrivener<ClaudeEntry>
{
    private readonly IScrivener<ClaudeEntry> _inner = inner;
    private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _inFlight;

    public Task ToolResultWaitsRegistered => _registered.Task;

    public Task<long> WriteAsync(ClaudeEntry entry, CancellationToken cancellationToken = default)
        => _inner.WriteAsync(entry, cancellationToken);

    public IAsyncEnumerable<(long journalPosition, ClaudeEntry entry)> TailAsync(long afterPosition = 0, CancellationToken cancellationToken = default)
        => _inner.TailAsync(afterPosition, cancellationToken);

    public IAsyncEnumerable<(long journalPosition, ClaudeEntry entry)> ReadBackwardAsync(long beforePosition = long.MaxValue, CancellationToken cancellationToken = default)
        => _inner.ReadBackwardAsync(beforePosition, cancellationToken);

    public Task<(long journalPosition, ClaudeEntry entry)> WaitForAsync(long afterPosition, Func<ClaudeEntry, bool> match, CancellationToken cancellationToken = default)
        => _inner.WaitForAsync(afterPosition, match, cancellationToken);

    public async Task<(long journalPosition, TDerived entry)> WaitForAsync<TDerived>(long afterPosition, Func<TDerived, bool> match, CancellationToken cancellationToken = default)
        where TDerived : ClaudeEntry
    {
        if (typeof(TDerived) != typeof(ClaudeToolResult))
        {
            return await _inner.WaitForAsync(afterPosition, match, cancellationToken).ConfigureAwait(false);
        }

        if (Interlocked.Increment(ref _inFlight) == expectedConcurrentWaits)
        {
            _registered.TrySetResult();
        }

        try
        {
            return await _inner.WaitForAsync(afterPosition, match, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
