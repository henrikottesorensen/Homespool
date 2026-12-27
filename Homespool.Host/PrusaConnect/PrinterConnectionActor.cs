using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.PrusaConnect.DTO.App;
using Homespool.Host.PrusaConnect.DTO.Transfers;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Services;
using Homespool.Host.Telemetry;
using Homespool.Model;

namespace Homespool.Host.PrusaConnect;

public sealed class PrinterConnectionActor : IPrinterConnectionActor
{
    /// <summary>
    /// Inbound messages arrive at ~1/s per printer (telemetry cadence), so this is minutes of slack;
    /// it exists so a stalled loop surfaces as socket backpressure rather than unbounded memory.
    /// </summary>
    private const int MailboxCapacity = 64;

    /// <summary>
    /// How much of a refusal's text is worth a log line. Firmware's own run to a short sentence; the
    /// field is a string in a message of up to a megabyte, and the sender sizes it.
    /// </summary>
    private const int MaxLoggedReasonLength = 256;

    private readonly int _printerId;
    private readonly IPrinterConnection _connection;
    private readonly ITelemetrySink _sink;
    private readonly ITransferContentStore _contentStore;
    private readonly ILogger<PrinterConnectionActor> _logger;
    private readonly TimeSpan _responseTimeout;
    private readonly Channel<ConnectionMessage> _mailbox;

    // Per-message faults are logged through a throttle: no known message type throws today, but the
    // catch-all guards against exactly the unforeseen, and if a crafted message ever finds a way to
    // throw, an attacker could drive this Error-with-stack at wire rate. Per-connection, so the
    // printer id in the summary stays meaningful. See LogThrottle's remarks for the numbers.
    private readonly LogThrottle _faultWarnings = new(TimeSpan.FromSeconds(10));

    // Loop-only state. No locks, no Interlocked, no ConcurrentDictionary: only the loop touches
    // these, which is the entire point of the actor.
    private Pending? _pending;
    private uint _lastCommandId;

    // Set when a parked command is withdrawn uncollected, cleared by the printer's next collect poll.
    // A client posting only to /p/events would otherwise cost every send the whole collect timeout,
    // and the queue, which awaits printers one after another, would pay it for every printer.
    private bool _uncollected;

    // The material in each slot as the last INFO on this connection reported it, null for an empty
    // slot; null until one arrives. From firmware 8.0 that is the only place material is reported,
    // and typed telemetry is translated with it - see TypedToolReporting.FillFlatFields.
    private Dictionary<int, string?>? _slotMaterials;

    // When this connection last asked for an INFO of its own accord, as a Stopwatch timestamp. See
    // AskForInfo.
    private long? _infoAskedAt;

    // The printer's heater targets as this connection knows them: its latest telemetry report, or a
    // heater command of ours it has finished since, until a report confirms or replaces it or
    // UnconfirmedHeaterWindow passes without one. Null until known. See KnownHeaterTargets.
    private int? _nozzleTarget;
    private int? _bedTarget;
    private int? _reportedNozzle;
    private int? _reportedBed;

    // When a heater command of ours set each target to something the printer had not reported, as a
    // Stopwatch timestamp, until a report confirms or replaces it; past UnconfirmedHeaterWindow the last
    // report stands again. With it, what the printer last reported before the change: inside the window a
    // report of that value is a stale snapshot, not an answer.
    private long? _nozzleSetAt;
    private long? _bedSetAt;
    private int? _nozzleBefore;
    private int? _bedBefore;

    /// <summary>
    /// The one transfer this printer may have in progress. One, because firmware allocates a single
    /// system-wide transfer slot (<c>Monitor</c>, monitor.hpp:85-98) and requests are strictly
    /// sequential - so this is a field rather than a collection, and "no interleaving" is a property
    /// of the type rather than something to enforce.
    /// </summary>
    private ActiveTransfer? _transfer;

    // The exception to that: written by whoever tears the connection down, read by the loop while
    // it drains. Volatile because those are different threads; monotonic, so there is nothing to
    // race - it only ever goes false to true.
    private volatile bool _draining;

    // Written by the loop alone, read by the queue's passes - see TransferSlot. Volatile for those
    // readers; each telemetry message replaces it whole, so a reader sees one report or the next.
    private volatile TransferSlot _transferSlot = TransferSlot.Unreported;

    /// <summary>
    /// The one command in flight.
    /// </summary>
    /// <param name="CommandId">The id the printer will echo in its answer.</param>
    /// <param name="WireName">The command's wire name, for the log lines.</param>
    /// <param name="Completion">What the caller is awaiting.</param>
    /// <param name="SentAt">
    /// When the printer received it, as a <see cref="Stopwatch"/> timestamp - the moment the response
    /// clock starts. <b>Null while parked</b> on the HTTP transport, waiting to be collected: a parked
    /// command has no response deadline, because it has not been delivered. Stamped by the loop at
    /// hand-over.
    /// </param>
    /// <param name="ParkedAt">
    /// When a parked command was parked, as a <see cref="Stopwatch"/> timestamp - the moment the
    /// collect clock starts, bounded by <see cref="CollectTimeout"/>. Null exactly when
    /// <paramref name="SentAt"/> was set at the send, so one of the two clocks is always running
    /// until the printer accepts the command.
    /// </param>
    /// <param name="LightingIntensity">
    /// The brightness the printer will report once it has finished this command, when it is a
    /// <see cref="SetLedIntensity"/>; null for every other command.
    /// </param>
    /// <param name="ExpectsReply">
    /// False for a command the printer cannot answer. Such a command is pending only while parked or
    /// with a poll, and leaves the slot the moment it is delivered: there is no answer to wait for.
    /// </param>
    /// <param name="Delivered">
    /// Whether the printer has it: written, or taken by a poll that went on to send it. False between
    /// a poll's take and its <see cref="CommandDeliveredMessage"/> or give-back, the one stretch in
    /// which a caller who stops waiting cannot yet be told which. Also what an answer is matched
    /// against: an event naming a command the printer does not have is not its answer.
    /// </param>
    /// <param name="AcceptedIsAnswer">The command's <see cref="ISendableCommand.AcceptedIsAnswer"/>.</param>
    /// <param name="Acceptance">
    /// The printer's <c>ACCEPTED</c> for this command, once it has sent one: the command is then
    /// running. Once telemetry has named it, no clock applies and it runs for as long as the printer's
    /// telemetry names it; the acceptance is what the caller is told if it ends without an answer.
    /// </param>
    /// <param name="Named">
    /// Whether the printer's telemetry has named this command as the one it is running. Until it has, a
    /// telemetry message that does not name it says nothing: the SDK builds telemetry on a thread of its
    /// own, so one built just before it accepted the command can arrive just after.
    /// </param>
    /// <param name="Leaves">The command's <see cref="ISendableCommand.LeavesHeaters"/>, applied when it finishes.</param>
    /// <param name="CallerToken">
    /// The caller's own token, read by the loop at each point where the command could still be kept
    /// from the printer.
    /// </param>
    private sealed record Pending(uint CommandId,
                                  string WireName,
                                  TaskCompletionSource<CommandSendResult> Completion,
                                  long? SentAt,
                                  long? ParkedAt,
                                  int? LightingIntensity,
                                  bool ExpectsReply,
                                  bool Delivered,
                                  bool AcceptedIsAnswer,
                                  CommandOutcome? Acceptance,
                                  bool Named,
                                  HeaterChange? Leaves,
                                  CancellationToken CallerToken);

    /// <summary>
    /// The connection as a chunk carrier, for the transfer engine.
    /// </summary>
    /// <remarks>
    /// Throws rather than returns null, and the throw is meant to be unreachable: an
    /// <see cref="InboundTransferRequestMessage"/> is posted only by the WebSocket read loop, and the
    /// HTTP transport refuses one before any actor sees it. If it ever fires, a request that could
    /// not exist has been posted to a connection that cannot answer it, and that is a programming
    /// error rather than a printer condition.
    /// </remarks>
    private IChunkStreamingConnection ChunkStreaming =>
        _connection as IChunkStreamingConnection ??
        throw new InvalidOperationException("A transfer request reached a connection that cannot stream chunks.");

