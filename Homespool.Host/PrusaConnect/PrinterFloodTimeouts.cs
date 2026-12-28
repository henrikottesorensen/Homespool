using System;
using System.Collections.Concurrent;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// How long each printer's socket may stay over its message budget before it is closed. A printer
/// starts at <see cref="PrusaConnectOptions.MessageFloodTimeout"/>, and every close for flooding
/// doubles its next one, up to <see cref="Longest"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Longer after each close, not shorter.</b> The close is for a sender that has gone and left a
/// backlog behind, and that one does not come back. A printer that keeps coming back and keeps being
/// closed is there, and may be a real one that is busier than any measured: closing it again at the
/// same point would only cut it off every couple of minutes, for as long as it stays busy. Nothing is
/// given away by waiting, because the budget goes on holding the socket to its rate meanwhile.
/// </para>
/// <para>
/// <b>It lives here</b> because the read loop is created per connection and the count has to outlast
/// one. In memory only: a restart starts every printer over, as does <see cref="ForgottenAfter"/>
/// without a close. Printer ids arrive authenticated and are never reused, so the table is bounded by
/// how many printers have been enrolled and cannot hand one printer's count to another.
/// </para>
/// </remarks>
public sealed class PrinterFloodTimeouts
{
    /// <summary>
    /// Where the doubling stops, so that a sender that has gone is always closed on in the end. A
    /// configured timeout longer than this is used as it is.
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    /// <summary>How long after its last close a printer is back at the configured timeout.</summary>
    public static readonly TimeSpan ForgottenAfter = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<int, (int count, long lastAt)> _closes = new();
    private readonly TimeProvider _timeProvider;

    public PrinterFloodTimeouts(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// The timeout for a printer's connection. <see cref="TimeSpan.Zero"/> when
    /// <paramref name="configured"/> is, which means never close.
    /// </summary>
    /// <param name="printerId">The printer the connection belongs to.</param>
    /// <param name="configured">The timeout a printer that has not been closed for flooding gets.</param>
    public TimeSpan For(int printerId, TimeSpan configured)
    {
        if (configured <= TimeSpan.Zero || !_closes.TryGetValue(printerId, out (int count, long lastAt) closes) ||
            IsForgotten(closes.lastAt))
        {
            return configured;
        }

        double doubled = configured.TotalSeconds * Math.Pow(2, closes.count);

        return TimeSpan.FromSeconds(Math.Min(doubled, Math.Max(configured.TotalSeconds, Longest.TotalSeconds)));
    }

    /// <summary>Records that a printer's connection was closed for flooding.</summary>
    /// <param name="printerId">The printer the connection belonged to.</param>
    public void Closed(int printerId)
    {
        long now = _timeProvider.GetTimestamp();

        _closes.AddOrUpdate(printerId,
                            _ => (1, now),
                            (_, closes) => (IsForgotten(closes.lastAt) ? 1 : closes.count + 1, now));
    }

    /// <remarks>
    /// Measured on the clock that only runs forward. The time of day jumps when a board with no
    /// battery-backed clock first hears from a time server.
    /// </remarks>
    private bool IsForgotten(long lastAt)
    {
        return _timeProvider.GetElapsedTime(lastAt) >= ForgottenAfter;
    }
}
