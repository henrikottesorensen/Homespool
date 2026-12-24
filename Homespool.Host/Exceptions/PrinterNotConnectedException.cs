using System;

namespace Homespool.Host.Exceptions;

/// <summary>The printer has no live connection right now, so there is no answer to a command.</summary>
/// <remarks>
/// Thrown as itself, the command never left. A command the printer had when its connection ended is
/// the derived <see cref="PrinterConnectionLostException"/>, so a caller that has to tell the two
/// apart catches that first.
/// </remarks>
public class PrinterNotConnectedException : Exception, ILocalisableError
{
    /// <summary>The one callers actually use - the message is not worth restating at each throw.</summary>
    public PrinterNotConnectedException(int printerId)
        : base($"Printer {printerId} is not currently connected.")
    {
    }

    // The three constructors every public exception type is expected to carry (CA1032). Nothing in
    // this project calls them, but leaving them off makes the type awkward for anything that wants
    // to wrap or rethrow it with context of its own.
    public PrinterNotConnectedException()
    {
    }

    public PrinterNotConnectedException(string message)
        : base(message)
    {
    }

    public PrinterNotConnectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <inheritdoc />
    public string ResourceKey => "Error_PrinterNotConnected";

    /// <inheritdoc />
    public object[] ResourceArguments => [];
}