    /// <summary>
    /// A transfer the printer is currently pulling from us.
    /// </summary>
    /// <param name="Hash">Our token from <c>START_CONNECT_DOWNLOAD</c> - what the first request
    /// quotes back, and the only link between an offer and the requests it provokes.</param>
    /// <param name="Content">The bytes, owned by this record and disposed when the transfer ends.</param>
    /// <param name="FileId">The printer's own nonce, learned from that first request and echoed in
    /// every chunk header thereafter. Changes on a <c>RangeJump</c>, which renegotiates.</param>
    /// <param name="TransferId">
    /// The printer's transfer id, which the first request carries and which its terminal
    /// <c>TRANSFER_*</c> events carry at the root - so it, not <see cref="FileId"/>, is what matches
    /// an ending to the transfer that ended. Stable across a <c>RangeJump</c>: the renegotiation
    /// resends the stored id rather than allocating one (<c>restart_download</c>,
    /// transfer.cpp:161-223). Null only if a printer omitted it, which firmware never does.
    /// </param>
    private sealed record ActiveTransfer(string Hash, ITransferContent Content, uint FileId, uint? TransferId);

    /// <summary>
    /// Faults a caller's completion, and marks the fault observed.
    /// </summary>
    /// <remarks>
    /// The second half matters because the caller may already be gone: once its
    /// <c>WaitAsync(token)</c> has lost to cancellation, nothing ever awaits this task, and .NET
    /// raises <see cref="TaskScheduler.UnobservedTaskException"/> when it is finalised - confirmed
    /// on .NET 10 rather than assumed. Teardown makes that the common case rather than a curiosity:
    /// abandoning a wedged actor disposes the socket, which faults the outstanding send exactly when
    /// no caller remains. Default runtime behaviour is only noise, but any host configured to
    /// escalate unobserved exceptions would fail on it.
    ///
    /// Reading <c>Exception</c> is what marks it observed; a caller still waiting receives it
    /// unchanged.
    /// </remarks>
    /// <typeparam name="T">What the completion answers with: a send's result, or an answer to a poll.</typeparam>
    private static void Fail<T>(TaskCompletionSource<T> completion, Exception error)
    {
        if (completion.TrySetException(error))
        {
            _ = completion.Task.Exception;
        }
    }

    /// <summary>
    /// How long to wait for a frame to finish being written to the socket before giving up on the
    /// connection entirely.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This bounds the <i>wait</i>, not the send: the send keeps <see cref="CancellationToken.None"/>
    /// because cancelling <c>WebSocket.SendAsync</c> mid-frame leaves a partial message on the wire
    /// and aborts the socket, which is strictly worse than waiting. Abandoning the wait leaves the
    /// write to be resolved by the teardown that follows - disposing the socket faults it in
    /// milliseconds (measured).
    /// </para>
    /// <para>
    /// Generous, because it must never fire for a merely slow-but-progressing write. A ~40-byte
    /// command frame fits the send buffer and completes instantly, which is why nothing has ever hit
    /// this; a 256 KiB transfer chunk will legitimately await real network progress. It exists for
    /// the case that has no other bound at all: a peer that is alive but has stopped draining its
    /// socket, where the write never completes and, because this loop is also the telemetry path,
    /// the printer goes silent with nothing logged.
    /// </para>
    /// <para>
    /// Not configuration, for the same reason as
    /// <see cref="PrinterConnectionSession.ActorDrainTimeout"/>: the symptom that would prompt tuning
    /// is a wedged peer, which no value fixes. Revisit if transfers show real chunk writes coming
    /// anywhere near it.
    /// </para>
    /// </remarks>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after asking for an <c>INFO</c> this connection waits before asking again, while
    /// none has arrived. See <see cref="AskForInfo"/>.
    /// </summary>
    public TimeSpan InfoAskInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a parked command may wait to be collected before it is withdrawn and its caller told
    /// it never left.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The session's idle window, because that is the printer's own cadence: three idle polls missed
    /// is a printer that is not collecting, not one that is slow. The response timeout is the wrong
    /// measure - it would start counting before the printer had seen anything.
    /// </para>
    /// <para>
    /// Nothing outside the actor bounds this wait. A session stays alive on any authenticated POST,
    /// and <c>/p/events</c> is one that never collects, so a client posting only events keeps a
    /// command parked - and its caller waiting - for as long as it likes. The queue awaits printers
    /// one after another, so that caller would otherwise be every printer's queue.
    /// </para>
    /// </remarks>
    public TimeSpan CollectTimeout { get; init; } = HttpPrinterConnection.IdleWindow;

    /// <summary>
    /// How long a heater target of ours, finished but not yet reported back, outranks the printer's last
    /// report.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>PrusaLink reports a target only when it changes</b> (<c>TelemetryPasser.set_telemetry</c>
    /// filters unchanged values; everything is re-sent only every five minutes,
    /// <c>TELEMETRY_REFRESH_INTERVAL</c>). So a change of ours that took shows up as a report of it - the
    /// MK3 reports temperatures every two seconds (<c>M155 S2</c>) and PrusaLink forwards a change within
    /// a quarter of a second, or four when idle - and one that did not, because somebody set the heater
    /// back at the panel first, shows up as nothing at all.
    /// </para>
    /// <para>
    /// So silence for twice that long means the printer's last report stands: held for ever, a change
    /// undone at the panel would leave every later unload putting the nozzle back to a temperature it
    /// never had. Within it, a second unload straight after a first sees the first one's "before".
    /// </para>
    /// <para>
    /// <b>Inside it, a report of the value from before our change does not end it.</b> PrusaLink's own
    /// target comes from the MK3's two-second report, and two paths send its whole snapshot without the
    /// changed-only filter - the five-minute re-send and a renewed connection
    /// (<c>resend_latest_telemetry</c>, telemetry_passer.py:412-417; prusa_link.py:1089-1091) - so one
    /// landing in those two seconds carries the old target. Taken as the answer, a cooldown would be
    /// undone for an unload starting before the next report. Any other value still ends the window.
    /// </para>
    /// </remarks>
    public TimeSpan UnconfirmedHeaterWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The optional traffic log, which records each command's arguments where the log line below
    /// deliberately records only its name. Null means nothing is recorded.
    /// </summary>
    /// <remarks>
    /// An <c>init</c> property rather than a constructor parameter because it is a tap, not a
    /// collaborator: the actor works identically without one, and every test that does not care
    /// about traffic says nothing about it. <see cref="SendTimeout"/> is here for the same reason.
    /// </remarks>
    public PrinterTrafficLog? TrafficLog { get; init; }

