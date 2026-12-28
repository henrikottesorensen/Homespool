using System;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// How many messages one printer connection may send: a token bucket holding
/// <see cref="PrusaConnectOptions.MessageBurst"/> tokens and refilling at
/// <see cref="PrusaConnectOptions.MessagesPerSecond"/>. <see cref="Take"/> answers how long the
/// caller must wait before handling the message it just took a token for.
/// </summary>
/// <remarks>
/// <para>
/// <b>Waiting, never refusing.</b> The socket's read loop reads straight from the socket, so a loop
/// that waits stops reading and the sender's own TCP window fills: a printer over its budget is
/// slowed, loses nothing, and keeps its order, and nothing piles up here while it waits. Refusing
/// instead would drop the one printer's own events. The caller closes a connection that stays over
/// its budget for too long; <see cref="OverBudgetFor"/> is what tells it.
/// </para>
/// <para>
/// <b>Why a budget at all:</b> every printer's telemetry and events share one bounded channel into
/// the writer, and it drops the oldest item when full. Without a budget one connection sending as
/// fast as it can fills that channel with its own messages, and every other printer's are the ones
/// dropped.
/// </para>
/// <para>
/// A bucket goes into debt rather than refusing: the token is always taken, and the wait is how long
/// the refill takes to pay it back. One per connection and used only by its read loop, so not
/// thread-safe.
/// </para>
/// </remarks>
public sealed class MessageBudget
{
    private readonly TimeProvider _timeProvider;
    private readonly double _perSecond;
    private readonly double _burst;
    private double _tokens;
    private long _refilledAt;
    private long? _overBudgetSince;

    /// <summary>Creates a full bucket.</summary>
    /// <param name="perSecond">The sustained rate, in messages a second; must be positive.</param>
    /// <param name="burst">How many messages may arrive back to back before any wait; at least one.</param>
    /// <param name="timeProvider">The clock the refill is measured on.</param>
    public MessageBudget(int perSecond, int burst, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(burst);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _timeProvider = timeProvider;
        _perSecond = perSecond;
        _burst = burst;
        _tokens = burst;
        _refilledAt = timeProvider.GetTimestamp();
    }

    /// <summary>
    /// Spends one token and returns how long to wait before handling the message it paid for -
    /// <see cref="TimeSpan.Zero"/> while the bucket still held one.
    /// </summary>
    public TimeSpan Take()
    {
        long now = _timeProvider.GetTimestamp();
        double elapsedSeconds = _timeProvider.GetElapsedTime(_refilledAt, now).TotalSeconds;

        _refilledAt = now;
        _tokens = Math.Min(_burst, _tokens + (elapsedSeconds * _perSecond));

        if (_tokens >= _burst)
        {
            _overBudgetSince = null;
        }

        _tokens--;

        if (_tokens >= 0)
        {
            return TimeSpan.Zero;
        }

        _overBudgetSince ??= now;

        return TimeSpan.FromSeconds(-_tokens / _perSecond);
    }

    /// <summary>
    /// How long the socket has been over its budget: since the first message that had to wait, for as
    /// long as the bucket has not been full again. <see cref="TimeSpan.Zero"/> when nothing has had to
    /// wait since it last was.
    /// </summary>
    /// <remarks>
    /// <b>A full bucket ends it, not a message that fit.</b> A sender flooding without pause still gets
    /// one message in under the budget whenever the read loop is held up for the time one token takes
    /// to refill, a fifth of a second at the default rate. Ending there would let an occasional stall
    /// keep a flood from ever adding up. Filling the whole bucket takes a sender that has gone quiet.
    /// </remarks>
    public TimeSpan OverBudgetFor =>
        _overBudgetSince is long since ? _timeProvider.GetElapsedTime(since) : TimeSpan.Zero;
}
