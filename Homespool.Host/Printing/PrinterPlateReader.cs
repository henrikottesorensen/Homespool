using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Homespool.Host.Exceptions;
using Homespool.Host.PrintFiles.GCode;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Model;

namespace Homespool.Host.Printing;

/// <summary>
/// The plate of the print a printer is running, asked of the printer once per print and remembered
/// until the next.
/// </summary>
/// <remarks>
/// <para>
/// <b>Asked of the printer rather than read from a file held here</b>, so it describes what the
/// printer is actually running - a print started at the panel as much as one sent from here. Two
/// questions: <c>SEND_JOB_INFO</c> for the running file's path, then <c>SEND_FILE_INFO</c> on that
/// path, whose answer carries the slicer's headers.
/// </para>
/// <para>
/// <b>Asked because the print has a plate, not because somebody looked.</b> <see cref="PlateWatch"/>
/// requests the fetch from telemetry, and a page only reads what it found - so no <c>GET</c> reaches
/// the printer, and the questions go out on Homespool's own account
/// (<see cref="PrinterCommandService.AskUnattendedAsync{TAnswer}"/>): a print started at the panel
/// belongs to nobody here whose permission could be borrowed.
/// </para>
/// <para>
/// <b>Once per print.</b> The file-info answer is about 90 KB and holds the printer's one in-flight
/// command slot for over a second, which the queue's own commands are refused during. So the fetch
/// is keyed on the firmware's job id and asked once, after
/// <see cref="PrusaConnectOptions.PlateReadDelay"/> so it misses the queue's questions at the start of
/// a print, and a failed one is not repeated for <see cref="RetryAfter"/> however many telemetry
/// reports request it meanwhile.
/// </para>
/// <para>
/// <b>A file still arriving is asked about again too.</b> A print can start before its file has all
/// arrived, and until it has, firmware leaves the slicer's headers out of its answer. That answer is
/// small, and says nothing about what the file holds, so it is not kept as one.
/// </para>
/// <para>
/// <b>A question that costs the printer its connection is given up on</b> after <see cref="GiveUpAfter"/>
/// of them in one print. An answer that is not JSON closes the socket, and firmware sends the same one
/// for the same file every time, so asking on would drop the printer again and again until the print
/// ended - for a drawing.
/// </para>
/// <para>
/// <b>Bounded by itself</b>, since nothing waits on it: by the command response timeout on each of
/// its two questions.
/// </para>
/// </remarks>
public sealed class PrinterPlateReader
{
    /// <summary>
    /// How many connections may be lost over one print's plate before it is no longer asked for.
    /// </summary>
    /// <remarks>
    /// More than one, because a connection can also be lost for a reason of its own while the question is
    /// out. A question that was only not answered is not counted: that costs the printer nothing.
    /// </remarks>
    public const int GiveUpAfter = 3;

    /// <summary>
    /// How long a fetch that found no answer - it failed, or the file was still arriving - is remembered
    /// before a request may start another.
    /// </summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PrinterPlateReader> _logger;
    private readonly IOptionsMonitor<PrusaConnectOptions> _options;

    private readonly Lock _gate = new();
    private readonly Dictionary<int, Fetch> _fetches = [];

