using System;

using Homespool.Host.Telemetry;

namespace Homespool.Host.Printing;

/// <summary>
/// Asks for a print's plate when the printer reports one, so that nobody opening the printer's page
/// is what makes Homespool ask.
/// </summary>
/// <remarks>
/// <para>
/// <b>A state, not a change.</b> It requests on every report while the print has a plate, and
/// <see cref="PrinterPlateReader.Request"/> ignores all but the first per job, or the first after a
/// fetch that found no answer - it failed, or the file was still arriving - has waited out its retry.
/// So a restart needs nothing special: the printer does not
/// repeat its objects on reconnect, but the stored count and the next telemetry report are enough.
/// </para>
/// <para>
/// <b>Heard on telemetry, not on the object report itself.</b> The writer tells its observers about
/// telemetry and state changes, and the stored count rides along on the next report - seconds at
/// most, well inside the fetch's own delay.
/// </para>
/// </remarks>
public sealed class PlateWatch : ILiveStateObserver
{
    private readonly PrinterPlateReader _plates;

    public PlateWatch(PrinterPlateReader plates)
    {
        _plates = plates;
    }

    /// <inheritdoc />
    public void Observed(int printerId, LiveStateSnapshot before, LiveStateSnapshot after, DateTimeOffset at)
    {
        if (after.JobId is int jobId && PrinterPlateReader.HasPlate(after.Status, after.CancellableObjectCount))
        {
            _plates.Request(printerId, jobId);
        }
    }
}
