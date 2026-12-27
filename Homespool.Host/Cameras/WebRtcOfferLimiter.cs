using System;
using System.Collections.Generic;
using System.Threading;

namespace Homespool.Host.Cameras;

/// <summary>
/// How many WebRTC offers each account may have forwarded to the stream server in a
/// <see cref="Window"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>A rate, where <see cref="MjpegStreamLimiter"/> is a count of what is open.</b> The media never
/// passes through this process, so nothing here learns when a viewer leaves and there is no place to
/// give back. What can be bounded is what an offer costs before anybody watches: the stream server makes
/// a key and a connection for each one, and holds it for about thirty seconds - a megabyte or more and a
/// few sockets - when no browser ever connects. So the limit is also, near enough, the most of those one
/// account can have waiting at once.
/// </para>
/// <para>
/// <b>Per account</b>, because one ceiling for everybody would let a single account close live view for
/// the rest. That is also why it is not one of the framework's rate-limiting policies: their middleware
/// runs before authentication, when there is no account to count by.
/// </para>
/// <para>
/// <b>A refused offer is not counted.</b> Otherwise a page that kept trying would keep itself refused.
/// </para>
/// <para>
/// <b>Measured by timestamps rather than the time of day</b>, which can be set back: an account at its
/// limit would then stay refused for as long as the clock had gone back.
/// </para>
/// </remarks>
public sealed class WebRtcOfferLimiter
{
    /// <summary>How many offers an account may make in a <see cref="Window"/>.</summary>
    /// <remarks>
    /// One press of the play button is one offer, so this is a person starting several cameras in a few
    /// tabs and retrying some of them.
    /// </remarks>
    public const int PermitLimit = 20;

    /// <summary>The window <see cref="PermitLimit"/> applies to, ending now and not on the clock's minute.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly Dictionary<long, Queue<long>> _offers = [];
    private readonly Lock _lock = new();

    private long _sweptAt;

    /// <summary>Creates the limiter.</summary>
    /// <param name="time">The clock the window is measured on.</param>
    public WebRtcOfferLimiter(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);

        _time = time;
        _sweptAt = time.GetTimestamp();
    }

    /// <summary>How many accounts are remembered, which is those that offered lately.</summary>
    public int Accounts
    {
        get
        {
            lock (_lock)
            {
                return _offers.Count;
            }
        }
    }

    /// <summary>
    /// Counts an offer by <paramref name="userId"/> and answers <see langword="true"/>, or answers
    /// <see langword="false"/> without counting it when the account has made as many as it may.
    /// </summary>
    public bool TryAcquire(long userId)
    {
        lock (_lock)
        {
            long now = _time.GetTimestamp();

            SweepIfDue(now);

            if (!_offers.TryGetValue(userId, out Queue<long>? made))
            {
                made = new Queue<long>();
                _offers.Add(userId, made);
            }

            Forget(made, now);

            if (made.Count >= PermitLimit)
            {
                return false;
            }

            made.Enqueue(now);

            return true;
        }
    }

    private void Forget(Queue<long> made, long now)
    {
        while (made.TryPeek(out long oldest) && _time.GetElapsedTime(oldest, now) >= Window)
        {
            made.Dequeue();
        }
    }

    /// <summary>
    /// Drops the accounts with no offer left in the window, so one that once watched does not keep an
    /// entry for the life of the process.
    /// </summary>
    private void SweepIfDue(long now)
    {
        if (_time.GetElapsedTime(_sweptAt, now) < Window)
        {
            return;
        }

        _sweptAt = now;

        foreach (KeyValuePair<long, Queue<long>> account in _offers)
        {
            Forget(account.Value, now);

            if (account.Value.Count == 0)
            {
                _offers.Remove(account.Key);
            }
        }
    }
}