    public PrinterPlateReader(IServiceScopeFactory scopeFactory,
                              TimeProvider timeProvider,
                              ILogger<PrinterPlateReader> logger,
                              IOptionsMonitor<PrusaConnectOptions> options)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _options = options;
    }

    /// <summary>
    /// Whether a printer in this state has a plate to show - the one rule for both the page that draws
    /// it and the watch that asks for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only inside a print.</b> The printer sends an empty set when one ends, but a count stored
    /// before a restart would otherwise outlive a print that ended while nobody was listening.
    /// </para>
    /// <para>
    /// <b>And only with two objects or more.</b> The slicer labels a lone object too, but cancelling it
    /// does not stop the print: firmware skips that object's moves and still runs everything outside
    /// it - purge, wipe tower, end gcode - so the job goes on printing nothing and ends as finished.
    /// Stop is the control for one object, and the card would only offer a worse one beside it.
    /// </para>
    /// </remarks>
    /// <param name="status">What the printer says it is doing.</param>
    /// <param name="cancellableObjectCount">How many objects it reports that can be cancelled.</param>
    public static bool HasPlate(PrinterStatus status, int? cancellableObjectCount)
    {
        return cancellableObjectCount > 1 &&
               status is PrinterStatus.Printing or PrinterStatus.Paused or PrinterStatus.Attention;
    }

    /// <summary>
    /// Asks the printer for the plate of firmware job <paramref name="jobId"/>, unless it has been asked
    /// already - returning at once either way.
    /// </summary>
    /// <remarks>
    /// Called from the telemetry writer's loop on every report while the print has a plate, so all it
    /// does is look the job up under a lock; a fetch it starts runs elsewhere.
    /// </remarks>
    /// <param name="printerId">The printer.</param>
    /// <param name="jobId">The job it reports running. A different id starts a new fetch.</param>
    public void Request(int printerId, int jobId)
    {
        lock (_gate)
        {
            // Ended without an answer, however it ended: faulted, cancelled by its own bound, or
            // completed on a file that was still arriving.
            if (_fetches.TryGetValue(printerId, out Fetch? existing) &&
                existing.JobId == jobId &&
                (existing.Read || !existing.Task.IsCompleted || _timeProvider.GetUtcNow() - existing.StartedAt < RetryAfter))
            {
                return;
            }

            int connectionsLost = existing?.JobId == jobId ? existing.ConnectionsLost : 0;
            Fetch fetch = new(jobId, _timeProvider.GetUtcNow(), connectionsLost);

            fetch.Task = FetchAsync(printerId, fetch);

            // Observed here, because nothing awaits it: a fault nobody reads is reported as
            // unobserved, and this one has already been logged.
            _ = fetch.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

            _fetches[printerId] = fetch;
        }
    }

    /// <summary>
    /// What has been read of firmware job <paramref name="jobId"/>'s plate on this printer. Never asks
    /// the printer.
    /// </summary>
    /// <param name="printerId">The printer.</param>
    /// <param name="jobId">The job it reports running, from live state.</param>
    public PlateReading Read(int printerId, int jobId)
    {
        lock (_gate)
        {
            if (_fetches.TryGetValue(printerId, out Fetch? fetch) &&
                fetch.JobId == jobId &&
                fetch.Read)
            {
                return new PlateReading(fetch.Layout, Settled: true);
            }
        }

        // Not asked yet, still being asked, or to be asked again because it failed or the file was
        // still arriving: the next report after RetryAfter requests it.
        return new PlateReading(null, Settled: false);
    }

    /// <summary>Asks for one job's plate and records what came back on <paramref name="fetch"/>.</summary>
    private async Task FetchAsync(int printerId, Fetch fetch)
    {
        // Off the caller's stack before anything else, so the lock above is never held across the
        // wait or the first wire question - Task.Delay of zero would complete synchronously.
        await Task.Yield();

        PlateReading reading;

        try
        {
            reading = await AskAsync(printerId, fetch.JobId);
        }
        catch (PrinterConnectionLostException)
        {
            if (!LostTooMany(fetch))
            {
                throw;
            }

            _logger.LogWarning("[{PrinterId}] lost its connection {Count} times over the plate of firmware job {JobId}; " +
                               "not asking for it again during this print.",
                               printerId, GiveUpAfter, fetch.JobId);

            reading = new PlateReading(null, Settled: true);
        }

        lock (_gate)
        {
            fetch.Layout = reading.Layout;
            fetch.Read = reading.Settled;
        }
    }

    /// <summary>Counts one more connection lost over this print's plate, and says whether to give up on it.</summary>
    private bool LostTooMany(Fetch fetch)
    {
        lock (_gate)
        {
            return ++fetch.ConnectionsLost >= GiveUpAfter;
        }
    }

    /// <summary>
    /// The two questions, after the delay; throws on every way of not getting an answer, and is not
    /// settled when the answer came before the file had all arrived.
    /// </summary>
    private async Task<PlateReading> AskAsync(int printerId, int jobId)
    {
        try
        {
            await Task.Delay(_options.CurrentValue.PlateReadDelay, _timeProvider);

            // Nobody waits on a fetch, so it bounds itself: a printer that accepts a question and is
            // still running it a response timeout later has the fetch fail, to be asked again after
            // RetryAfter - rather than leave a fetch that never ends cached for this job for good.
            using CancellationTokenSource bound = new(_options.CurrentValue.CommandResponseTimeout, _timeProvider);

            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
            PrinterCommandService commands = scope.ServiceProvider.GetRequiredService<PrinterCommandService>();

            CommandOutcome<JobInfoEventDataDTO>? job =
                await commands.AskUnattendedAsync(printerId, new SendJobInfo { JobId = jobId }, bound.Token);

            if (job?.EventType is PrinterEventType.Rejected or PrinterEventType.Failed)
            {
                throw new PrinterRefusedException(job.EventType, job.Reason);
            }

            if (job?.Answer?.Path is not { Length: > 0 } path)
            {
                // Settled rather than retried: a job the printer will not name a file for will not
                // start naming one.
                return new PlateReading(null, Settled: true);
            }

            CommandOutcome<PlateInfoEventDataDTO>? file =
                await commands.AskUnattendedAsync(printerId, new SendPlateInfo { Path = path }, bound.Token);

            if (file?.EventType is PrinterEventType.Rejected or PrinterEventType.Failed)
            {
                throw new PrinterRefusedException(file.EventType, file.Reason);
            }

            // No headers because the file is still arriving, rather than because it has none. A file
            // that arrived for this print can stay read only after it is whole, and only the transfer
            // ending says so; one that was on the drive already is not read only, whatever else is
            // being transferred. Left over is a file of the first kind with no layout, during another
            // file's transfer: asked about again until that transfer ends.
            if (file is { Answer: { ObjectsInfo: null, ReadOnly: true }, TransferId: not null })
            {
                return new PlateReading(null, Settled: false);
            }

            return new PlateReading(PlateLayout.Parse(file?.Answer?.ObjectsInfo, file?.Answer?.BedShape), Settled: true);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "[{PrinterId}] could not read the plate of firmware job {JobId}", printerId, jobId);

            throw;
        }
    }

    /// <summary>One printer's fetch: which job it is for, when it started, and what it found.</summary>
    /// <remarks>Its results are written and read under <see cref="_gate"/>.</remarks>
    private sealed class Fetch(int jobId, DateTimeOffset startedAt, int connectionsLost)
    {
        public int JobId { get; } = jobId;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>Connections lost over this job's plate, by the fetches before this one as well.</summary>
        public int ConnectionsLost { get; set; } = connectionsLost;

        /// <summary>
        /// Whether to stop asking: the printer answered for the whole file, so <see cref="Layout"/> is what
        /// it says, or asking was given up on.
        /// </summary>
        public bool Read { get; set; }

        public PlateLayout? Layout { get; set; }
    }
}

/// <summary>What <see cref="PrinterPlateReader.Read"/> found.</summary>
/// <param name="Layout">The plate, or null when there is none to draw.</param>
/// <param name="Settled">
/// Whether that null is final - the file carries no layout, or asking for it was given up on - or only
/// means the answer has not arrived yet. The page words the two differently.
/// </param>
public sealed record PlateReading(PlateLayout? Layout, bool Settled);
