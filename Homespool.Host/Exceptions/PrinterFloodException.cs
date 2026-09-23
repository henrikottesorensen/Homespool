using System;
using System.Globalization;

namespace Homespool.Host.Exceptions;

/// <summary>
/// A printer's socket stayed over its message budget for longer than its flood timeout, which starts
/// at <c>PrusaConnect:MessageFloodTimeoutSeconds</c> and grows each time that printer is closed on.
/// </summary>
/// <remarks>
/// <para>
/// Closed on with <c>PolicyViolation</c>: the socket broke the rate policy, and the WebSocket
/// vocabulary has no status for "too fast". No real printer measured comes near it, so the message
/// carries the duration a person needs to tell a flood from a limit tuned too low.
/// </para>
/// <para>
/// <b>Why closing and not just waiting:</b> the per-message wait already caps the rate, but a socket
/// held open over budget for ever pins the printer's last state (an un-removable <c>Printing</c>) and,
/// once its sender has died, leaves the server draining a buffered backlog at the budget rate for
/// hours. Closing discards that backlog and lets the printer be removed.
/// </para>
/// </remarks>
public class PrinterFloodException : Exception
{
    public PrinterFloodException()
    {
    }

    public PrinterFloodException(string message)
        : base(message)
    {
    }

    public PrinterFloodException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PrinterFloodException(int printerId, TimeSpan overBudgetFor, int messagesPerSecond)
        : base(BuildMessage(printerId, overBudgetFor, messagesPerSecond))
    {
        PrinterId = printerId;
        OverBudgetFor = overBudgetFor;
        MessagesPerSecond = messagesPerSecond;
    }

    /// <summary>The printer whose connection this was.</summary>
    public int PrinterId { get; }

    /// <summary>How long the socket had been over its budget when it was closed.</summary>
    public TimeSpan OverBudgetFor { get; }

    /// <summary>The budget it stayed over, so the message says what governs it.</summary>
    public int MessagesPerSecond { get; }

    private static string BuildMessage(int printerId, TimeSpan overBudgetFor, int messagesPerSecond)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Printer {printerId} was over its message budget of {messagesPerSecond}/s for {overBudgetFor.TotalSeconds:0}s; closing the connection.");
    }
}
