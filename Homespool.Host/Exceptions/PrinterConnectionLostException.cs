using System;

namespace Homespool.Host.Exceptions;

/// <summary>The printer had a command, and its connection ended before it answered.</summary>
/// <remarks>
/// <para>
/// <b>Derived from <see cref="PrinterNotConnectedException"/></b>, because to most callers and to a
/// person the two are one thing: the printer is not connected. What differs is that this command left,
/// so it may have been acted on, and that it may be why the connection ended - a printer is
/// disconnected by an answer that cannot be parsed, every time it is asked.
/// </para>
/// <para>
/// A caller that repeats a command until it is answered must therefore count this one, where the base
/// type says only that nothing was asked.
/// </para>
/// </remarks>
public class PrinterConnectionLostException : PrinterNotConnectedException
{
    /// <summary>The one callers actually use - the message is not worth restating at each throw.</summary>
    public PrinterConnectionLostException(int printerId)
        : base($"The connection to printer {printerId} ended before it answered the command.")
    {
    }

    // The three constructors every public exception type is expected to carry (CA1032). See
    // PrinterNotConnectedException for why they are here despite nothing calling them.
    public PrinterConnectionLostException()
    {
    }

    public PrinterConnectionLostException(string message)
        : base(message)
    {
    }

    public PrinterConnectionLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