    public PrinterConnectionActor(int printerId,
                                  IPrinterConnection connection,
                                  ITelemetrySink sink,
                                  ILogger<PrinterConnectionActor> logger,
                                  TimeSpan responseTimeout,
                                  ITransferContentStore contentStore)
    {
        _printerId = printerId;
        _connection = connection;
        _sink = sink;
        _logger = logger;
        _responseTimeout = responseTimeout;
        _contentStore = contentStore;

        _mailbox = Channel.CreateBounded<ConnectionMessage>(new BoundedChannelOptions(MailboxCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _lastCommandId = CommandIdSeed.Next();

        Completion = RunAsync();
    }

    public bool IsOpen => _connection.IsOpen;

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// <b>From telemetry alone.</b> Firmware puts <c>transfer_id</c> at the root of every telemetry
    /// message exactly while its slot is held (<c>render.cpp</c>, the <c>SendTelemetry</c> renderer, at
    /// <c>v6.10.2</c>) - the same flag that makes it refuse an offer with <c>TRANSFER_IN_PROGRESS</c> -
    /// and sends telemetry at least every five seconds while a transfer runs. An event carries the
    /// field too, but a transfer's terminal events name the transfer that has just ended, so an event
    /// would report a slot taken at the moment it frees.
    /// </para>
    /// <para>
    /// <b>Unreported until the first telemetry</b>, so a reconnect does not inherit a free slot from
    /// nowhere: a PrusaLink upload carries on across our connection dropping.
    /// </para>
    /// </remarks>
    public TransferSlot TransferSlot => _transferSlot;

    /// <inheritdoc/>
    public bool CanStreamChunks => _connection is IChunkStreamingConnection;

    /// <summary>
    /// Which variant of the protocol this connection is speaking - see <see cref="PrinterDialect"/>.
    /// </summary>
    public PrinterDialect Dialect => PrinterDialect.For(Client, supportsInlineTransfer: CanStreamChunks);

    /// <summary>
    /// The firmware version this printer last reported, or null before it has said.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Held here rather than persisted, because it belongs to this connection.</b> Firmware can be
    /// upgraded or downgraded, and either one reboots the printer and brings up a new connection - so
    /// a value learned here is invalidated by exactly the event that changes it, with nothing to
    /// remember to expire. A column on the printer would have to be invalidated by hand on the one
    /// event hardest to notice, and a stale version is worse than none: it would pick a transfer path
    /// the printer can no longer perform.
    /// </para>
    /// <para>
    /// <b>Why it matters at all:</b> Buddy sends no user agent, so the version is the only thing that
    /// separates one Buddy from another - and they are not interchangeable. What
    /// <c>START_CONNECT_DOWNLOAD</c> means moved twice across releases (see
    /// <see cref="PrinterDialect"/>), so anything that ever needs to tell 4.6.1 from 6.2.6 needs this.
    /// Nothing branches on it today; the encrypted download works for every version, which is why it
    /// is what Buddy is sent.
    /// </para>
    /// </remarks>
    private string? _firmwareVersion;

    /// <summary>
    /// What is at the other end of this connection, as it announced itself and as it has since
    /// described itself.
    /// </summary>
    /// <remarks>
    /// A socket connection announces nothing at connect - only Buddy opens one - so what is known
    /// about it arrives later, in <c>INFO</c>.
    /// </remarks>
    public PrinterClient Client => (_connection is HttpPrinterConnection http ?
        http.Client :
        PrinterClient.Anonymous(PrinterTransport.WebSocket)).WithFirmware(_firmwareVersion);

    public Task Completion { get; }

    public ValueTask PostAsync(ConnectionMessage message, CancellationToken cancellationToken)
    {
        return _mailbox.Writer.WriteAsync(message, cancellationToken);
    }

    /// <summary>
    /// The <see cref="IPrinterLink"/> entry: an intent, translated here into this protocol's
    /// command because the connection is what knows it speaks Prusa Connect. An intent this
    /// protocol cannot express throws from the translator, before anything is written.
    /// </summary>
    public Task<CommandSendResult> SendAsync(IPrinterIntent intent, CancellationToken cancellationToken)
    {
        return SendCommandAsync(PrusaIntentTranslator.ToCommand(intent), cancellationToken);
    }

    public async Task<CommandSendResult> SendCommandAsync(ISendableCommand command, CancellationToken cancellationToken)
    {
        // RunContinuationsAsynchronously: the loop completes this while processing the printer's
        // answering event; without the flag the caller's continuation would run inline on the loop,
        // delaying the next message until it's done.
        TaskCompletionSource<CommandSendResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SendCommandMessage send = new(command, completion, cancellationToken);

        try
        {
            await _mailbox.Writer.WriteAsync(send, cancellationToken);
        }
        catch (ChannelClosedException)
        {
            // Mailbox already completed: the connection is gone (or going). The message never
            // entered the mailbox, so nothing will ever answer it - report that directly.
            return new CommandSendResult(CommandSendOutcome.NotConnected, null);
        }

        try
        {
            // WaitAsync binds only the caller's own token. Disconnect and timeout complete the task
            // itself, from the loop.
            return await completion.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (send.TryAbandon())
            {
                // Still queued, and now the loop will drop it unread: nothing reached the printer.
                throw;
            }

            // The loop has it, and the token says only that this caller has stopped, not where the
            // command is - a poll may already have taken it. The loop knows, so it is asked: a command
            // it can still keep from the printer comes back cancelled, one the printer has as
            // CommandCancelledAfterDelivery. TryWrite, because a full mailbox must not hold a caller
            // that is leaving; the loop also reads the token wherever that answer is decided, so a
            // lost request costs only the bound.
            _mailbox.Writer.TryWrite(new CancelSendMessage(completion));

            try
            {
                return await completion.Task.WaitAsync(SendTimeout);
            }
            catch (TimeoutException)
            {
                // A loop this slow to answer may be mid-write of this very command. Undecided is
                // reported as delivered, the answer that cannot leave the printer fetching nothing.
                throw new Exceptions.CommandCancelledAfterDeliveryException(_printerId, null, cancellationToken);
            }
        }
    }

    /// <summary>Completes the mailbox. The loop drains what is already queued, fails any in-flight
    /// command as <see cref="CommandSendOutcome.ConnectionLost"/> if the printer has it and as
    /// <see cref="CommandSendOutcome.NotConnected"/> if it does not, and exits - no cancellation token
    /// is threaded into the work at all.</summary>
    public void Complete()
    {
        // Set before completing the writer, so the loop can never dequeue a command without knowing
        // teardown has begun. The channel does not expose "writer completed" on its own - Reader
        // .Completion only finishes once the drain is over, which is too late to be useful here.
        _draining = true;

        _mailbox.Writer.TryComplete();
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                // Always drain what has already arrived before considering the deadline. The
                // timeout governs *waiting*, not processing: an ack sitting in the mailbox arrived
                // when it arrived, and reporting TimedOut because the loop was slow to reach it
                // would both lie to the caller and leave the ack to be persisted as an ordinary
                // unmatched event. FIFO bounds how far this can postpone the deadline - only
                // messages that genuinely arrived first can come between.
                if (!_mailbox.Reader.TryRead(out ConnectionMessage? message))
                {
                    if (_pending is null || _pending is { Acceptance: not null, Named: true })
                    {
                        // Nothing pending, or a command the printer has accepted and its telemetry names
                        // as running: that one ends with its answer, with telemetry that stops naming
                        // it, or with the connection, so nothing here has a deadline to keep.
                        if (!await _mailbox.Reader.WaitToReadAsync())
                        {
                            break;
                        }
                    }
                    else
                    {
                        // The one place a deadline exists: while a command is pending, wait for the
                        // next message only until its clock runs out - the response timeout once it
                        // is delivered, the collect timeout while it is parked. The token never
                        // touches the work itself - expiry is just "stop waiting", handled in one
                        // place, by the one owner of the pending state.
                        TimeSpan remaining = _pending.SentAt is long sentAt ?
                            _responseTimeout - Stopwatch.GetElapsedTime(sentAt) :
                            CollectTimeout - Stopwatch.GetElapsedTime(_pending.ParkedAt!.Value);

                        if (remaining <= TimeSpan.Zero)
                        {
                            ExpirePending();
                            continue;
                        }

                        using CancellationTokenSource deadline = new(remaining);

                        bool more;

                        try
                        {
                            more = await _mailbox.Reader.WaitToReadAsync(deadline.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            ExpirePending();
                            continue;
                        }

                        if (!more)
                        {
                            break;
                        }
                    }

                    continue;
                }

                try
                {
                    await HandleAsync(message);
                }
                catch (Exception e)
                {
                    // A message must never kill the loop: the connection would live on with an actor
                    // that answers nothing, and every later SendCommandAsync would hang - the actor
                    // owns the response timeout, so no caller has one of their own to fall back on.
                    if (message is SendCommandMessage send)
                    {
                        Fail(send.Completion, e);
                    }
                    else if (message is TakePendingCommandMessage take)
                    {
                        // A poll waits on this without a token of its own, so it is answered too:
                        // unanswered, the printer's request would hang until it gave up.
                        Fail(take.Completion, e);
                    }
                    else if (_faultWarnings.Record() is LogThrottleWindow window)
                    {
                        if (window.IsFirstOccurrence)
                        {
                            _logger.LogError(e, "unhandled error processing {MessageType}", message.GetType().Name);
                        }
                        else
                        {
                            _logger.LogError(e,
                                             "unhandled error processing {MessageType} - {Count} such fault(s) in the last {ElapsedSeconds:F0}s, {Total} since this connection opened. The latest fault's exception is attached.",
                                             message.GetType().Name, window.Count, window.Elapsed.TotalSeconds, window.Total);
                        }
                    }
                }
            }
        }
        finally
        {
            // Mailbox completed and drained: the connection is gone. A command still awaiting its
            // reply will never get one - fail it now rather than making the caller wait out the
            // response timeout. This line is what replaced the controller-finally-plus-exception-
            // filter dance.
            //
            // A command the printer has accepted is the exception: the printer has it and may still be
            // carrying it out, so its caller is told that instead.
            //
            // Otherwise the caller is told whether the printer had it. Delivered rather than SentAt,
            // which a poll's take stamps before its response is written: a poll overtaken by the
            // teardown leaves the command out, so that one never left.
            if (_pending?.Acceptance is not null)
            {
                SettleAsAccepted(_pending);
            }
            else if (_pending is { Delivered: true })
            {
                _pending.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.ConnectionLost, null)
                {
                    CommandId = _pending.CommandId,
                });
            }
            else
            {
                _pending?.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.NotConnected, null));
            }

            _pending = null;

            // A transfer in progress dies with the connection - there is no way to serve the rest,
            // and the printer will start over on reconnect with a fresh file_id. Disposing here is
            // what keeps a dropped connection mid-transfer from leaking the open file, and this is
            // the one place every connection's life ends.
            _transfer?.Content.Dispose();
            _transfer = null;
        }
    }

    private async Task HandleAsync(ConnectionMessage message)
    {
        switch (message)
        {
            case SendCommandMessage send:
                await HandleSendAsync(send);
                break;

            case InboundEventMessage inboundEvent:
                HandleEvent(inboundEvent);
                break;

            case InboundTelemetryMessage telemetry:
                EnqueueTelemetry(telemetry);
                break;

            case InboundTransferRequestMessage transferRequest:
                await HandleTransferRequestAsync(transferRequest.Request);
                break;

            case TakePendingCommandMessage take:
                HandleTakePending(take);
                break;

            case ReturnCollectedCommandMessage returned:
                await HandleReturnCollectedAsync(returned);
                break;

            case CommandDeliveredMessage delivered:
                HandleDelivered(delivered);
                break;

            case CancelSendMessage cancel:
                HandleCancelSend(cancel);
                break;
        }
    }

    /// <summary>
    /// The HTTP transport collecting: hands over whatever is parked and starts its response clock.
    /// </summary>
    /// <remarks>
    /// The clock starts here and not at the send, because this is the moment the printer has the
    /// command. Started at the send, a healthy printer with a 4-second poll interval would spend
    /// most of its allowance before it had seen anything, and a slow-but-honest one would be
    /// reported as unresponsive.
    /// </remarks>
    private void HandleTakePending(TakePendingCommandMessage take)
    {
        if (_draining)
        {
            // Queued before the teardown began. The loop's finally reports the command as never having
            // left, so it is kept here rather than handed to a poll that would have to know to drop it.
            take.Completion.TrySetResult(null);

            return;
        }

        // Polling at all, even with nothing to collect, is a printer collecting again.
        _uncollected = false;

        // A parked command whose caller has stopped waiting is kept from the printer. Read here as
        // well as on the caller's cancel request, because a poll already queued ahead of that request
        // would otherwise hand the command over regardless - and the caller, told it was cancelled,
        // would revoke whatever the printer then came back for.
        if (_pending is { SentAt: null } waiting && waiting.CallerToken.IsCancellationRequested)
        {
            WithdrawCancelled();
            take.Completion.TrySetResult(null);

            return;
        }

        PendingCommand? parked = _connection.TakeParkedCommand();

        if (parked is not null && _pending is { SentAt: null } && _pending.CommandId == parked.CommandId)
        {
            _pending = _pending with { SentAt = Stopwatch.GetTimestamp() };
        }

        take.Completion.TrySetResult(parked);
    }

    /// <summary>
    /// The HTTP transport giving back a command whose poll ended before the response was written:
    /// parked again, its response clock stopped, so the next poll collects it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this the command is lost twice over: the slot is empty, so the next poll gets a 204,
    /// and the response clock already running reports <c>ResponseTimedOut</c>, which tells the caller
    /// the printer may have it. It was never sent, and the queue treats "may have it" very
    /// differently from "never left".
    /// </para>
    /// <para>
    /// <b>The original collect deadline stands, not a fresh one.</b> <c>ParkedAt</c> is kept, so a
    /// printer whose polls keep failing still has the command withdrawn as <c>NotConnected</c> once
    /// <see cref="CollectTimeout"/> has passed since the send. Restarting it on every return would let
    /// such a printer hold the slot indefinitely.
    /// </para>
    /// <para>
    /// Ignored unless it is still the command in flight and still unanswered: a return that arrives
    /// after the response timeout, or after anything else took the slot, has nothing to give back to.
    /// A parked command always has <c>ParkedAt</c>, so a written one is never re-parked.
    /// </para>
    /// <para>
    /// <b>Withdrawn instead when its caller has stopped waiting.</b> The printer never had it, so it
    /// is settled as a cancellation like any other command kept from the printer.
    /// </para>
    /// </remarks>
    private async Task HandleReturnCollectedAsync(ReturnCollectedCommandMessage returned)
    {
        PendingCommand command = returned.Command;

        if (_pending is not { SentAt: not null, ParkedAt: not null, Delivered: false } pending ||
            pending.CommandId != command.CommandId)
        {
            return;
        }

        if (pending.CallerToken.IsCancellationRequested)
        {
            WithdrawCancelled();

            return;
        }

        await _connection.SendCommandAsync(command.CommandId, command.Command, CancellationToken.None, Dialect);

        _pending = pending with { SentAt = null };

        _logger.LogInformation("command {CommandId} ({Command}) was collected by a poll that ended before it was sent; parked again",
                               pending.CommandId, pending.WireName);
    }

    /// <summary>
    /// The HTTP transport confirming a command it took is going out: the printer has it now.
    /// </summary>
    /// <remarks>
    /// A command that expects no reply is settled here, as <see cref="CommandSendOutcome.Dispatched"/>,
    /// and gives up the slot: delivery is the whole of its outcome. One that expects a reply keeps the
    /// slot and its response clock, which has been running since the take.
    /// <para>
    /// <b>Refused once the teardown has begun</b>, for the reason the take is: the loop's finally
    /// reports the command <see cref="CommandSendOutcome.NotConnected"/>, so the poll must not carry
    /// it. A delivery that no longer matches the slot is still let go: its caller has already been
    /// answered, by the response timeout, which allows for the printer having it, or by the printer.
    /// </para>
    /// </remarks>
    private void HandleDelivered(CommandDeliveredMessage delivered)
    {
        if (_draining)
        {
            delivered.Completion.TrySetResult(false);

            return;
        }

        delivered.Completion.TrySetResult(true);

        if (_pending is not { SentAt: not null, Delivered: false } pending ||
            pending.CommandId != delivered.Command.CommandId)
        {
            return;
        }

        if (pending.ExpectsReply)
        {
            _pending = pending with { Delivered = true };
            TellIfCallerGone(_pending);

            return;
        }

        _pending = null;

        if (!TellIfCallerGone(pending))
        {
            pending.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.Dispatched, null)
            {
                CommandId = pending.CommandId,
            });
        }
    }

    /// <summary>
    /// Settles the send of a caller that has stopped waiting: withdrawn if the printer does not have it
    /// yet, reported as delivered if it does.
    /// </summary>
    /// <remarks>
    /// Nothing to do when the send no longer holds the slot - its own check cancelled it, or it was
    /// answered or refused before this arrived - nor while a poll holds it, because that poll's
    /// give-back or delivery is what decides, and both read the caller's token.
    /// </remarks>
    private void HandleCancelSend(CancelSendMessage cancel)
    {
        if (_pending is not Pending pending || !ReferenceEquals(pending.Completion, cancel.Completion))
        {
            return;
        }

        if (pending.SentAt is null)
        {
            WithdrawCancelled();
        }
        else if (pending.Delivered)
        {
            TellIfCallerGone(pending);
        }
    }

    /// <summary>
    /// Takes back a command whose caller stopped waiting before the printer had it, and settles it as
    /// cancelled.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="WithdrawParked"/>, says nothing about the printer, so the next send parks as
    /// usual rather than being refused as uncollected.
    /// </remarks>
    private void WithdrawCancelled()
    {
        Pending withdrawn = _pending!;

        _pending = null;
        _connection.TakeParkedCommand();
        _logger.LogDebug("command {CommandId} ({Command}) withdrawn before the printer had it: its caller stopped waiting",
                         withdrawn.CommandId, withdrawn.WireName);
        withdrawn.Completion.TrySetCanceled(withdrawn.CallerToken);
    }

    /// <summary>
    /// Tells a caller that has stopped waiting that the printer has its command. False, and nothing
    /// told, while the caller is still there.
    /// </summary>
    private bool TellIfCallerGone(Pending delivered)
    {
        if (!delivered.CallerToken.IsCancellationRequested)
        {
            return false;
        }

        Fail(delivered.Completion,
             new Exceptions.CommandCancelledAfterDeliveryException(_printerId, delivered.CommandId, delivered.CallerToken));

        return true;
    }

    private async Task HandleSendAsync(SendCommandMessage send)
    {
        // Checked before anything else, because everything else has a cost the caller is no longer
        // there to receive: writing to the printer, and taking the one in-flight slot until the
        // answer or the timeout. Posting and executing being separate steps is what makes this
        // possible at all - cancelling the caller ends its wait without touching the queued message.
        //
        // The window this closes is the whole queueing delay. What it cannot close is the few
        // instructions between here and the write completing, and that is deliberate: the send takes
        // CancellationToken.None because letting one caller's cancellation abort a write mid-frame
        // would corrupt the stream for every other user of this connection. A caller cancelled in
        // that window finds the send already taken, and asks this loop what became of it.
        if (!send.TryTake() || send.CallerToken.IsCancellationRequested)
        {
            send.Completion.TrySetCanceled(send.CallerToken);

            return;
        }

        if (_draining)
        {
            // Teardown has started and this was queued before anyone knew. Sending now would be
            // worse than useless: the answer could never be heard, so a command that might have
            // executed would end as ConnectionLost where refusing it here is a certain NotConnected.
            // On the clean-shutdown path the socket is still open at this point - IsOpen below would
            // not catch it - so the frame really would arrive.
            send.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.NotConnected, null));

            return;
        }

        if (_pending is { Acceptance: not null } running && send.Command.Preempts)
        {
            // The printer is running a command and this one stops it - the Python SDK runs a
            // priority command at once (command.py:53-61) - so the running one's caller is told what
            // is known, and the slot is this command's.
            _pending = null;
            _logger.LogInformation("command {CommandId} ({Command}) gave way to {Preempting} while running",
                                   running.CommandId, running.WireName, send.Command.WireName);
            SettleAsAccepted(running);
        }

        if (_pending is not null)
        {
            // One in-flight command per printer, matching the firmware's own limit
            // (connect.cpp:469-476 at the pinned ref). Enforced by an ordinary null check on
            // loop-only state - this used to be a ConcurrentDictionary.TryAdd acting as a mutex.
            send.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.AlreadyInFlight, null));

            return;
        }

        if (!_connection.IsOpen)
        {
            send.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.NotConnected, null));

            return;
        }

        if (_uncollected)
        {
            // The last command parked here was withdrawn uncollected and the printer has not polled
            // since, so this one would only wait out the same timeout. Nothing is parked.
            send.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.NotConnected, null));

            return;
        }

        // Completed here, as it takes the slot: the heaters as of the printer's last word and every
        // heater command of ours since - see ISendableCommand.AsSentWith.
        ISendableCommand command = send.Command.AsSentWith(KnownHeaterTargets());
        uint commandId = unchecked(++_lastCommandId);
        CommandHandover handover;

        try
        {
            // WaitAsync bounds the wait, never the write. The token stays None deliberately (see the
            // comment above); giving up on the wait leaves the send running, which is safe precisely
            // because the teardown this triggers disposes the socket and faults it. Encoding is the
            // connection's, since the two transports frame the same body differently.
            handover = await _connection.SendCommandAsync(commandId, command, CancellationToken.None, Dialect)
                                        .AsTask()
                                        .WaitAsync(SendTimeout);
        }
        catch (TimeoutException)
        {
            // The one stall nothing else bounds. The response timeout cannot help - it does not start
            // until this write returns - and the read loop is by now parked in PostAsync against a
            // full mailbox, so it will not notice the peer either. Left alone this leaks the request,
            // the socket and this actor, permanently and silently, while the printer's own 60s socket
            // timeout lets *it* reconnect and look healthy.
            //
            // So: give up on the connection rather than on the command. Completing the mailbox makes
            // the read loop's next PostAsync its ordinary exit, which unwinds to the session's
            // teardown, which disposes the socket, which faults the abandoned write.
            _logger.LogError(
                "writing {Command} did not complete within {SendTimeout}; abandoning the connection.",
                command.WireName, SendTimeout);

            Fail(send.Completion, new Exceptions.CommandSendTimedOutException(_printerId));

            _draining = true;
            _mailbox.Writer.TryComplete();

            return;
        }
        catch (Exception e)
        {
            // Never reached the printer, so nothing is pending - the caller gets the real error and
            // the next command can begin immediately.
            Fail(send.Completion, e);

            return;
        }

        // The wire name and the id, never the frame or the command's arguments. SetToken exists as a
        // command class already, and SET_TOKEN is the answer to a compromised printer
        // credential - so a payload-logging habit here would turn that fix into a
        // credential written to disk. Same rule as UnknownFieldTracker's.
        _logger.LogDebug("sent {Command} as command {CommandId}", command.WireName, commandId);

        // The exception to the rule above, and the only one: the traffic log is off by default,
        // writes to a file of its own rather than the operator's console, and redacts the argument
        // names that carry secrets - token, hash, key and iv among them. Placed after the handover
        // because a send that never reached the printer is not traffic.
        TrafficLog?.RecordOutbound(_printerId, commandId, command);

        bool written = handover == CommandHandover.Written;

        if (!command.ExpectsReply && written)
        {
            // Written and done: the printer cannot answer this command (RESET_PRINTER reboots instead
            // of replying), so holding the slot would block every later command until the response
            // timeout expired, and then report failure for a command that succeeded.
            //
            // Parked is different. The printer does not have it yet, so it holds the slot like any
            // other parked command - the one-in-flight rule, the collect clock and teardown all apply -
            // and is reported Dispatched when a poll delivers it.
            //
            // So this one logs "sent" and never logs an answer. That is the protocol, not a lost ack.
            send.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.Dispatched, null) { CommandId = commandId });

            return;
        }

        // Written: the response clock starts now. Otherwise the collect clock starts now, and the
        // response clock when the printer collects, in HandleTakePending, on this same loop. Every
        // pending command has exactly one clock running until the printer accepts it, so none is
        // waited on without a bound: from then on the printer's telemetry bounds it.
        long now = Stopwatch.GetTimestamp();

        _pending = new Pending(commandId,
                               command.WireName,
                               send.Completion,
                               written ? now : null,
                               written ? null : now,
                               command is SetLedIntensity light ? PrinterLighting.ReadBack(light.Intensity) : null,
                               command.ExpectsReply,
                               Delivered: written,
                               command.AcceptedIsAnswer,
                               Acceptance: null,
                               Named: false,
                               command.LeavesHeaters,
                               send.CallerToken);

        if (written)
        {
            // A caller that stopped during the write is told now, should its cancel request not have
            // fit in the mailbox.
            TellIfCallerGone(_pending);
        }
    }

    private void HandleEvent(InboundEventMessage message)
    {
        DTO.EventMessages.EventDTO eventDto = message.Event;

        // INFO is where a printer describes itself, and the version is the only thing that tells two
        // Buddys apart - they send no user agent. Taken as it passes rather than asked for, and kept
        // only for the life of this connection, which a firmware change ends.
        if (message.Identity?.Firmware is not null)
        {
            _firmwareVersion = message.Identity.Firmware;
        }

        if (message.Identity?.Tools is IReadOnlyList<PrinterToolUpdate> tools)
        {
            _slotMaterials = [];

            foreach (PrinterToolUpdate tool in tools)
            {
                _slotMaterials[tool.ToolNumber] = tool.Material;
            }
        }

        int? lightingIntensity = null;

        if (_pending is { Delivered: false } undelivered && eventDto.CommandId == undelivered.CommandId)
        {
            // The printer cannot answer what it has not been given, and a parked command's id is the
            // last one collected plus one. Matched, this would settle the caller and free the slot
            // while the command stayed parked for the next poll to run. Kept, the poll delivers it
            // and the printer's real answer settles it.
            _logger.LogDebug("event for command {CommandId} ({Command}), which the printer has not been given; not an answer",
                             undelivered.CommandId, undelivered.WireName);
        }
        else if (_pending is not null &&
                 eventDto.CommandId == _pending.CommandId &&
                 eventDto.EventType == PrinterEventType.Accepted)
        {
            // The printer has started on it, and will say how it ended in an event of its own - which
            // can still be a refusal: the Python SDK accepts every command before running it, and
            // firmware accepts gcode before running it in the background. Both name the command in
            // every telemetry message until it ends (__init__.py:340-341, render.cpp:253-255), and
            // send its last event before a telemetry message that no longer does.
            Pending accepted = _pending with { Acceptance = OutcomeOf(eventDto) };

            _pending = accepted;

            _logger.LogDebug("command {CommandId} ({Command}) accepted after {ElapsedMs:F0}ms; running until the printer says how it ended",
                             accepted.CommandId, accepted.WireName, ElapsedMilliseconds(accepted));

            if (accepted.AcceptedIsAnswer)
            {
                // Its caller wants to know it started. The command keeps the slot, since the printer
                // will take nothing else until it ends, and its end is still logged against it.
                SettleAsAccepted(accepted);
            }
        }
        else if (_pending is not null && eventDto.CommandId == _pending.CommandId)
        {
            Pending answered = _pending;

            _pending = null;

            // Only an answer correlated to the command says the setting took. A FINISHED arriving
            // after the response timeout has nothing to correlate with, and records nothing - the
            // printer's own next report will.
            if (eventDto.EventType == PrinterEventType.Finished)
            {
                lightingIntensity = answered.LightingIntensity;
                ApplyHeaterChange(answered.Leaves);
            }

            // The other half of the pair above, and the reason SentAt is on Pending at all: elapsed
            // is what separates a sluggish printer from a wedged one, and neither is visible from
            // the outcome alone. Reason is firmware's own rejection text (JC's macro strings), and
            // usually the only explanation of a Rejected - but it is whatever the far end wrote, so
            // it is cleaned and bounded like anything else off the wire.
            _logger.LogDebug(
                "command {CommandId} ({Command}) answered with {EventType} after {ElapsedMs:F0}ms{Reason} [{MachineReason}]",
                answered.CommandId,
                answered.WireName,
                eventDto.EventType,
                ElapsedMilliseconds(answered),
                eventDto.Reason is null ? string.Empty : $": {LogText.Clean(eventDto.Reason, MaxLoggedReasonLength)}",
                LogText.Clean(eventDto.MachineReason, MaxLoggedReasonLength));

            // Data rides on the result rather than the outcome, and never reaches the log line above:
            // a payload is the one part of an answer that can carry anything, and FILE_INFO's runs to
            // ~90 KB with a preview in it. PrinterCommandService is the only thing that reads it.
            answered.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.Completed, OutcomeOf(eventDto), eventDto.Data)
            {
                CommandId = answered.CommandId,
            });
        }

        EndTransferIfTerminal(eventDto);

        // Answering a command doesn't consume the event - it is still an ordinary event
        // (Finished/Rejected/StateChanged) and is persisted like any other. Mapping happens here,
        // at the last point that knows this connection speaks Prusa Connect; an unmapped wire
        // value's throw is the loop's throttled catch-all's business, costing one message and one
        // aggregated log line, never the connection. The ack correlation above already ran, so a
        // command's caller is unaffected either way.
        _sink.Enqueue(_printerId, message.ReceivedAt, PrusaTelemetryMapping.ToRecord(eventDto, message.Identity) with
        {
            LightingIntensity = lightingIntensity,
        });
    }

    /// <summary>
    /// Converts at the edge and hands the sink the neutral currency - the last point that knows
    /// this connection speaks Prusa Connect. Deliberately no try/catch of its own: an unmapped
    /// wire state (ParseWireState's loud throw) is
    /// handled by the loop's throttled catch-all, which drops the one message and aggregates the
    /// logging - a local catch here would log unthrottled at wire rate, the exact flood
    /// <see cref="Services.LogThrottle"/> exists to prevent.
    /// </summary>
    private void EnqueueTelemetry(InboundTelemetryMessage telemetry)
    {
        if (telemetry.Telemetry.Tools is not null)
        {
            // Firmware 8.0's typed tools, put into the fields it sent before, ahead of everything
            // that reads them - the heater targets below as much as the conversion at the end.
            TypedToolReporting.FillFlatFields(telemetry.Telemetry, _slotMaterials);

            if (_slotMaterials is null)
            {
                AskForInfo();
            }
        }

        _transferSlot = telemetry.Telemetry.TransferId is null ? TransferSlot.Free : TransferSlot.Taken;

        RecordHeaterReport(telemetry.Telemetry);

        if (_pending is { Delivered: true, Named: false } unnamed && telemetry.Telemetry.CommandId == unnamed.CommandId)
        {
            _pending = unnamed with { Named = true };
        }
        else if (_pending is { Acceptance: not null, Named: true } running && telemetry.Telemetry.CommandId != running.CommandId)
        {
            // The printer no longer names the command it accepted, so it has ended, and the event
            // saying how did not reach us. The acceptance is all that is known.
            _pending = null;
            _logger.LogInformation("command {CommandId} ({Command}) ended after {ElapsedMs:F0}ms without an answer reaching us; answered as accepted",
                                   running.CommandId, running.WireName, ElapsedMilliseconds(running));
            SettleAsAccepted(running);
        }

        _sink.Enqueue(_printerId, telemetry.ReceivedAt, PrusaTelemetryMapping.ToUpdate(telemetry.Telemetry));
    }

    /// <summary>
    /// Asks the printer for an <c>INFO</c>, through this loop's own mailbox, while this connection has
    /// heard none and the command slot is free.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Firmware does not send one on every connection</b>: only at boot, when what it describes
    /// changes, and once it has gone ten seconds without reaching the server (<c>planner.cpp</c>'s
    /// <c>RECONNECT_AFTER</c>). From 8.0 the material is reported only there, so after a quick
    /// reconnect it would stay unknown until a spool changed.
    /// </para>
    /// <para>
    /// <b>Only into a free slot, and no more often than <see cref="InfoAskInterval"/></b>: the
    /// printer runs one command at a time, and while this one is out a caller's command is refused as
    /// in flight. It is answered within a telemetry round trip, so that window is short; a slot that
    /// is busy is asked about again on a later message. Nothing waits on the answer, which arrives as
    /// an ordinary <c>INFO</c> and is read where every <c>INFO</c> is.
    /// </para>
    /// </remarks>
    private void AskForInfo()
    {
        if (_pending is not null || _draining || _uncollected || !_connection.IsOpen)
        {
            return;
        }

        if (_infoAskedAt is long askedAt && Stopwatch.GetElapsedTime(askedAt) < InfoAskInterval)
        {
            return;
        }

        TaskCompletionSource<CommandSendResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (_mailbox.Writer.TryWrite(new SendCommandMessage(new SendInfo(), completion, CancellationToken.None)))
        {
            _infoAskedAt = Stopwatch.GetTimestamp();
            _logger.LogDebug("no INFO on this connection yet; asking for one");
        }
    }

    /// <summary>
    /// Answers one range request with the bytes it asked for - or, when it cannot be answered, ends
    /// the transfer deliberately rather than leaving it hanging.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Serve the whole range or fail it.</b> Firmware's inline engine carries no timestamp
    /// (<c>Download::Inline</c>, download.hpp:138-151) and therefore no stall timeout: a short answer
    /// leaves the printer waiting forever, mid-print, with nothing to break the deadlock. A
    /// zero-length chunk is its defined "error indicated by server" signal (download.cpp:556-577),
    /// which is the one way to end a transfer promptly - so this sends the header alone when it must
    /// give up, and never as a side effect of anything else.
    /// </para>
    /// <para>
    /// Requests are strictly sequential (download.cpp:526-554), so there is never more than one of
    /// these in flight for a printer, and no queue to manage.
    /// </para>
    /// </remarks>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
                     Justification = "Ownership moves to _transfer; disposed by the loop's finally or by FailTransferAsync.")]
    private async Task HandleTransferRequestAsync(InlineRequestDTO request)
    {
        // A hash means "this is the first request of a negotiation" - firmware sends the details
        // block once per negotiation and omits it thereafter (render.cpp:104-108). Note *per
        // negotiation*, not per transfer: a RangeJump restarts the download with a fresh random
        // file_id and re-sends the hash (transfer.cpp:161-223), and plain gcode over 512 KiB always
        // does one, because it fetches the last 50 000 bytes first so GcodeInfo can scan the preview
        // and only then jumps to the body (transfer.cpp:34-49, :225-236). So a hash-bearing request
        // must always (re)bind the file_id - treating a familiar hash with an unfamiliar file_id as
        // a foreign transfer would ignore the jump, and the printer would wait forever for a chunk
        // that never comes.
        if (request.Hash is not null)
        {
            if (_transfer is not null && _transfer.Hash == request.Hash)
            {
                // Same content, renegotiated. Keep the open handle and adopt the new id.
                _transfer = _transfer with { FileId = request.FileId };
            }
            else if (_contentStore.TryOpen(request.Hash, _printerId, out ITransferContent? content))
            {
                _transfer?.Content.Dispose();

                // Ownership moves to _transfer, which the loop's finally disposes when the
                // connection ends, and FailTransferAsync disposes when the transfer ends early.
                // CA2000 cannot see across those, hence the suppression rather than a using.
                _transfer = new ActiveTransfer(request.Hash, content, request.FileId, request.TransferId);
            }
            else
            {
                // Ordinary rather than alarming: a printer resuming a transfer we have forgotten
                // across a restart looks exactly like this.
                _logger.LogInformation("transfer request for unknown hash, failing it");
                await FailTransferAsync(request.FileId);

                return;
            }
        }

        if (_transfer is null)
        {
            // No hash and no active transfer: a stray request, most likely for a transfer that ended
            // while this was in flight. Firmware blackholes our stray chunks the same way
            // (planner.cpp:1191-1200), so failing it is the symmetric, harmless answer.
            _logger.LogDebug("transfer request with no active transfer");
            await FailTransferAsync(request.FileId);

            return;
        }

        if (request.FileId != _transfer.FileId)
        {
            // A different transfer's request. Answering it with this transfer's bytes is precisely
            // what firmware's file_id check exists to catch, and would kill a live print.
            _logger.LogWarning("transfer request for file_id {Requested}, active is {Active}",
                               request.FileId, _transfer.FileId);

            return;
        }

        long count = request.End - request.Start + 1; // End is inclusive (download.cpp:489).

        if (count <= 0 || request.Start < 0 || request.End >= _transfer.Content.Length)
        {
            _logger.LogWarning("transfer request {Start}..{End} outside the {Length}-byte file",
                               request.Start, request.End, _transfer.Content.Length);
            await FailTransferAsync(request.FileId);

            return;
        }

        byte[] header = ChunkWireEncoder.EncodeHeader(request.FileId);

        try
        {
            // Same discipline as HandleSendAsync: bound the wait, never the write. A chunk send is
            // reads and writes interleaved, and neither has any other bound - the reads because a
            // data directory can be a network mount, the writes because a peer can stop draining.
            await ChunkStreaming.SendChunkAsync(header, _transfer.Content, request.Start, count, CancellationToken.None)
                                .AsTask()
                                .WaitAsync(SendTimeout);
        }
        catch (TimeoutException)
        {
            // Give up on the connection, not the chunk - the same conclusion HandleSendAsync reaches,
            // and for the same reason: nothing else can break a stalled write, and the printer's own
            // 60s socket timeout lets it reconnect while our side would leak silently.
            _logger.LogError("transfer chunk write did not finish within {Timeout}, abandoning the connection",
                             SendTimeout);
            Complete();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The read failed or the socket went away mid-chunk. Tell the printer, so a print that
            // will never complete stops waiting for us.
            _logger.LogWarning(e, "transfer chunk failed");
            await FailTransferAsync(request.FileId);
        }
    }

    /// <summary>
    /// Releases the transfer's content when the printer says the transfer has ended - successfully or
    /// otherwise. Without this, a completed transfer's file handle would stay open until the
    /// connection itself ended, which for a printer that stays connected for weeks means indefinitely.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Matched on <c>transfer_id</c>, which the terminal events carry at the root and which the first
    /// range request gave us. Not on <c>file_id</c>, which a <c>RangeJump</c> changes, and not on
    /// "any terminal event": the printer's transfer slot is shared with PrusaLink uploads
    /// (<c>Monitor::Type</c>, monitor.hpp:85-98), and an event ending one of those must not release a
    /// download of ours. Only one transfer of any kind runs at a time, so in practice these coincide -
    /// matching on the id costs one comparison and removes the need to rely on that.
    /// </para>
    /// <para>
    /// Nothing is sent here. These events are unsolicited reports that it is already over; a chunk or
    /// a failure signal now would be answering a question nobody asked.
    /// </para>
    /// </remarks>
    private void EndTransferIfTerminal(DTO.EventMessages.EventDTO eventDto)
    {
        if (eventDto.EventType is not (Model.PrinterEventType.TransferFinished or Model.PrinterEventType.TransferAborted or
            Model.PrinterEventType.TransferStopped))
        {
            return;
        }

        if (_transfer is null)
        {
            // No inline transfer, so this ended a download the actor never saw the token for - an
            // encrypted fetch or the SDK's raw one, both separate HTTP requests. The store knows
            // which offers were this printer's; it releases the idle ones, which are that transfer
            // and anything a timed-out send left behind.
            _logger.LogDebug("{EventType} with no inline transfer open - releasing this printer's idle offers",
                             eventDto.EventType);
            _contentStore.Release(_printerId, hash: null);

            return;
        }

        if (_transfer.TransferId is not null && eventDto.TransferId != _transfer.TransferId)
        {
            _logger.LogDebug("{EventType} for transfer {Reported}, ours is {Ours} - leaving it open",
                             eventDto.EventType, eventDto.TransferId, _transfer.TransferId);

            return;
        }

        _logger.LogDebug("transfer ended with {EventType}", eventDto.EventType);

        // The view first, so the offer is idle when it is released and the handle closes now rather
        // than when this borrowed view is finally disposed.
        string hash = _transfer.Hash;
        _transfer.Content.Dispose();
        _transfer = null;
        _contentStore.Release(_printerId, hash);
    }

    /// <summary>
    /// Ends a transfer the deliberate way: a chunk with a header and no payload, which firmware reads
    /// as "error indicated by server" (download.cpp:556-577).
    /// </summary>
    /// <remarks>
    /// The only place allowed to send an empty chunk. Everywhere else it would be a silent
    /// print-killer, which is why the zero-length case is not reachable from the normal send path.
    /// </remarks>
    private async Task FailTransferAsync(uint fileId)
    {
        _transfer?.Content.Dispose();
        _transfer = null;

        try
        {
            await ChunkStreaming.SendEmptyChunkAsync(ChunkWireEncoder.EncodeHeader(fileId), CancellationToken.None)
                                .AsTask()
                                .WaitAsync(SendTimeout);
        }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Best effort - the connection is already in trouble if this fails, and the printer will
            // notice that separately.
            _logger.LogDebug(e, "could not signal transfer failure");
        }
    }

    /// <summary>
    /// How long a command took to be answered, for the log. Only a delivered command is answered, and
    /// a delivered command's response clock is always running.
    /// </summary>
    private static double ElapsedMilliseconds(Pending answered)
    {
        return Stopwatch.GetElapsedTime(answered.SentAt!.Value).TotalMilliseconds;
    }

    private void ExpirePending()
    {
        if (_pending!.SentAt is null)
        {
            WithdrawParked();
        }
        else
        {
            TimeOutPending();
        }
    }

    /// <summary>
    /// Takes back a parked command the printer has not collected within <see cref="CollectTimeout"/>,
    /// and tells its caller it never left.
    /// </summary>
    /// <remarks>
    /// Taken off the connection, not just forgotten here: a poll arriving later must find nothing,
    /// or the printer would act on a command whose caller has already been told it did not happen.
    /// Both slots are loop-owned, so the withdrawal and a collect cannot interleave - a collect
    /// already in the mailbox is drained before the deadline is looked at, and wins.
    /// </remarks>
    private void WithdrawParked()
    {
        Pending withdrawn = _pending!;

        _pending = null;
        _uncollected = true;
        _connection.TakeParkedCommand();
        _logger.LogWarning("command {CommandId} ({Command}) was not collected within {CollectTimeout}; withdrawn",
                           withdrawn.CommandId, withdrawn.WireName, CollectTimeout);
        withdrawn.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.NotConnected, null));
    }

    private void TimeOutPending()
    {
        Pending expired = _pending!;

        _pending = null;

        if (expired.Acceptance is not null)
        {
            // Accepted, and neither answered nor named by telemetry in the time - a short command whose
            // answer went missing before any report named it. The printer did take it.
            _logger.LogInformation("command {CommandId} ({Command}) was accepted and neither answered nor reported running within {ResponseTimeout}; answered as accepted",
                                   expired.CommandId, expired.WireName, _responseTimeout);
            SettleAsAccepted(expired);

            return;
        }

        _logger.LogWarning("command {CommandId} ({Command}) timed out waiting for a reply",
                           expired.CommandId, expired.WireName);
        expired.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.ResponseTimedOut, null)
        {
            CommandId = expired.CommandId,
        });
    }

    /// <summary>
    /// Tells the caller of a command the printer accepted that it was accepted, which is all that is
    /// known until the printer says how it ended.
    /// </summary>
    /// <remarks>
    /// Nothing for a caller already told, which a command whose acceptance is its answer has been.
    /// </remarks>
    private static void SettleAsAccepted(Pending accepted)
    {
        accepted.Completion.TrySetResult(new CommandSendResult(CommandSendOutcome.Completed, accepted.Acceptance, null)
        {
            CommandId = accepted.CommandId,
        });
    }

    /// <summary>
    /// Takes the heater targets a report carries: the printer's word, which confirms a change of ours or
    /// replaces it - unless, inside <see cref="UnconfirmedHeaterWindow"/>, it is the value from before
    /// the change, which a stale snapshot carries. That is still the last report.
    /// </summary>
    /// <remarks>
    /// A report without the field - Buddy's reduced telemetry, or PrusaLink with nothing changed - leaves
    /// both alone.
    /// </remarks>
    private void RecordHeaterReport(DTO.Telemetry.TelemetryDTO telemetry)
    {
        if (WholeDegrees(telemetry.TargetNozzleTemperature) is int nozzle)
        {
            _reportedNozzle = nozzle;

            if (!IsStale(nozzle, _nozzleBefore, _nozzleSetAt))
            {
                _nozzleTarget = nozzle;
                _nozzleSetAt = null;
            }
        }

        if (WholeDegrees(telemetry.TargetBedTemperature) is int bed)
        {
            _reportedBed = bed;

            if (!IsStale(bed, _bedBefore, _bedSetAt))
            {
                _bedTarget = bed;
                _bedSetAt = null;
            }
        }
    }

    /// <summary>
    /// Applies what a finished command left the heaters at, to stand until a report confirms or replaces
    /// it - or <see cref="UnconfirmedHeaterWindow"/> passes without one.
    /// </summary>
    private void ApplyHeaterChange(HeaterChange? change)
    {
        long now = Stopwatch.GetTimestamp();

        if (change?.Nozzle is int nozzle)
        {
            _nozzleTarget = nozzle;
            _nozzleSetAt = nozzle == _reportedNozzle ? null : now;
            _nozzleBefore = _reportedNozzle;
        }

        if (change?.Bed is int bed)
        {
            _bedTarget = bed;
            _bedSetAt = bed == _reportedBed ? null : now;
            _bedBefore = _reportedBed;
        }
    }

    /// <summary>
    /// The heater targets as this connection knows them now, 0 for one never reported.
    /// </summary>
    private HeaterTargets KnownHeaterTargets()
    {
        return new HeaterTargets(Known(_nozzleTarget, _reportedNozzle, _nozzleSetAt) ?? 0,
                                 Known(_bedTarget, _reportedBed, _bedSetAt) ?? 0);
    }

    private int? Known(int? target, int? reported, long? setAt)
    {
        return setAt is long at && Stopwatch.GetElapsedTime(at) > UnconfirmedHeaterWindow ? reported : target;
    }

    /// <summary>
    /// Whether a report of <paramref name="value"/> is the value from before a change of ours not yet
    /// confirmed - a snapshot the printer sent before it had caught up.
    /// </summary>
    /// <remarks>
    /// No window here: once <see cref="UnconfirmedHeaterWindow"/> has passed, <see cref="Known"/> hands
    /// over to the last report, which such a report still is.
    /// </remarks>
    private static bool IsStale(int value, int? before, long? setAt)
    {
        return setAt is not null && value == before;
    }

    private static int? WholeDegrees(float? target)
    {
        return target is float value && float.IsFinite(value) ? (int)MathF.Round(value) : null;
    }

    /// <summary>
    /// The outcome an event carrying a command's id reports for it.
    /// </summary>
    private static CommandOutcome OutcomeOf(DTO.EventMessages.EventDTO eventDto)
    {
        return new CommandOutcome(eventDto.EventType, eventDto.Reason)
        {
            MachineReason = eventDto.MachineReason,
            PrinterStatus = PrinterStatusExtensions.TryParseWireState(eventDto.Status),
            TransferId = eventDto.TransferId,
        };
    }
}
