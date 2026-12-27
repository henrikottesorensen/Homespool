using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

using NSubstitute;
using NSubstitute.Core;

using Homespool.Host.Exceptions;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.PrusaConnect.DTO.Transfers;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Telemetry;
using Homespool.Model;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterConnectionActor"/> - the single-threaded owner of one connection's command
/// state. Covers the same ground the deleted <c>PrinterCommandTransportTests</c> and
/// <c>PrinterCommandCorrelatorTests</c> did (send/ack correlation, one-in-flight, timeout,
/// disconnect-while-pending), plus the message routing to <see cref="ITelemetrySink"/> that used to
/// live in <c>MessageDispatcher</c>.
/// </summary>
public class PrinterConnectionActorTests
{
    /// <summary>
    /// An open connection that records every command handed to it into <paramref name="sentFrames"/>,
    /// as the frame a socket would have written. Tests read the command id back out of it afterwards.
    /// </summary>
    /// <remarks>
    /// The actor no longer encodes - the connection does, since the two transports frame the same
    /// body differently - so what crosses the seam is (id, command). Re-encoding it here, with the
    /// same encoder the WebSocket connection uses, keeps every assertion below reading a frame the
    /// way it always has, rather than teaching all of them the new seam.
    /// </remarks>
    private static IPrinterConnection OpenConnection(List<byte[]> sentFrames)
    {
        IPrinterConnection connection = OpenConnection();

        OnSend(connection, call => sentFrames.Add(FrameOf(call)));

        return connection;
    }

    /// <summary>
    /// As <see cref="OpenConnection(List{byte[]})"/>, with each write ending when the matching one of
    /// <paramref name="writes"/> does.
    /// </summary>
    /// <remarks>
    /// The response clock starts when the write ends, and the loop drains its mailbox before it looks at
    /// the clock. So an answer posted while the write is held is always in time, however long the
    /// machine stalls: a test that needs an answer to beat the response timeout holds the write.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly",
                     Justification = "NSubstitute call specification, not an invocation; each is backed by a Task.")]
    private static IPrinterConnection HeldConnection(List<byte[]> sentFrames, params Task<CommandHandover>[] writes)
    {
        IPrinterConnection connection = OpenConnection();
        Queue<Task<CommandHandover>> remaining = new(writes);

        connection.SendCommandAsync(default, default!, default)
                  .ReturnsForAnyArgs(_ => new ValueTask<CommandHandover>(remaining.Dequeue()));

        OnSend(connection, call => sentFrames.Add(FrameOf(call)));

        return connection;
    }

    /// <summary>The frame a socket would write for the command an actor just handed over.</summary>
    private static byte[] FrameOf(CallInfo call)
    {
        return CommandWireEncoder.Encode((uint)call[0]!, (ISendableCommand)call[1]!);
    }

    /// <summary>
    /// Configures what a substitute connection does when a frame is sent to it.
    /// </summary>
    /// <remarks>
    /// Exists to hold the suppression below in one place, over one line, rather than around each
    /// call site. NSubstitute reads the <c>SendAsync</c> here as the member being configured and
    /// never produces a <see cref="ValueTask"/> for anyone to consume - but CA2012 cannot tell that
    /// apart from a real one being dropped, and every form of the API trips it for a
    /// ValueTask-returning member.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly",
                     Justification = "NSubstitute call specification, not an invocation; no ValueTask is produced to consume.")]
    private static void OnSend(IPrinterConnection connection, Action<CallInfo> onSend)
    {
        connection.WhenForAnyArgs(c => c.SendCommandAsync(default, default!, default)).Do(onSend);
    }

    /// <summary>An open connection that accepts and discards whatever is written to it.</summary>
    /// <remarks>
    /// <b>The hand-over is stated rather than defaulted, and that is not decoration.</b> Until
    /// <see cref="CommandHandover"/> reserved its zero, an unconfigured substitute answered
    /// <see cref="CommandHandover.Written"/> by accident - so every test here that turns on the
    /// response clock was resting on which member happened to sit first, and would have gone on
    /// passing if the meaning of that slot had changed underneath it. A connection that accepts a
    /// write has written it, and now says so.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly",
                     Justification = "NSubstitute call specification, not an invocation; no ValueTask is produced to consume.")]
    private static IPrinterConnection OpenConnection()
    {
        IPrinterConnection connection = Substitute.For<IPrinterConnection>();
        connection.IsOpen.Returns(true);
        connection.SendCommandAsync(default, default!, default)
                  .ReturnsForAnyArgs(ValueTask.FromResult(CommandHandover.Written));

        return connection;
    }

    private static PrinterConnectionActor NewActor(IPrinterConnection connection,
                                                   ITelemetrySink? sink = null,
                                                   TimeSpan? responseTimeout = null,
                                                   int printerId = 1,
                                                   TimeSpan? sendTimeout = null,
                                                   ILogger<PrinterConnectionActor>? logger = null,
                                                   ITransferContentStore? contentStore = null,
                                                   TimeSpan? collectTimeout = null,
                                                   TimeSpan? heaterWindow = null,
                                                   TimeSpan? infoAskInterval = null)
    {
        return new(printerId, connection, sink ?? Substitute.For<ITelemetrySink>(),
                   logger ?? NullLogger<PrinterConnectionActor>.Instance, responseTimeout ?? TimeSpan.FromSeconds(10),
                   contentStore ?? Substitute.For<ITransferContentStore>())
        {
            SendTimeout = sendTimeout ?? TimeSpan.FromSeconds(30),
            CollectTimeout = collectTimeout ?? HttpPrinterConnection.IdleWindow,
            UnconfirmedHeaterWindow = heaterWindow ?? TimeSpan.FromSeconds(10),
            InfoAskInterval = infoAskInterval ?? TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>
    /// A connection whose <c>SendCommandAsync</c> never completes - a peer that is alive but has stopped
    /// draining its socket, which is the one stall nothing else in the system bounds.
    /// </summary>
    /// <remarks>
    /// Deliberately never completed, rather than delayed: the point is that no amount of waiting
    /// helps. Verified against a real socket that this is what happens - a WebSocket writing 256 KiB
    /// to a peer that accepts but never reads stays pending indefinitely, and only disposal ends it.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly",
                     Justification = "NSubstitute call specification, not an invocation - same case as OnSend above.")]
    private static IPrinterConnection WedgedConnection()
    {
        IPrinterConnection connection = Substitute.For<IPrinterConnection>();
        connection.IsOpen.Returns(true);
        connection.SendCommandAsync(default, default!, default)
                  .ReturnsForAnyArgs(_ => new ValueTask<CommandHandover>(new TaskCompletionSource<CommandHandover>().Task));

        return connection;
    }

    /// <summary>
    /// Polls until the actor's loop has observably processed a message, instead of a fixed sleep -
    /// the loop runs concurrently with the test, so "posted" and "processed" are different moments.
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue("the actor loop should have processed the message by now");
    }

    /// <summary>
    /// Waits until the actor has logged something containing <paramref name="fragment"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Waiting on the frame and then asserting on the log is a race, and it was a real one.</b> The
    /// actor writes the frame and logs on the <i>next</i> statement, so
    /// <c>sentFrames.Count == 1</c> becomes true one statement before the record it describes exists.
    /// The window is one statement wide on any machine; on a loaded ARM board it was wide enough to
    /// fail roughly 40% of full-suite runs while passing twelve of twelve in isolation.
    /// </para>
    /// <para>
    /// So a test that asserts on a log line waits for that line, not for the side effect beside it.
    /// Only the <i>send</i>-path tests need this: the ones that post an answering event and await the
    /// send task are ordered already, because the actor logs before completing the caller.
    /// </para>
    /// </remarks>
    private static async Task WaitForLogAsync(FakeLogger<PrinterConnectionActor> logger, string fragment)
    {
        for (int i = 0; i < 500 && !Logged(logger, fragment); i++)
        {
            await Task.Delay(10);
        }

        Logged(logger, fragment).Should().BeTrue($"the actor should have logged \"{fragment}\" by now");
    }

    private static bool Logged(FakeLogger<PrinterConnectionActor> logger, string fragment)
    {
        return logger.Collector.GetSnapshot()
                     .Any(record => record.Message.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>
    /// A generous ceiling on awaiting anything the actor is supposed to complete - a regression that
    /// leaves a task incomplete (e.g. a pending command not failed on mailbox completion) fails the
    /// test instead of hanging the suite. Same convention as the parsing tests' run ceiling.
    /// </summary>
    private static Task<T> Eventually<T>(Task<T> task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <inheritdoc cref="Eventually{T}"/>
    private static Task Eventually(Task task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>The actor assigns the command id internally; the frame it wrote to the connection is
    /// the only place to read it back from (bytes 1-8, 8 hex digits).</summary>
    private static uint CommandIdOf(byte[] frame)
    {
        return uint.Parse(System.Text.Encoding.ASCII.GetString(frame, 1, 8), System.Globalization.NumberStyles.HexNumber);
    }

    private static InboundEventMessage EventAnswering(uint commandId,
                                                      PrinterEventType eventType = PrinterEventType.Finished,
                                                      string? reason = null,
                                                      string? dataJson = null,
                                                      string? machineReason = null,
                                                      string state = "IDLE",
                                                      uint? transferId = null)
    {
        return new(DateTimeOffset.UtcNow, new EventDTO
        {
            Status = state,
            EventType = eventType,
            CommandId = commandId,
            Reason = reason,
            MachineReason = machineReason,
            TransferId = transferId,

            // Deserialised rather than JsonDocument.Parse'd: that is what the real path produces, and
            // it hands back an element backed by its own document rather than one holding a pooled
            // buffer that a test would have to remember to dispose.
            Data = dataJson is null ? null : JsonSerializer.Deserialize<JsonElement>(dataJson),
        });
    }

    /// <summary>
    /// The transfer slot is the printer's word from its latest telemetry: unreported until the first,
    /// taken while a <c>transfer_id</c> rides on it, free once one comes without.
    /// </summary>
    [Fact]
    public async Task TheTransferSlotIsWhatTheLatestTelemetrySaid()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink);

        actor.TransferSlot.Should().Be(TransferSlot.Unreported, "nothing has been said on this connection yet");

        // Act and assert - set before the sink hears of the message, so waiting on the sink is enough
        await actor.PostAsync(TelemetryReporting(transferId: 691988053), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);
        actor.TransferSlot.Should().Be(TransferSlot.Taken);

        await actor.PostAsync(TelemetryReporting(transferId: null), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2);
        actor.TransferSlot.Should().Be(TransferSlot.Free);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// An event's <c>transfer_id</c> does not take the slot: a transfer's terminal event names the
    /// transfer that has just ended, and arrives as the slot frees.
    /// </summary>
    [Fact]
    public async Task ATerminalEventNamingATransferLeavesTheSlotFree()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink);

        await actor.PostAsync(TelemetryReporting(transferId: null), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Act
        await actor.PostAsync(new InboundEventMessage(DateTimeOffset.UtcNow, new EventDTO
        {
            Status = "PRINTING",
            EventType = PrinterEventType.TransferFinished,
            TransferId = 691988053,
        }), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        // Assert
        actor.TransferSlot.Should().Be(TransferSlot.Free);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    private static InboundTelemetryMessage TelemetryReporting(uint? transferId)
    {
        return new(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING", TransferId = transferId });
    }

    [Fact]
    public async Task SendCommandAsyncReturnsNotConnectedWhenTheSocketIsClosed()
    {
        // Arrange
        IPrinterConnection connection = Substitute.For<IPrinterConnection>();
        connection.IsOpen.Returns(false);
        PrinterConnectionActor actor = NewActor(connection);

        // Act
        CommandSendResult result = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.NotConnected);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task SendCommandAsyncCompletesWhenTheAnsweringEventArrives()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Finished);
        sentFrames.Should().ContainSingle();

        // Answering a command doesn't consume the event: it must still reach the sink and be
        // persisted like any other (this is how command acks end up in PrinterEvents).
        //
        // Waited for, not read directly. HandleEvent completes the caller before calling the sink,
        // and RunContinuationsAsynchronously means that continuation resumes on another thread - so
        // the await above can return while the loop has not reached the sink yet. Reading straight
        // away passed on an idle machine and failed under load.
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        sink.EventCalls[0].printerId.Should().Be(1);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A lighting change the printer finishes is recorded on the answering event as the brightness
    /// the printer will now report - its own byte round trip, so 33 is recorded as 32.
    /// </summary>
    [Fact]
    public async Task AFinishedLightingChangeRecordsTheBrightnessThePrinterWillReport()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(PrusaConnect.Commands.SetLedIntensity.For(33),
                                                                  CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        sink.EventCalls[0].eventRecord.LightingIntensity.Should().Be(32, "firmware stores 33% as 84/255 and reports that as 32%");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A lighting change the printer refuses records nothing: the brightness it reports is still
    /// whatever it was.
    /// </summary>
    [Fact]
    public async Task ARefusedLightingChangeRecordsNoBrightness()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(PrusaConnect.Commands.SetLedIntensity.For(40),
                                                                  CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Rejected, "Missing or broken parameters"),
                              CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        sink.EventCalls[0].eventRecord.LightingIntensity.Should().BeNull();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The answer to any other command says nothing about the light, however it is answered.
    /// </summary>
    [Fact]
    public async Task AnAnswerToAnotherCommandRecordsNoBrightness()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        sink.EventCalls[0].eventRecord.LightingIntensity.Should().BeNull();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task RejectionReasonComesBackVerbatim()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SetPrinterIdle(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Rejected, "Can't set idle now"),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Response!.EventType.Should().Be(PrinterEventType.Rejected);
        result.Response.Reason.Should().Be("Can't set idle now");
        result.Data.Should().BeNull("an event that carried no data must not invent one");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Firmware's machine-readable rejection code reaches the caller beside the prose, because that
    /// is what a refusal should be classified on - the wording is free to change between releases.
    /// </summary>
    [Fact]
    public async Task MachineReasonComesBackBesideTheProse()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SetPrinterIdle(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act - a transfer refusal's shape: the busy-slot case, which is the one that is transient.
        await actor.PostAsync(
            EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Rejected, "Another transfer in progress",
                           machineReason: "TRANSFER_IN_PROGRESS"),
            CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Response!.MachineReason.Should().Be("TRANSFER_IN_PROGRESS",
                                                   "the code is the part a classifier can rely on across firmware releases");
        result.Response.Reason.Should().Be("Another transfer in progress",
                                           "the prose stays, because it is what a person reads");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The state the printer reported in its answer comes back beside the verdict: what a
    /// <c>SEND_STATE_INFO</c> is asked for, the printer's word as of its answer.
    /// </summary>
    [Fact]
    public async Task TheStateTheAnswerReportsComesBackWithIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SendStateInfo(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.StateChanged, state: "PRINTING"),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Response!.PrinterStatus.Should().Be(PrinterStatus.Printing);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The transfer the printer named in its answer comes back with it: what tells a <c>FILE_INFO</c>
    /// for a file still arriving from one for a whole file.
    /// </summary>
    [Fact]
    public async Task TheTransferTheAnswerNamesComesBackWithIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SendPlateInfo { Path = "/usb/PLATE.BGC" },
                                                                  CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.FileInfo, transferId: 687321792),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Response!.TransferId.Should().Be(687321792);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A state word this does not know leaves the answer's state null - the answer still arrives, and
    /// a caller asking for the state treats null as not knowing.
    /// </summary>
    [Fact]
    public async Task AnUnknownStateWordAnswersWithNoState()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SendStateInfo(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.StateChanged, state: "UNKNOWN"),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.PrinterStatus.Should().BeNull();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// An event carrying no code leaves it null rather than inventing one - most events carry none.
    /// </summary>
    [Fact]
    public async Task AnEventWithoutAMachineReasonLeavesItNull()
    {
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SetPrinterIdle(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Rejected, "Can't set idle now"),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        result.Response!.MachineReason.Should().BeNull();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The answering event's <c>data</c> reaches the caller that asked, intact.
    /// </summary>
    /// <remarks>
    /// Every other command is answered by its event <i>type</i> - <c>Finished</c> or
    /// <c>Rejected</c> - and needs nothing else. <c>SEND_FILE_INFO</c> is the first where the
    /// payload is the answer: a directory listing comes back as the <c>children</c> of a
    /// <c>FILE_INFO</c>, short name beside long, which is the shape this asserts on rather than
    /// merely checking something non-null arrived.
    /// </remarks>
    [Fact]
    public async Task TheAnsweringEventsPayloadReachesTheCallerThatAskedForIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        const string listing = """
                               {"children":[{"name":"MODEL~1.GCO","display_name":"model.gcode","size":614400,
                                             "read_only":false,"type":"PRINT_FILE"}],
                                "file_count":1,"display_name":"usb","type":"FOLDER","path":"/usb"}
                               """;

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.FileInfo, dataJson: listing),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Data.Should().NotBeNull();

        JsonElement child = result.Data!.Value.GetProperty("children").EnumerateArray().Single();

        child.GetProperty("name").GetString().Should().Be("MODEL~1.GCO");
        child.GetProperty("display_name").GetString().Should().Be("model.gcode");
        child.GetProperty("size").GetInt64().Should().Be(614400);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command the printer cannot answer completes as soon as its frame is written, and does not
    /// take the in-flight slot - because nothing would ever free it.
    /// </summary>
    /// <remarks>
    /// <c>RESET_PRINTER</c> is the real case: firmware's handler reboots the machine and the
    /// rejection built after it is annotated "We reach this place only if the reset_printer fails to
    /// execute" (planner.cpp:960-966). A capture shows Prusa's Connect sending it nine times over
    /// 57 s to a printer that had already gone down. Without this the caller would wait out the full
    /// response timeout and be told a working command had failed.
    /// </remarks>
    [Fact]
    public async Task AnUnanswerableCommandCompletesAsDispatchedAndFreesTheSlot()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        // Act
        CommandSendResult result = await Eventually(actor.SendCommandAsync(new ResetPrinter(), CancellationToken.None));

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Dispatched);
        result.Response.Should().BeNull("there is no answer to report, and inventing one would lie about the wire");
        sentFrames.Should().ContainSingle("the frame still goes out - only the waiting is skipped");

        // The slot is free: a following command is sent rather than refused as AlreadyInFlight.
        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 2);

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task SecondSendWhileOneIsPendingReturnsAlreadyInFlight()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> firstSend = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        CommandSendResult secondResult = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None));

        // Assert
        secondResult.Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight);
        sentFrames.Should().ContainSingle("the rejected second send must never reach the wire");

        // Cleanup: completing the mailbox resolves the first send too (as ConnectionLost).
        actor.Complete();
        (await Eventually(firstSend)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The printer disconnecting while a command is awaiting its reply. Where the old model needed a
    /// controller finally-block plus an exception filter to tell this apart from other cancellation
    /// causes, here it is the mailbox completing: the drain fails the pending command as
    /// ConnectionLost, because its frame was written and the printer may have acted on it.
    /// </summary>
    [Fact]
    public async Task CompletingTheMailboxWhileACommandIsPendingFailsItAsConnectionLost()
    {
        // Arrange
        List<byte[]> sentFrames = [];

        // Long timeout so a genuine timeout can't race the completion below and mask it.
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        actor.Complete();
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.ConnectionLost, "the frame was written, so the printer may have it");
        result.CommandId.Should().Be(CommandIdOf(sentFrames[0]));
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A connection ending while a command is still parked for a poll says the command never left, and
    /// one ending after a poll carried it says the connection was lost.
    /// </summary>
    /// <param name="collected">Whether a poll had taken the command and sent it.</param>
    /// <param name="expected">What its caller is told.</param>
    [Theory]
    [InlineData(false, CommandSendOutcome.NotConnected)]
    [InlineData(true, CommandSendOutcome.ConnectionLost)]
    public async Task ATeardownTellsAParkedCommandFromOneAPollCarried(bool collected, CommandSendOutcome expected)
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), responseTimeout: TimeSpan.FromSeconds(30));
        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        if (collected)
        {
            (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None))).Should().NotBeNull();
        }

        // Act
        actor.Complete();

        // Assert
        (await Eventually(send)).Outcome.Should().Be(expected);
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task SendCommandAsyncAfterTheMailboxIsCompletedReturnsNotConnected()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(OpenConnection());
        actor.Complete();
        await Eventually(actor.Completion);

        // Act
        CommandSendResult result = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));

        // Assert
        // The message never entered the mailbox (ChannelClosedException path), so nothing will ever
        // answer it - the caller finds out immediately instead of hanging.
        result.Outcome.Should().Be(CommandSendOutcome.NotConnected);
    }

    /// <summary>
    /// The caller's own token (e.g. the HTTP request itself being aborted) is a different case from
    /// disconnect or timeout and must not be swallowed into a CommandSendResult nobody will ever
    /// read - it propagates as an OperationCanceledException, which ASP.NET Core already handles.
    /// Here the frame is already written, so it is the kind that says the printer has the command.
    /// </summary>
    [Fact]
    public async Task SendCommandAsyncPropagatesCancellationFromTheCallersOwnToken()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), responseTimeout: TimeSpan.FromSeconds(30));

        using CancellationTokenSource cts = new();

        // Act
        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        await cts.CancelAsync();

        // Assert
        CommandCancelledAfterDeliveryException thrown =
            await Assert.ThrowsAsync<CommandCancelledAfterDeliveryException>(() => Eventually(sendTask));
        thrown.CommandId.Should().Be(CommandIdOf(sentFrames[0]));
        thrown.CancellationToken.Should().Be(cts.Token);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task SendCommandAsyncPropagatesAndDoesNotWedgeTheActorWhenTheConnectionThrows()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        bool failSends = true;

        IPrinterConnection connection = OpenConnection();
        OnSend(connection, call =>
        {
            if (failSends)
            {
                throw new InvalidOperationException("socket gone");
            }

            sentFrames.Add(FrameOf(call));
        });

        PrinterConnectionActor actor = NewActor(connection);

        // Act
        Func<Task> act = () => actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();

        // Not wedged: the failed send never became pending, so the next command proceeds normally.
        failSends = false;
        Task<CommandSendResult> retry = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);

        (await Eventually(retry)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command nobody answers is reported as timed out rather than waited on forever.
    /// </summary>
    /// <remarks>
    /// The deadline is deliberately tight, and can afford to be: nothing has to happen inside it
    /// except the deadline firing. Anything that has to <i>fit</i> in it belongs in
    /// <see cref="ASendAfterATimedOutCommandStillCompletes"/>, which is why that used to be the
    /// second half of this test and no longer is.
    /// </remarks>
    [Fact]
    public async Task SendCommandAsyncReturnsTimedOutWhenNoEventArrivesInTime()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(OpenConnection(), responseTimeout: TimeSpan.FromMilliseconds(50));

        // Act
        CommandSendResult result = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.ResponseTimedOut);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A timeout does not wedge the actor: the next command reaches the wire and is answered
    /// normally.
    /// </summary>
    /// <remarks>
    /// Apart from <see cref="SendCommandAsyncReturnsTimedOutWhenNoEventArrivesInTime"/> because the two
    /// halves want opposite things of one deadline: the first command has to run out of it, and the retry's
    /// answer has to beat it. The retry's write is held until its answer is in the mailbox, so the deadline
    /// can be as short as the first half likes.
    /// </remarks>
    [Fact]
    public async Task ASendAfterATimedOutCommandStillCompletes()
    {
        // Arrange - the timeout here is the premise, not the assertion; it is asserted so that a
        // regression turning it into something else fails as itself rather than as the retry.
        List<byte[]> sentFrames = [];
        TaskCompletionSource<CommandHandover> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PrinterConnectionActor actor = NewActor(HeldConnection(sentFrames, Task.FromResult(CommandHandover.Written), write.Task),
                                                responseTimeout: TimeSpan.FromMilliseconds(50));

        CommandSendResult timedOut = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));
        timedOut.Outcome.Should().Be(CommandSendOutcome.ResponseTimedOut);

        // Act
        Task<CommandSendResult> retry = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 2);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[1])), CancellationToken.None);
        write.SetResult(CommandHandover.Written);

        // Assert
        (await Eventually(retry)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task EventWithNonMatchingCommandIdLeavesThePendingCommandOutstanding()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        // Act
        await actor.PostAsync(EventAnswering(unchecked(commandId + 1)), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        // Assert
        // The unrelated event must not be mistaken for the answer - but it is still an event, and
        // still reaches the sink.
        sendTask.IsCompleted.Should().BeFalse();

        // The genuine answer still lands afterwards.
        await actor.PostAsync(EventAnswering(commandId), CancellationToken.None);
        (await Eventually(sendTask)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// <c>ACCEPTED</c> is not a command's answer: the caller waits on, holding the slot, for the event
    /// that says how the command ended - here a refusal.
    /// </summary>
    /// <remarks>
    /// The Python SDK accepts every command before running its handler (<c>Command.accept</c>,
    /// command.py:87-105), then sends the handler's own outcome (command.py:153-185). A download it
    /// cannot start because another is running is <c>REJECTED</c> only after the <c>ACCEPTED</c>
    /// (download.py:292-297), and a caller answered by the first would record the file as taken.
    /// </remarks>
    [Fact]
    public async Task AnAcceptedCommandIsAnsweredByTheEventThatEndsIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink, responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        // Act
        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Accepted), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        bool answeredByAcceptance = sendTask.IsCompleted;
        CommandSendResult meanwhile = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None));

        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Rejected, reason: "Another transfer in progress"),
                              CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        answeredByAcceptance.Should().BeFalse("ACCEPTED says the printer started, not how the command ended");
        meanwhile.Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight, "the printer is still on the first command");

        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Rejected);
        result.Response.Reason.Should().Be("Another transfer in progress");

        // Both events are still stored, the acceptance included.
        await WaitUntilAsync(() => sink.EventCalls.Count == 2);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command the printer has accepted is not timed out: it runs for as long as it takes, and is
    /// answered by the event that ends it.
    /// </summary>
    /// <remarks>
    /// The real case is a gcode that runs for minutes - an unload, or PrusaLink waiting for each line
    /// of a <c>GCODE</c> to be confirmed (<c>ExecuteGcode</c>, command_handlers.py:331-397). The
    /// response timeout is for a printer that has said nothing at all.
    /// </remarks>
    [Fact]
    public async Task AnAcceptedCommandOutlivesTheResponseTimeout()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        TaskCompletionSource<CommandHandover> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan responseTimeout = TimeSpan.FromMilliseconds(200);
        PrinterConnectionActor actor = NewActor(HeldConnection(sentFrames, write.Task), sink, responseTimeout: responseTimeout);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        // Both are in the mailbox before the write ends and the clock starts: a clock that ran out first would
        // end the command as one the printer never accepted, or never reported running.
        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Accepted), CancellationToken.None);
        await actor.PostAsync(TelemetryNaming(commandId), CancellationToken.None);
        write.SetResult(CommandHandover.Written);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Act - a fixed wait, because what is asserted is that nothing happens in it
        await Task.Delay(responseTimeout * 3, TestContext.Current.CancellationToken);
        bool endedMeanwhile = sendTask.IsCompleted;

        await actor.PostAsync(EventAnswering(commandId), CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        endedMeanwhile.Should().BeFalse("the printer accepted the command and reports it running, and has not said it ended");
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Finished);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A running command lasts while the printer's telemetry names it, and ends, answered as accepted,
    /// with the first telemetry that does not: its answer never reached us.
    /// </summary>
    /// <remarks>
    /// Both printers name the command they are running in every telemetry message - firmware for a
    /// background gcode (render.cpp:253-255), the Python SDK from acceptance until its handler returns
    /// (__init__.py:340-341) - and send the command's last event before a telemetry message without it.
    /// The SDK drops an event it is refused rather than sending it again, which is how an answer goes
    /// missing.
    /// </remarks>
    [Fact]
    public async Task ARunningCommandEndsAsAcceptedWhenTheTelemetryStopsNamingIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink, responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Accepted, state: "BUSY"), CancellationToken.None);

        // Act
        await actor.PostAsync(TelemetryNaming(commandId), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);
        bool endedWhileNamed = sendTask.IsCompleted;

        await actor.PostAsync(TelemetryNaming(commandId: null), CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        endedWhileNamed.Should().BeFalse("the printer still named the command it was running");
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Accepted);
        result.Response.PrinterStatus.Should().Be(PrinterStatus.Busy, "the outcome is the printer's own ACCEPTED");
        result.CommandId.Should().Be(commandId);

        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 2);

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    private static InboundTelemetryMessage TelemetryNaming(uint? commandId)
    {
        return new(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "BUSY", CommandId = commandId });
    }

    /// <summary>
    /// A connection ending while an accepted command is still running answers it as accepted: the
    /// printer has it, which <see cref="CommandSendOutcome.NotConnected"/> would deny.
    /// </summary>
    [Fact]
    public async Task ATeardownAfterAnAcceptanceAnswersAsAccepted()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink, responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Accepted), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        // Act
        actor.Complete();
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Accepted);

        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command whose acceptance is its answer has its caller answered by <c>ACCEPTED</c>, and keeps
    /// the slot until the printer says it ended: the printer takes nothing else meanwhile.
    /// </summary>
    [Fact]
    public async Task ACommandWhoseAcceptanceIsItsAnswerHoldsTheSlotUntilItEnds()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(UnloadFilament.ForTool(1), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        // Act
        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Accepted), CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        CommandSendResult meanwhile = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));

        await actor.PostAsync(EventAnswering(commandId), CancellationToken.None);
        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 2);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed);
        result.Response!.EventType.Should().Be(PrinterEventType.Accepted);
        meanwhile.Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight, "the unload is still running");

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A reset is sent while the printer runs a command, which gives way and is answered as accepted.
    /// </summary>
    /// <remarks>
    /// The Python SDK stops the running command for its one priority command and runs that at once
    /// (command.py:53-61).
    /// </remarks>
    [Fact]
    public async Task AResetPreemptsARunningCommand()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> running = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Accepted), CancellationToken.None);

        // Act
        CommandSendResult reset = await Eventually(actor.SendCommandAsync(new ResetPrinter(), CancellationToken.None));
        CommandSendResult preempted = await Eventually(running);

        // Assert
        reset.Outcome.Should().Be(CommandSendOutcome.Dispatched);
        sentFrames.Should().HaveCount(2, "the reset went out");
        preempted.Outcome.Should().Be(CommandSendOutcome.Completed);
        preempted.Response!.EventType.Should().Be(PrinterEventType.Accepted);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// An accepted command the printer's telemetry has never named is answered as accepted when the
    /// response timeout runs out - a short command whose answer went missing before any report named
    /// it - rather than waited on for ever.
    /// </summary>
    /// <remarks>
    /// The write is held until the <c>ACCEPTED</c> is in the mailbox, since the clock starts as the write
    /// ends: run out before the acceptance, it would answer the command as timed out instead.
    /// </remarks>
    [Fact]
    public async Task AnAcceptedCommandNeverReportedRunningIsAnsweredAsAcceptedAtTheResponseTimeout()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        TaskCompletionSource<CommandHandover> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PrinterConnectionActor actor = NewActor(HeldConnection(sentFrames, write.Task), responseTimeout: TimeSpan.FromMilliseconds(50));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Accepted), CancellationToken.None);
        write.SetResult(CommandHandover.Written);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.Completed, "the printer did take it");
        result.Response!.EventType.Should().Be(PrinterEventType.Accepted);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Telemetry that does not name an accepted command ends it only once telemetry has named it.
    /// </summary>
    /// <remarks>
    /// The Python SDK builds telemetry on a thread of its own (PrusaLink's <c>TelemetryPasser</c>,
    /// telemetry_passer.py:96 and 175): one built just before the command was accepted can be queued
    /// just after the <c>ACCEPTED</c>, and one still naming the previous command can arrive after that
    /// command's answer, while the next is running.
    /// </remarks>
    [Fact]
    public async Task TelemetryNotNamingACommandEndsItOnlyOnceTelemetryHasNamedIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink, responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Accepted), CancellationToken.None);

        // Act
        await actor.PostAsync(TelemetryNaming(commandId: null), CancellationToken.None);
        await actor.PostAsync(TelemetryNaming(unchecked(commandId - 1)), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2);
        bool endedBeforeNamed = sendTask.IsCompleted;

        await actor.PostAsync(TelemetryNaming(commandId), CancellationToken.None);
        await actor.PostAsync(TelemetryNaming(commandId: null), CancellationToken.None);
        CommandSendResult result = await Eventually(sendTask);

        // Assert
        endedBeforeNamed.Should().BeFalse("nothing had yet said the printer was running it");
        result.Response!.EventType.Should().Be(PrinterEventType.Accepted);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command completed from the heaters gets the target the printer last reported - and 0 for one
    /// never reported, so an unknown heater is left off rather than hot.
    /// </summary>
    [Theory]
    [InlineData(230f, 230)]
    [InlineData(null, 0)]
    public async Task ACommandIsCompletedFromTheLastReportedHeaterTargets(float? reported, int after)
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink, responseTimeout: TimeSpan.FromSeconds(30));

        await actor.PostAsync(TelemetryTargeting(nozzle: reported, bed: 60f), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Act
        _ = actor.SendCommandAsync(new UnloadFilamentAt(215), CancellationToken.None);
        await WaitUntilAsync(() => sent.Count == 1);

        // Assert
        sent[0].Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(after);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A heater command of ours, once finished, outranks the printer's last report - but only until
    /// the window passes with no report confirming it, after which the printer's last word stands again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The second half is the case a review found: we set 215 from a reported 0, somebody sets it back
    /// to 0 at the panel before the printer's next report, and PrusaLink - which reports a target only
    /// when it changes - never reports anything. Held for ever, every later unload would put the nozzle
    /// back to 215.
    /// </para>
    /// <para>
    /// The first half is why it outranks the report at all: a second unload straight after a first,
    /// before the printer has reported the first one's reset, must not see the first one's unload
    /// temperature.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AnUnconfirmedHeaterChangeOfOursGivesWayToTheLastReportAfterTheWindow()
    {
        // Arrange - a window each, one that cannot pass during the test and one that is waited out, so
        // a slow machine can only make each half surer
        TimeSpan passing = TimeSpan.FromMilliseconds(50);

        // Act
        ISendableCommand withinWindow = await UnloadAfterOurHeaterChangeAsync(window: TimeSpan.FromHours(1), wait: TimeSpan.Zero);
        ISendableCommand afterWindow = await UnloadAfterOurHeaterChangeAsync(window: passing, wait: passing * 2);

        // Assert
        withinWindow.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(215, "our own change, not yet reported");
        afterWindow.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(0, "nothing confirmed it, so the printer's last word stands");
    }

    /// <summary>
    /// A report of the value we set confirms it, and it stands past the window.
    /// </summary>
    [Fact]
    public async Task AReportOfOurOwnHeaterChangeConfirmsIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        TimeSpan window = TimeSpan.FromMilliseconds(300);
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink,
                                                responseTimeout: TimeSpan.FromSeconds(30), heaterWindow: window);

        await ReportAsync(actor, sink, nozzle: 0f);
        await FinishAsync(actor, sent, sentFrames, new SetNozzleTemperature(215));

        // Act
        await ReportAsync(actor, sink, nozzle: 215f);
        await Task.Delay(window * 2, TestContext.Current.CancellationToken);
        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        // Assert
        unload.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(215);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A report of anything else replaces our change at once: it is the printer's word.
    /// </summary>
    [Fact]
    public async Task AReportOfAnotherValueReplacesOurOwnHeaterChange()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink, responseTimeout: TimeSpan.FromSeconds(30));

        await ReportAsync(actor, sink, nozzle: 0f);
        await FinishAsync(actor, sent, sentFrames, new SetNozzleTemperature(215));

        // Act
        await ReportAsync(actor, sink, nozzle: 200f);
        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        // Assert
        unload.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(200);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A heater command the printer refuses, or fails part-way, changes nothing we know: only
    /// <c>FINISHED</c> says its lines took.
    /// </summary>
    [Theory]
    [InlineData(PrinterEventType.Rejected)]
    [InlineData(PrinterEventType.Failed)]
    public async Task ARefusedHeaterCommandLeavesTheKnownTargetAlone(PrinterEventType answer)
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink, responseTimeout: TimeSpan.FromSeconds(30));

        await ReportAsync(actor, sink, nozzle: 230f);

        Task<CommandSendResult> cool = actor.SendCommandAsync(new SetNozzleTemperature(0), CancellationToken.None);
        await WaitUntilAsync(() => sent.Count == 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), answer), CancellationToken.None);
        await Eventually(cool);

        // Act
        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        // Assert
        unload.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(230);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Inside the window, a report of the value from before our change is a stale snapshot, not an
    /// answer: a cooldown stands for an unload that starts before the printer's next report.
    /// </summary>
    /// <remarks>
    /// PrusaLink takes its own target from the MK3's two-second report and, every five minutes and on a
    /// renewed connection, sends its whole snapshot regardless of change (<c>resend_latest_telemetry</c>,
    /// telemetry_passer.py:412-417) - so one sent between our <c>M104</c> and the next report still says
    /// 215. Taken as the answer, the unload would put the nozzle back to 215.
    /// </remarks>
    [Fact]
    public async Task AStaleReportOfTheValueBeforeOurChangeInsideTheWindowLeavesOurChange()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink, responseTimeout: TimeSpan.FromSeconds(30));

        await ReportAsync(actor, sink, nozzle: 215f);
        await FinishAsync(actor, sent, sentFrames, new SetNozzleTemperature(0));

        // Act
        await ReportAsync(actor, sink, nozzle: 215f);
        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        // Assert
        unload.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(0, "the cooldown, not the snapshot from before it");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// After the window, a report of the value from before our change is the printer's word again.
    /// </summary>
    [Fact]
    public async Task AReportOfTheValueBeforeOurChangeAfterTheWindowStands()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        TimeSpan window = TimeSpan.FromMilliseconds(300);
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink,
                                                responseTimeout: TimeSpan.FromSeconds(30), heaterWindow: window);

        await ReportAsync(actor, sink, nozzle: 215f);
        await FinishAsync(actor, sent, sentFrames, new SetNozzleTemperature(0));

        // Act
        await Task.Delay(window * 2, TestContext.Current.CancellationToken);
        await ReportAsync(actor, sink, nozzle: 215f);
        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        // Assert
        unload.Should().BeOfType<UnloadFilamentAt>().Which.NozzleAfterwards.Should().Be(215);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>Posts a report of the nozzle's target and waits for the actor to have taken it.</summary>
    private static async Task ReportAsync(PrinterConnectionActor actor, RecordingTelemetrySink sink, float nozzle)
    {
        int before = sink.TelemetryCalls.Count;

        await actor.PostAsync(TelemetryTargeting(nozzle, bed: 0f), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == before + 1);
    }

    /// <summary>
    /// Sets the nozzle to 215 on a printer that last reported 0, unloads after <paramref name="wait"/>
    /// with no report between, and returns the unload as it went out.
    /// </summary>
    private static async Task<ISendableCommand> UnloadAfterOurHeaterChangeAsync(TimeSpan window, TimeSpan wait)
    {
        List<byte[]> sentFrames = [];
        List<ISendableCommand> sent = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(RecordingConnection(sentFrames, sent), sink,
                                                responseTimeout: TimeSpan.FromSeconds(30), heaterWindow: window);

        await ReportAsync(actor, sink, nozzle: 0f);
        await FinishAsync(actor, sent, sentFrames, new SetNozzleTemperature(215));
        await Task.Delay(wait, TestContext.Current.CancellationToken);

        ISendableCommand unload = await SendAndForgetAsync(actor, sent, sentFrames);

        actor.Complete();
        await Eventually(actor.Completion);

        return unload;
    }

    /// <summary>Sends <paramref name="command"/> and has the printer finish it.</summary>
    private static async Task FinishAsync(PrinterConnectionActor actor, List<ISendableCommand> sent, List<byte[]> sentFrames, ISendableCommand command)
    {
        int before = sent.Count;
        Task<CommandSendResult> sending = actor.SendCommandAsync(command, CancellationToken.None);

        await WaitUntilAsync(() => sent.Count == before + 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[^1])), CancellationToken.None);
        await Eventually(sending);
    }

    /// <summary>Sends an unload, answers it, and returns the command as it went out.</summary>
    private static async Task<ISendableCommand> SendAndForgetAsync(PrinterConnectionActor actor, List<ISendableCommand> sent, List<byte[]> sentFrames)
    {
        int before = sent.Count;
        Task<CommandSendResult> unload = actor.SendCommandAsync(new UnloadFilamentAt(215), CancellationToken.None);

        await WaitUntilAsync(() => sent.Count == before + 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[^1]), PrinterEventType.Rejected), CancellationToken.None);
        await Eventually(unload);

        return sent[^1];
    }

    private static InboundTelemetryMessage TelemetryTargeting(float? nozzle, float? bed)
    {
        return new(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "IDLE", TargetNozzleTemperature = nozzle, TargetBedTemperature = bed });
    }

    /// <summary>
    /// As <see cref="OpenConnection(List{byte[]})"/>, also keeping each command it was handed, and
    /// framing as the Python SDK's connection does - the one dialect an SDK unload may be sent to.
    /// </summary>
    private static IPrinterConnection RecordingConnection(List<byte[]> sentFrames, List<ISendableCommand> sent)
    {
        IPrinterConnection connection = OpenConnection();

        // The frame first: the tests wait on the command and then read the frame.
        OnSend(connection, call =>
        {
            sentFrames.Add(CommandWireEncoder.Encode((uint)call[0]!, (ISendableCommand)call[1]!, PrinterDialect.ConnectSdk));
            sent.Add((ISendableCommand)call[1]!);
        });

        return connection;
    }

    /// <summary>
    /// A reset does not preempt a command the printer has not yet accepted: that one has its own
    /// clock, and nothing yet says the printer is running it.
    /// </summary>
    [Fact]
    public async Task AResetWaitsBehindACommandNotYetAccepted()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), responseTimeout: TimeSpan.FromSeconds(30));

        Task<CommandSendResult> first = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        CommandSendResult reset = await Eventually(actor.SendCommandAsync(new ResetPrinter(), CancellationToken.None));

        // Assert
        reset.Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight);
        sentFrames.Should().ContainSingle();

        actor.Complete();
        (await Eventually(first)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task TelemetryIsForwardedToTheSink()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink, printerId: 7);
        DateTimeOffset receivedAt = DateTimeOffset.UtcNow;

        // Act
        await actor.PostAsync(new InboundTelemetryMessage(receivedAt, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Assert
        sink.TelemetryCalls[0].printerId.Should().Be(7);
        sink.TelemetryCalls[0].receivedAt.Should().Be(receivedAt);
        sink.TelemetryCalls[0].telemetry.Status.Should().Be(PrinterStatus.Printing);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The Python SDK's telemetry while it downloads, with the largest id it draws - <c>transfer_id</c>
    /// is <c>randint(0, 2**32 - 1)</c> (download.py:81-83) at the root of every telemetry message
    /// (__init__.py:344-349). Read as a signed int it was refused, and on the HTTP transport a refused
    /// message is a 400 the SDK drops, so the printer went unheard for as long as it downloaded.
    /// </summary>
    [Fact]
    public async Task TelemetryWithAnSdkTransferIdAboveIntMaxValueReachesTheSink()
    {
        // Arrange
        using JsonDocument document = JsonDocument.Parse(
            """{"transfer_id":4294967295,"transfer_progress":12.5,"transfer_transferred":4096,"time_transferring":3,"state":"IDLE"}""");
        MessageDispatcher dispatcher = new(NullLogger<MessageDispatcher>.Instance,
                                           new UnknownFieldTracker(NullLogger<UnknownFieldTracker>.Instance),
                                           TimeProvider.System, PrinterTrafficLogTests.Off,
                                           new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance));
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink, printerId: 7);

        // Act
        ConnectionMessage? message = dispatcher.Classify(printerId: 7, document.RootElement);
        await actor.PostAsync(message!, CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Assert
        message.Should().BeOfType<InboundTelemetryMessage>();
        sink.TelemetryCalls[0].telemetry.Status.Should().Be(PrinterStatus.Idle);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    [Fact]
    public async Task TransferRequestIsAcceptedAndProducesNoSinkCalls()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink);

        // Act
        // Nothing to persist for this shape - the transfer feature isn't built. Posting telemetry
        // afterwards and waiting for it proves the transfer message was processed (FIFO), not
        // merely ignored in the mailbox.
        await actor.PostAsync(new InboundTransferRequestMessage(DateTimeOffset.UtcNow, new InlineRequestDTO()),
                              CancellationToken.None);
        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Assert
        sink.EventCalls.Should().BeEmpty();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command whose caller has given up is not sent, and does not occupy the in-flight slot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Posting to the mailbox and awaiting the reply are two separate steps, so cancelling only ends
    /// the wait - <c>WaitAsync</c> produces a derived task and leaves both the underlying completion
    /// and the queued message untouched. Without the caller's token travelling with the message, the
    /// loop would pick it up afterwards and put it on the wire: an aborted request could still stop a
    /// running print, and would then hold the one in-flight slot, so the operator's next click came
    /// back AlreadyInFlight because of a command they cancelled.
    /// </para>
    /// <para>
    /// The old PrinterCommandTransport had no such gap - it sent inline, on the caller's stack, with
    /// the caller's token. The actor's separation of posting from executing is what opens it.
    /// </para>
    /// <para>
    /// Nothing here depends on timing. The loop is held inside the sink, so the command provably sits
    /// in the mailbox; <c>SendCommandAsync</c> runs synchronously until its first real suspension and
    /// a channel write with free capacity is not one, so the message is queued by the time it hands
    /// back a task; and a later message observed through the sink proves, by FIFO, that the command
    /// was processed before the assertion runs.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ACancelledCallersCommandIsNeitherSentNorLeftInFlight()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.IsHeld);

        using CancellationTokenSource cts = new();

        Task<CommandSendResult> abandoned = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);

        // Act - the caller gives up while its command is still queued behind the held message.
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Eventually(abandoned));

        sink.Release();

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "IDLE" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCount == 2);

        // Assert
        sentFrames.Should().BeEmpty("a command whose caller has gone must not still reach the printer");

        // And the slot is free: the next command goes out rather than coming back AlreadyInFlight.
        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);

        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.Completed,
                                                     "the abandoned command must not have taken the one in-flight slot with it");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command still queued when teardown begins is refused, not sent.
    /// </summary>
    /// <remarks>
    /// The drain processes whatever the mailbox still holds, and a queued command would otherwise
    /// pass every check and go out on the wire - on the clean-shutdown path the socket is still open
    /// when this runs, so <c>IsOpen</c> does not catch it. It would then become the pending command
    /// and be failed as ConnectionLost by the loop's finally: the operator told nobody knows whether a
    /// command ran, when it need never have been sent.
    /// </remarks>
    [Fact]
    public async Task ACommandStillQueuedWhenTeardownBeginsIsNotSent()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.IsHeld);

        // Queued behind the held message, exactly as a click landing during shutdown would be.
        Task<CommandSendResult> queued = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Act
        actor.Complete();
        sink.Release();

        // Assert
        (await Eventually(queued)).Outcome.Should().Be(CommandSendOutcome.NotConnected);

        await Eventually(actor.Completion);

        sentFrames.Should().BeEmpty("a connection being torn down must not still carry the command to the printer");
    }

    /// <summary>
    /// An ack already in the mailbox answers its command, even if the loop reaches it late.
    /// </summary>
    /// <remarks>
    /// The deadline governs waiting, not processing. Checking it before draining meant a reply that
    /// arrived comfortably inside the timeout could still be reported TimedOut because the loop was
    /// busy - and the ack would then be persisted as an ordinary unmatched event, so the record
    /// would disagree with what the caller was told.
    /// </remarks>
    [Fact]
    public async Task AnAckAlreadyInTheMailboxBeatsTheDeadline()
    {
        // Arrange - the write is held until the message that parks the loop and the answer behind it are
        // both in the mailbox, so the deadline cannot pass before the loop is parked.
        List<byte[]> sentFrames = [];
        using GatedTelemetrySink sink = new();
        TaskCompletionSource<CommandHandover> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PrinterConnectionActor actor = NewActor(HeldConnection(sentFrames, write.Task), sink, responseTimeout: TimeSpan.FromMilliseconds(200));

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Park the loop, then let the printer's answer arrive behind the held message.
        await HoldAtNextAsync(actor);
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        write.SetResult(CommandHandover.Written);
        await WaitUntilAsync(() => sink.IsHeld);

        // Act - the deadline passes while the ack sits in the mailbox, unread.
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        sink.Release();

        // Assert
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed,
                                                     "the reply arrived within the timeout; only the loop was late to it");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A write that never completes gives up on the <i>connection</i>, not just the command: the
    /// caller is told the outcome is unknown, and the actor stops accepting work so the read loop
    /// unwinds into teardown.
    /// </summary>
    /// <remarks>
    /// The one stall nothing else bounds. The response timeout cannot cover it - that clock starts
    /// only once the write returns - and the read loop is by then parked in <c>PostAsync</c> against
    /// a full mailbox, so it never notices the peer either. Without this the request, socket and
    /// actor leak permanently and silently, while the printer's own 60s socket timeout lets it
    /// reconnect and look healthy.
    /// </remarks>
    [Fact]
    public async Task AWriteThatNeverCompletesAbandonsTheConnection()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(WedgedConnection(), sendTimeout: TimeSpan.FromMilliseconds(150));

        // Act - wrapped in Eventually, not awaited bare: if the send deadline ever stops firing this
        // call never returns at all, and a hanging test is worse than a failing one.
        Func<Task> send = () => Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));

        // Assert - told, and told honestly. Not PrinterNotConnectedException, which would claim the
        // command never left; not CommandResponseTimedOutException, which would claim it arrived and went
        // unanswered. Neither is known here.
        await send.Should().ThrowAsync<CommandSendTimedOutException>();

        // And the actor gave up on the connection, not merely on the command. That is the load-
        // bearing half: completing the mailbox is what ends the read loop, which reaches the
        // teardown that disposes the socket - the only thing that can end the abandoned write.
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A wire state outside the known vocabulary costs one message, never the connection. The
    /// deliberate throw moved here with the edge mapping (<c>ParseWireState</c>'s loud rejection),
    /// and it is the loop's throttled catch-all
    /// that absorbs it - a burst logs one aggregated Error, and the messages behind the bad ones
    /// still flow. <c>"UNKNOWN"</c> is the probe because it is both the attacker shape and a real
    /// possibility: firmware's <c>to_str</c> default arm can genuinely emit it.
    /// </summary>
    [Fact]
    public async Task AnUnmappedWireStateCostsOneMessageNotTheConnection()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink, logger: logger);

        // Act - five unmappable messages, then a good one behind them: once it reaches the sink,
        // mailbox FIFO guarantees all five were consumed (and logged or throttled) before we count.
        for (int i = 0; i < 5; i++)
        {
            await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "UNKNOWN" }),
                                  CancellationToken.None);
        }

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        actor.Complete();
        await Eventually(actor.Completion);

        // Assert - only the good message was persisted, and the burst produced one Error, not five.
        sink.TelemetryCalls.Should().ContainSingle()
            .Which.telemetry.Status.Should().Be(PrinterStatus.Printing);
        logger.Collector.GetSnapshot().Count(record => record.Level == LogLevel.Error)
              .Should().Be(1, "five unmappable messages inside one throttle window must produce one Error, not five");
    }

    /// <summary>
    /// A stream of messages whose handling throws logs one throttled Error, not one per message.
    /// The catch-all guards the unforeseen - no known message type throws today - but if a crafted
    /// message ever finds a throwing path, an attacker could otherwise drive an Error-with-stack at
    /// wire rate (the blast test's 1.0 GB log, in Error form).
    /// </summary>
    [Fact]
    public async Task ABurstOfPoisonMessagesLogsOneThrottledError()
    {
        // Arrange - a sink that rejects everything stands in for whatever unforeseen throw the
        // catch-all exists to survive.
        ITelemetrySink sink = Substitute.For<ITelemetrySink>();
        sink.WhenForAnyArgs(s => s.Enqueue(default, default, (TelemetryUpdate)null!))
            .Do(_ => throw new InvalidOperationException("poison"));

        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink, logger: logger);

        // Act
        for (int i = 0; i < 5; i++)
        {
            await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                                  CancellationToken.None);
        }

        actor.Complete();
        await Eventually(actor.Completion);

        // Assert - the loop survived all five (Completion ran to the drain, not to a fault), and
        // exactly one Error was written for the burst.
        logger.Collector.GetSnapshot().Count(record => record.Level == LogLevel.Error)
              .Should().Be(1, "five poison messages inside one throttle window must produce one Error, not five");
    }

    /// <summary>
    /// A command a connection parks - the HTTP transport - has no response deadline until the printer
    /// collects it. The clock starts at hand-over, on the loop, not at the send.
    /// </summary>
    /// <remarks>
    /// The deadline here is 50 ms and the command sits parked for 200 ms; were the clock started at
    /// the send, it would have timed out four times over before the collect. The failure this pins is
    /// the one a slow poller would have suffered: a healthy printer on a 4 s poll reported as
    /// unresponsive by a timeout that began before it had seen anything. That the collect starts a full
    /// clock, not one part spent while parked, is
    /// <see cref="AParkedCommandTimesOutOnceCollectedAndNotAnswered"/>.
    /// </remarks>
    [Fact]
    public async Task AParkedCommandsResponseClockStartsWhenItIsCollectedNotWhenItIsSent()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(connection, sink, responseTimeout: TimeSpan.FromMilliseconds(50));

        // Act
        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Parked, uncollected, for far longer than the deadline.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        send.IsCompleted.Should().BeFalse("nothing has been delivered, so nothing can be late");

        // The printer polls, and answers what it was given.
        PendingCommand collected = await CollectAndAnswerAsync(actor, sink);

        collected.Command.Should().BeOfType<PrusaConnect.Commands.PausePrint>();

        // Assert
        CommandSendResult result = await Eventually(send);
        result.Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The clock really does start at the collect: a printer that collects and then goes quiet is
    /// timed out from that moment, not left waiting for the reaper.
    /// </summary>
    [Fact]
    public async Task AParkedCommandTimesOutOnceCollectedAndNotAnswered()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        TimeSpan responseTimeout = TimeSpan.FromMilliseconds(200);
        PrinterConnectionActor actor = NewActor(connection, responseTimeout: responseTimeout);

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Parked for longer than the timeout, so a clock running since the send would already be out.
        await Task.Delay(responseTimeout * 1.5, TestContext.Current.CancellationToken);

        // Act
        long collectedAt = Stopwatch.GetTimestamp();
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);
        (await Eventually(take.Task)).Should().NotBeNull();

        // Assert
        CommandSendResult result = await Eventually(send);
        TimeSpan waited = Stopwatch.GetElapsedTime(collectedAt);
        result.Outcome.Should().Be(CommandSendOutcome.ResponseTimedOut);

        // Half, not all of it: a timer may fire a little early. A stall only makes this longer.
        waited.Should().BeGreaterThan(responseTimeout / 2, "the clock starts when the printer collects the command");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A parked command the printer never collects is withdrawn once the collect timeout passes, and
    /// its caller told it never left - not left waiting for as long as the printer keeps posting.
    /// </summary>
    /// <remarks>
    /// The session stays alive on any authenticated POST, and <c>/p/events</c> is one that never
    /// collects, so nothing outside the actor ends this wait. Withdrawn rather than merely answered:
    /// a later poll must not hand over a command whose caller has already been told it failed, and
    /// the in-flight slot must be free for the next one.
    /// </remarks>
    [Fact]
    public async Task AParkedCommandNobodyCollectsIsWithdrawnAsNotConnected()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        PrinterConnectionActor actor = NewActor(connection, collectTimeout: TimeSpan.FromMilliseconds(50));

        // Act
        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Assert
        CommandSendResult result = await Eventually(send);
        result.Outcome.Should().Be(CommandSendOutcome.NotConnected, "nothing reached the printer, so nothing happened");

        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);
        (await Eventually(take.Task)).Should().BeNull("a withdrawn command must not be handed over to a late poll");

        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        (await Eventually(next)).Outcome.Should().NotBe(CommandSendOutcome.AlreadyInFlight, "the withdrawn command no longer holds the slot");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// After a withdrawal, a printer that has not polled since is refused at once rather than handed
    /// another command to sit on for the whole collect timeout.
    /// </summary>
    /// <remarks>
    /// The collect poll is posted straight after the send, so it is processed before any deadline
    /// could matter: a command parked by the send would be handed over here, and nothing is.
    /// </remarks>
    [Fact]
    public async Task AfterAWithdrawalASendIsRefusedUntilThePrinterNextPolls()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        PrinterConnectionActor actor = NewActor(connection, collectTimeout: TimeSpan.FromSeconds(1));

        CommandSendResult withdrawn = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));
        withdrawn.Outcome.Should().Be(CommandSendOutcome.NotConnected);

        // Act
        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);

        // Assert
        (await Eventually(take.Task)).Should().BeNull("a printer that left the last command uncollected is not given another");
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.NotConnected);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The refusal lasts only until the printer polls: a collect, even of nothing, shows it is
    /// collecting again, and the next command is parked and delivered as usual.
    /// </summary>
    [Fact]
    public async Task APollAfterAWithdrawalLetsTheNextCommandThrough()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        PrinterConnectionActor actor = NewActor(connection, collectTimeout: TimeSpan.FromSeconds(1));

        CommandSendResult withdrawn = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));
        withdrawn.Outcome.Should().Be(CommandSendOutcome.NotConnected);

        TaskCompletionSource<PendingCommand?> emptyPoll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(emptyPoll), CancellationToken.None);
        (await Eventually(emptyPoll.Task)).Should().BeNull();

        // Act
        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        PendingCommand collected = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;

        await actor.PostAsync(EventAnswering(collected.CommandId), CancellationToken.None);

        // Assert
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// An event naming a command still parked is not its answer: the printer has not been given it.
    /// The command keeps the slot, the next poll delivers it, and the printer's own answer settles it.
    /// </summary>
    /// <remarks>
    /// The id is the one a printer that collected the first command can work out. Taken as the
    /// answer, the send would be settled with the command still parked, and the next send would find
    /// the connection's slot full and throw.
    /// </remarks>
    [Fact]
    public async Task AnEventNamingAParkedCommandIsNotItsAnswer()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> first = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        PendingCommand delivered = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;
        await actor.PostAsync(EventAnswering(delivered.CommandId), CancellationToken.None);
        (await Eventually(first)).Outcome.Should().Be(CommandSendOutcome.Completed);

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);

        // Act
        await actor.PostAsync(EventAnswering(unchecked(delivered.CommandId + 1)), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 2);

        // Assert
        send.IsCompleted.Should().BeFalse("the printer has not been given the command it named");

        (await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None)))
            .Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight, "the parked command still holds the slot");

        PendingCommand collected = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;
        collected.CommandId.Should().Be(unchecked(delivered.CommandId + 1));
        collected.Command.Should().BeOfType<PrusaConnect.Commands.ResumePrint>();

        await actor.PostAsync(EventAnswering(collected.CommandId), CancellationToken.None);
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Nor is an event that arrives after a poll has taken the command but before its delivery: until
    /// the loop agrees the response will carry it, the printer does not have it.
    /// </summary>
    [Fact]
    public async Task AnEventBetweenAPollsTakeAndItsDeliveryIsNotAnAnswer()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        PendingCommand taken = await TakeAsync(actor);

        // Act
        await actor.PostAsync(EventAnswering(taken.CommandId), CancellationToken.None);
        await WaitUntilAsync(() => sink.EventCalls.Count == 1);

        // Assert
        send.IsCompleted.Should().BeFalse("the poll has not yet been agreed to carry the command");

        (await DeliverAsync(actor, taken)).Should().BeTrue();
        await actor.PostAsync(EventAnswering(taken.CommandId), CancellationToken.None);
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A poll with nothing parked gets nothing, and touches nothing - so an unrelated in-flight
    /// command's clock is not restarted by a printer that merely asked.
    /// </summary>
    [Fact]
    public async Task CollectingWhenNothingIsParkedAnswersNull()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        PrinterConnectionActor actor = NewActor(connection);

        // Act
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);

        // Assert
        (await Eventually(take.Task)).Should().BeNull();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A poll that ends after the loop handed it a command, but before its response was written,
    /// gives the command back: the next poll collects it, and its answer reaches the caller.
    /// </summary>
    /// <remarks>
    /// The response timeout is 300 ms and the test waits 600 ms between the two polls, so the return
    /// has to stop the response clock as well as refill the slot. Left running, the clock would report
    /// <c>ResponseTimedOut</c> for a command the printer never received.
    /// </remarks>
    [Fact]
    public async Task ACommandTakenByAnAbortedPollIsCollectedByTheNextOne()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System),
                                                sink,
                                                responseTimeout: TimeSpan.FromMilliseconds(300));

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Act
        await AbortAPollAfterItsTakeAsync(actor, sink, TimeSpan.Zero);

        await Task.Delay(600, TestContext.Current.CancellationToken);
        send.IsCompleted.Should().BeFalse("the command was given back undelivered, so no response clock is running");

        PendingCommand collected = await CollectAndAnswerAsync(actor, sink);
        collected.Command.Should().BeOfType<PrusaConnect.Commands.PausePrint>();

        // Assert
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command given back keeps the collect deadline it was parked with, rather than starting a
    /// new one, so a printer whose polls keep failing cannot hold the in-flight slot indefinitely.
    /// </summary>
    /// <remarks>
    /// The loop is held for 1.2 s against a 1 s collect timeout, so the deadline has passed by the
    /// time the command is given back. Kept, it is withdrawn at once. A fresh deadline would hold it
    /// another full second, past the 500 ms this allows.
    /// </remarks>
    [Fact]
    public async Task ACommandGivenBackKeepsItsOriginalCollectDeadline()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System),
                                                sink,
                                                collectTimeout: TimeSpan.FromSeconds(1));

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        // Act
        await AbortAPollAfterItsTakeAsync(actor, sink, TimeSpan.FromMilliseconds(1200));

        // Assert
        CommandSendResult result = await send.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        result.Outcome.Should().Be(CommandSendOutcome.NotConnected, "it never reached the printer");

        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))
            .Should().BeNull("a withdrawn command must not be handed to a later poll");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command given back after its response timeout has already reported it is not parked again,
    /// even once the next command is in flight: its caller has its answer, and the printer must not be
    /// handed something nobody is waiting for.
    /// </summary>
    /// <remarks>
    /// The stale return arrives when a poll has taken the next command and not yet delivered it, which is
    /// the one state in which only the command id tells the two apart.
    /// </remarks>
    [Fact]
    public async Task AReturnAfterTheResponseTimeoutParksNothing()
    {
        // Arrange
        HttpPrinterConnection connection = new(TimeProvider.System);
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(connection, sink, responseTimeout: TimeSpan.FromMilliseconds(50));

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);

        PendingCommand stale = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.ResponseTimedOut);

        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);

        // The loop is held either side of the take, so everything up to the answer is in the mailbox before it
        // next looks at the response clock the take starts.
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<PendingCommand?> laterTake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await HoldAtNextAsync(actor);
        await WaitUntilAsync(() => sink.IsHeld);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);
        await HoldAtNextAsync(actor);
        sink.Step();
        PendingCommand taken = (await Eventually(take.Task))!;

        // Act - ahead of the delivery: a delivered command is never parked again, whatever the return names.
        await actor.PostAsync(new ReturnCollectedCommandMessage(stale), CancellationToken.None);

        await actor.PostAsync(new CommandDeliveredMessage(taken, delivery), CancellationToken.None);
        await actor.PostAsync(new TakePendingCommandMessage(laterTake), CancellationToken.None);
        await actor.PostAsync(EventAnswering(taken.CommandId), CancellationToken.None);
        sink.Release();

        // Assert
        (await Eventually(delivery.Task)).Should().BeTrue("the poll carries the next command");
        (await Eventually(laterTake.Task)).Should().BeNull("the stale command's caller has its answer, and the next one is already delivered");

        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.Completed);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Only a parked command can be given back. A command written to a socket has reached the
    /// printer, so a return naming it is ignored rather than writing it a second time.
    /// </summary>
    [Fact]
    public async Task AReturnNamingAWrittenCommandIsIgnored()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames));

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        uint commandId = CommandIdOf(sentFrames[0]);

        // Act
        await actor.PostAsync(new ReturnCollectedCommandMessage(new PendingCommand(commandId, new PrusaConnect.Commands.PausePrint())),
                              CancellationToken.None);
        await actor.PostAsync(EventAnswering(commandId), CancellationToken.None);

        // Assert
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.Completed);
        sentFrames.Should().HaveCount(1, "a command the printer already has is never written again");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command the printer cannot answer, parked for a poll, holds the in-flight slot until a poll
    /// delivers it, and only then is reported <see cref="CommandSendOutcome.Dispatched"/>.
    /// </summary>
    /// <remarks>
    /// Reported at the park, it left the slot empty while the command still sat in the connection, and
    /// the next send, finding the slot free, reached a connection already holding one and threw.
    /// </remarks>
    [Fact]
    public async Task AParkedCommandThatExpectsNoReplyHoldsTheSlotUntilAPollDeliversIt()
    {
        // Arrange
        ITelemetrySink sink = Substitute.For<ITelemetrySink>();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> reset = await SendAndParkAsync(actor, sink, new ResetPrinter(), CancellationToken.None);
        reset.IsCompleted.Should().BeFalse("the printer does not have it yet");

        // Act
        CommandSendResult refused = await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None));
        PendingCommand collected = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;

        // Assert
        refused.Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight, "one command is in flight until the printer has it");
        collected.Command.Should().BeOfType<ResetPrinter>();

        CommandSendResult result = await Eventually(reset);
        result.Outcome.Should().Be(CommandSendOutcome.Dispatched);
        result.CommandId.Should().Be(collected.CommandId);

        // Delivered, it gives up the slot: the next command parks for the next poll.
        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!
            .Command.Should().BeOfType<PrusaConnect.Commands.ResumePrint>();

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command the printer cannot answer is withdrawn like any other parked command when nobody
    /// collects it, and its caller told it never left.
    /// </summary>
    [Fact]
    public async Task AParkedCommandThatExpectsNoReplyNobodyCollectsIsWithdrawnAsNotConnected()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System),
                                                collectTimeout: TimeSpan.FromMilliseconds(50));

        // Act
        CommandSendResult result = await Eventually(actor.SendCommandAsync(new ResetPrinter(), CancellationToken.None));

        // Assert
        result.Outcome.Should().Be(CommandSendOutcome.NotConnected);
        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))
            .Should().BeNull("a withdrawn command must not be handed to a later poll");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command the printer cannot answer, taken by a poll that ended before its response, is given
    /// back and delivered by the next poll - not reported sent by the one that dropped it.
    /// </summary>
    [Fact]
    public async Task ACommandThatExpectsNoReplyTakenByAnAbortedPollIsDeliveredByTheNextOne()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> reset = actor.SendCommandAsync(new ResetPrinter(), CancellationToken.None);

        // Act
        await AbortAPollAfterItsTakeAsync(actor, sink, TimeSpan.Zero);
        reset.IsCompleted.Should().BeFalse("the poll that took it never sent it");

        PendingCommand collected = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;

        // Assert
        collected.Command.Should().BeOfType<ResetPrinter>();
        (await Eventually(reset)).Outcome.Should().Be(CommandSendOutcome.Dispatched);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A caller that stops waiting while its command is parked takes the command back with it: the next
    /// poll finds nothing, and the caller's cancellation says the printer never had it.
    /// </summary>
    /// <remarks>
    /// The case behind a download's 404: told it was cancelled, the sender revokes the offer, so a
    /// printer that still collected the command would fetch bytes that are no longer there. The next
    /// send then parks as usual - a caller leaving says nothing about the printer, unlike a command
    /// left uncollected.
    /// </remarks>
    [Fact]
    public async Task CancellingAParkedCommandWithdrawsIt()
    {
        // Arrange
        ITelemetrySink sink = Substitute.For<ITelemetrySink>();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> send = await SendAndParkAsync(actor, sink, new PrusaConnect.Commands.PausePrint(), cts.Token);

        // Act
        await cts.CancelAsync();

        // Assert
        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Eventually(send));
        thrown.Should().NotBeOfType<CommandCancelledAfterDeliveryException>("the printer never had it");

        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!
            .Command.Should().BeOfType<PrusaConnect.Commands.ResumePrint>("the cancelled command is gone, and the slot with it");

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A poll already queued when the caller stops waiting does not get the command: the loop reads
    /// the caller's token at the take, not only when the caller's request to settle arrives behind it.
    /// </summary>
    [Fact]
    public async Task APollQueuedAheadOfACancelDoesNotGetTheCommand()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);

        // Parked, then the loop held, so the poll's take queues behind the hold and the caller's
        // request to settle behind the take.
        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.IsHeld);

        Task<PendingCommand?> poll = HttpCommandCollection.CollectAsync(actor, CancellationToken.None);

        // Act
        await cts.CancelAsync();
        sink.Release();

        // Assert
        (await Eventually(poll)).Should().BeNull("its caller had gone before the poll was answered");

        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Eventually(send));
        thrown.Should().NotBeOfType<CommandCancelledAfterDeliveryException>("the printer never had it");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A caller that stops waiting while a poll holds its command is answered by what the poll does
    /// next: given back, the command never reached the printer and is withdrawn, not parked again.
    /// </summary>
    [Fact]
    public async Task CancellingWhileAPollHoldsTheCommandThenAGiveBackWithdrawsIt()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System));
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);
        PendingCommand taken = await TakeAsync(actor);

        // Act
        await cts.CancelAsync();
        await actor.PostAsync(new ReturnCollectedCommandMessage(taken), CancellationToken.None);

        // Assert
        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Eventually(send));
        thrown.Should().NotBeOfType<CommandCancelledAfterDeliveryException>("the poll gave it back unsent");

        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))
            .Should().BeNull("a command whose caller has gone is not parked again");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The other half: a poll that goes on to send the command answers a caller who stopped waiting
    /// meanwhile with the printer having it, and the command keeps its slot until answered.
    /// </summary>
    [Fact]
    public async Task CancellingWhileAPollHoldsTheCommandThenItsDeliverySaysThePrinterHasIt()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System));
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);
        PendingCommand taken = await TakeAsync(actor);

        // Act
        await cts.CancelAsync();
        bool released = await DeliverAsync(actor, taken);

        // Assert
        released.Should().BeTrue("the connection is not being torn down, so the poll may carry it");

        CommandCancelledAfterDeliveryException thrown =
            await Assert.ThrowsAsync<CommandCancelledAfterDeliveryException>(() => Eventually(send));
        thrown.CommandId.Should().Be(taken.CommandId);

        await AssertTheSlotIsHeldUntilAnsweredAsync(actor, taken.CommandId);
    }

    /// <summary>
    /// A command the printer cannot answer, delivered after its caller stopped waiting, is reported as
    /// having reached the printer rather than as sent to a caller who is no longer there.
    /// </summary>
    [Fact]
    public async Task ACommandThatExpectsNoReplyDeliveredAfterItsCallerLeftSaysThePrinterHasIt()
    {
        // Arrange
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System));
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> reset = actor.SendCommandAsync(new ResetPrinter(), cts.Token);
        PendingCommand taken = await TakeAsync(actor);

        // Act
        await cts.CancelAsync();
        await DeliverAsync(actor, taken);

        // Assert
        (await Assert.ThrowsAsync<CommandCancelledAfterDeliveryException>(() => Eventually(reset)))
            .CommandId.Should().Be(taken.CommandId);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A caller that stops waiting after a poll delivered its command is told the printer has it, at
    /// once rather than at the response timeout, and the command keeps its slot until answered.
    /// </summary>
    [Fact]
    public async Task CancellingAfterAPollDeliveredTheCommandSaysThePrinterHasIt()
    {
        // Arrange
        ITelemetrySink sink = Substitute.For<ITelemetrySink>();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);
        using CancellationTokenSource cts = new();

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), cts.Token);
        PendingCommand collected = (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!;

        // The collect only queues its confirmation; this is the case where the loop has handled it
        // before the caller stops, so the caller's own request is what settles the send.
        await DrainAsync(actor, sink);

        // Act
        await cts.CancelAsync();

        // Assert
        (await Assert.ThrowsAsync<CommandCancelledAfterDeliveryException>(() => Eventually(send)))
            .CommandId.Should().Be(collected.CommandId);

        await AssertTheSlotIsHeldUntilAnsweredAsync(actor, collected.CommandId);
    }

    /// <summary>
    /// A take queued before a teardown began is answered with nothing: the teardown reports the
    /// command <see cref="CommandSendOutcome.NotConnected"/>, which is true only if no response carries it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The loop is held so the take queues behind the hold, then the actor is completed - the order a
    /// displacement or a printer's removal produces when it lands while a printer is polling.
    /// </para>
    /// <para>
    /// The take is posted bare rather than through <see cref="HttpCommandCollection"/>, whose delivery
    /// would meet the closed mailbox and keep the command back on its own. This is the loop's answer,
    /// which has to be right without that second step.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ATakeQueuedAheadOfATeardownIsAnsweredWithNothing()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.StartPrint { Path = "/usb/BENCHY.BGC" },
                                                              CancellationToken.None);

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "IDLE" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.IsHeld);

        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);

        // Act
        actor.Complete();
        sink.Release();

        // Assert
        (await Eventually(take.Task)).Should().BeNull("the connection was being torn down when the take reached the loop");
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.NotConnected);

        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command a poll took before a teardown began, and whose delivery the loop reaches only during
    /// it, is kept out of the response for the same reason.
    /// </summary>
    [Fact]
    public async Task ADeliveryReachedDuringATeardownKeepsTheCommandBack()
    {
        // Arrange
        using GatedTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(new HttpPrinterConnection(TimeProvider.System), sink);

        Task<CommandSendResult> send = actor.SendCommandAsync(new PrusaConnect.Commands.StartPrint { Path = "/usb/BENCHY.BGC" },
                                                              CancellationToken.None);
        PendingCommand taken = await TakeAsync(actor);

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "IDLE" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.IsHeld);

        TaskCompletionSource<bool> delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new CommandDeliveredMessage(taken, delivery), CancellationToken.None);

        // Act
        actor.Complete();
        sink.Release();

        // Assert
        (await Eventually(delivery.Task)).Should().BeFalse("the loop was draining when it reached the delivery");
        (await Eventually(send)).Outcome.Should().Be(CommandSendOutcome.NotConnected);

        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A poll whose take fails in the loop is answered with the failure rather than left waiting: it
    /// waits without a token of its own, so nothing else would end it.
    /// </summary>
    [Fact]
    public async Task APollWhoseTakeFaultsIsAnswered()
    {
        // Arrange
        IPrinterConnection connection = Substitute.For<IPrinterConnection>();
        connection.IsOpen.Returns(true);
        connection.TakeParkedCommand().Returns(_ => throw new InvalidOperationException("the slot could not be read"));

        PrinterConnectionActor actor = NewActor(connection);

        // Act
        Func<Task> poll = () => Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None));

        // Assert
        await poll.Should().ThrowAsync<InvalidOperationException>();

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns once the loop has handled the send.
    /// </summary>
    private static async Task<Task<CommandSendResult>> SendAndParkAsync(PrinterConnectionActor actor,
                                                                        ITelemetrySink sink,
                                                                        ISendableCommand command,
                                                                        CancellationToken cancellationToken)
    {
        Task<CommandSendResult> send = actor.SendCommandAsync(command, cancellationToken);

        await DrainAsync(actor, sink);

        return send;
    }

    /// <summary>
    /// Returns once the loop has handled everything posted before this call, which a telemetry
    /// message posted behind it proves by FIFO.
    /// </summary>
    private static async Task DrainAsync(PrinterConnectionActor actor, ITelemetrySink sink)
    {
        int before = sink.ReceivedCalls().Count();

        await actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "IDLE" }),
                              CancellationToken.None);
        await WaitUntilAsync(() => sink.ReceivedCalls().Count() > before);
    }

    /// <summary>
    /// A poll's take on its own, without the give-back or delivery <see cref="HttpCommandCollection"/>
    /// follows it with, so a test can act in between.
    /// </summary>
    private static async Task<PendingCommand> TakeAsync(PrinterConnectionActor actor)
    {
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);

        return (await Eventually(take.Task))!;
    }

    /// <summary>
    /// A poll's confirmation that its response will carry <paramref name="taken"/>, and the loop's
    /// answer to it.
    /// </summary>
    private static async Task<bool> DeliverAsync(PrinterConnectionActor actor, PendingCommand taken)
    {
        TaskCompletionSource<bool> delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await actor.PostAsync(new CommandDeliveredMessage(taken, delivery), CancellationToken.None);

        return await Eventually(delivery.Task);
    }

    /// <summary>
    /// A command whose caller has gone still holds the slot until the printer answers it, then frees
    /// it - and the actor is completed.
    /// </summary>
    private static async Task AssertTheSlotIsHeldUntilAnsweredAsync(PrinterConnectionActor actor, uint commandId)
    {
        (await Eventually(actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None)))
            .Outcome.Should().Be(CommandSendOutcome.AlreadyInFlight, "the printer has the first command and may still answer it");

        await actor.PostAsync(EventAnswering(commandId), CancellationToken.None);

        Task<CommandSendResult> next = actor.SendCommandAsync(new PrusaConnect.Commands.ResumePrint(), CancellationToken.None);
        (await Eventually(HttpCommandCollection.CollectAsync(actor, CancellationToken.None)))!
            .Command.Should().BeOfType<PrusaConnect.Commands.ResumePrint>("the answer freed the slot");

        actor.Complete();
        (await Eventually(next)).Outcome.Should().Be(CommandSendOutcome.ConnectionLost);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Firmware 8.0 reports material only in <c>INFO</c>, and does not send one on every connection,
    /// so typed telemetry on a connection that has heard none asks for one - once, however many
    /// messages arrive while the question is out.
    /// </summary>
    [Fact]
    public async Task TypedTelemetryOnAConnectionWithNoInfoAsksForOneOnce()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        // Act
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2 && sentFrames.Count == 1);
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 3);

        // Assert
        sentFrames.Should().ContainSingle();
        FrameText(sentFrames[0]).Should().Contain("SEND_INFO");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The answer to that question is an ordinary <c>INFO</c>, and the material it reports reaches the
    /// telemetry translated after it - where before it, the material was left unsaid rather than
    /// reported empty.
    /// </summary>
    [Fact]
    public async Task TheMaterialAnInfoReportsReachesTypedTelemetryAfterIt()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(InfoAnswering(CommandIdOf(sentFrames[0]), "PETG"), CancellationToken.None);
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2);

        // Assert
        sink.TelemetryCalls[0].telemetry.Material.IsPresent.Should().BeFalse("nothing had said what is loaded");
        sink.TelemetryCalls[0].telemetry.NozzleTemperature.Value.Should().Be(215.3f, "the rest of the message does not wait for it");

        sink.TelemetryCalls[1].telemetry.Material.Value.Should().Be("PETG");
        sentFrames.Should().ContainSingle("a connection that has heard an INFO does not ask");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The question takes the printer's one command slot, so it is not asked while another command
    /// holds it - and an <c>INFO</c> the printer sent unasked is as good as an answer.
    /// </summary>
    [Fact]
    public async Task TypedTelemetryDoesNotAskWhileACommandIsOutOrOnceAnInfoHasArrived()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> pause = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act - one message while the pause is out, one after an unsolicited INFO
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        await Eventually(pause);
        await actor.PostAsync(InfoAnswering(commandId: null, "PLA"), CancellationToken.None);
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2);

        // Assert
        sentFrames.Should().ContainSingle("only the pause went out");
        sink.TelemetryCalls[1].telemetry.Material.Value.Should().Be("PLA");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A question held back by a command is asked as soon as the slot is free, not an interval
    /// later: holding back is not asking.
    /// </summary>
    [Fact]
    public async Task AQuestionHeldBackByACommandIsAskedOnceTheSlotFrees()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), sink);

        Task<CommandSendResult> pause = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0])), CancellationToken.None);
        await Eventually(pause);

        // Act
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 2);

        // Assert
        sentFrames.Should().HaveCount(2);
        FrameText(sentFrames[1]).Should().Contain("SEND_INFO");

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A question nobody answered is asked again, but not before <see cref="PrinterConnectionActor.InfoAskInterval"/>
    /// has passed: the timeout frees the slot well before that.
    /// </summary>
    [Theory]
    [InlineData(0, 2)]
    [InlineData(30, 1)]
    public async Task AnUnansweredQuestionIsAskedAgainOnlyAfterTheInterval(int intervalSeconds, int expectedQuestions)
    {
        // Arrange
        List<byte[]> sentFrames = [];
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames),
                                                sink,
                                                responseTimeout: TimeSpan.FromMilliseconds(50),
                                                infoAskInterval: TimeSpan.FromSeconds(intervalSeconds));

        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act - past the response timeout, so the slot is free again
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 2);

        if (expectedQuestions > 1)
        {
            await WaitUntilAsync(() => sentFrames.Count == expectedQuestions);
        }

        // Assert
        sentFrames.Should().HaveCount(expectedQuestions);
        sentFrames.Should().AllSatisfy(frame => FrameText(frame).Should().Contain("SEND_INFO"));

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Typed telemetry's nozzle target reaches the heater bookkeeping - which reads the message before
    /// it is converted, so it has to be translated first.
    /// </summary>
    [Fact]
    public async Task TypedTelemetrysNozzleTargetIsTheTargetTheConnectionKnows()
    {
        // Arrange
        RecordingTelemetrySink sink = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(), sink);

        // Act
        await actor.PostAsync(TypedTelemetry(), CancellationToken.None);
        await WaitUntilAsync(() => sink.TelemetryCalls.Count == 1);

        // Assert
        sink.TelemetryCalls[0].telemetry.TargetNozzleTemperature.Value.Should().Be(215f);

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>One head at 215.3 C, heading for 215, as firmware 8.0 reports a single-tool printer.</summary>
    /// <remarks>Parsed afresh each time, because the actor writes the translated fields into it.</remarks>
    private static InboundTelemetryMessage TypedTelemetry()
    {
        return new(DateTimeOffset.UtcNow, JsonSerializer.Deserialize<TelemetryDTO>(
            """{"temp_bed":24.0,"target_bed":0,"tools":{"0":{"type":"FFF_PRINT_HEAD","active":true,"nozzle_temp":215.3,"nozzle_target_temp":215,"heatbreak_fan_rpm":5000,"print_fan_rpm":3000}},"state":"IDLE"}""")!);
    }

    /// <summary>
    /// An <c>INFO</c> reporting one tool with <paramref name="material"/> loaded - answering
    /// <paramref name="commandId"/>, or unasked when it is null.
    /// </summary>
    private static InboundEventMessage InfoAnswering(uint? commandId, string material)
    {
        return new(DateTimeOffset.UtcNow,
                   new EventDTO { Status = "IDLE", EventType = PrinterEventType.Info, CommandId = commandId },
                   new PrinterIdentityUpdate("8.0.3+1234", null, 0.4f, null, null,
                                             [new PrinterToolUpdate(1, 0.4f, Hardened: false, HighFlow: false, material)]));
    }

    /// <summary>The frame as text, which carries the command's wire name.</summary>
    private static string FrameText(byte[] frame)
    {
        return System.Text.Encoding.ASCII.GetString(frame);
    }

    /// <summary>
    /// Drives a poll whose request ends after the loop has handed it the parked command, the window an
    /// aborted poll leaves: the loop is held so the take is queued, the request's token cancelled,
    /// and only then is the loop let go to hand the command over.
    /// </summary>
    private static async Task AbortAPollAfterItsTakeAsync(PrinterConnectionActor actor, GatedTelemetrySink sink, TimeSpan heldFor)
    {
        sink.Hold();
        await HoldAtNextAsync(actor);
        await WaitUntilAsync(() => sink.IsHeld);

        using CancellationTokenSource requestAborted = new();

        Task<PendingCommand?> poll = HttpCommandCollection.CollectAsync(actor, requestAborted.Token);

        await requestAborted.CancelAsync();
        await Task.Delay(heldFor, TestContext.Current.CancellationToken);

        // Held again straight after the take, so the return is in the mailbox before the loop next looks at
        // the response clock the take started.
        await HoldAtNextAsync(actor);
        sink.Step();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Eventually(poll));

        // Released only once the loop has reached the second hold, or a later Hold could catch it there instead.
        await WaitUntilAsync(() => sink.IsHeld);
        sink.Release();
    }

    /// <summary>Queues the message a <see cref="GatedTelemetrySink"/> holds the loop on.</summary>
    private static ValueTask HoldAtNextAsync(PrinterConnectionActor actor)
    {
        return actor.PostAsync(new InboundTelemetryMessage(DateTimeOffset.UtcNow, new TelemetryDTO { Status = "PRINTING" }),
                               CancellationToken.None);
    }

    /// <summary>
    /// Has a poll take the parked command and the printer answer it, both before the loop next looks at the
    /// response clock the take starts, so no stall can put the answer past the timeout.
    /// </summary>
    private static async Task<PendingCommand> CollectAndAnswerAsync(PrinterConnectionActor actor, GatedTelemetrySink sink)
    {
        TaskCompletionSource<PendingCommand?> take = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);

        sink.Hold();
        await HoldAtNextAsync(actor);
        await WaitUntilAsync(() => sink.IsHeld);

        await actor.PostAsync(new TakePendingCommandMessage(take), CancellationToken.None);
        await HoldAtNextAsync(actor);
        sink.Step();

        PendingCommand taken = (await Eventually(take.Task))!;
        await actor.PostAsync(new CommandDeliveredMessage(taken, delivery), CancellationToken.None);
        await actor.PostAsync(EventAnswering(taken.CommandId), CancellationToken.None);
        sink.Release();

        (await Eventually(delivery.Task)).Should().BeTrue("the poll carries the command");

        return taken;
    }

    /// <summary>
    /// Blocks the actor's loop on demand. <see cref="ITelemetrySink.Enqueue(int,DateTimeOffset,TelemetryUpdate)"/> is synchronous and
    /// called from the loop, which makes it the one place a test can hold the loop still without
    /// guessing at timing.
    /// </summary>
    private sealed class GatedTelemetrySink : ITelemetrySink, IDisposable
    {
        private readonly SemaphoreSlim _gate = new(0);
        private readonly Lock _sync = new();
        private bool _open;
        private int _telemetryCount;

        /// <summary>True while the loop is parked inside this sink.</summary>
        /// <remarks>
        /// A field rather than a property because it is <c>volatile</c>, and that is load-bearing: the
        /// actor loop and the test thread both write it, under the lock, and the test reads it without.
        /// C# has no volatile property, so the property SA1401 asks for would silently drop the
        /// guarantee this exists to provide.
        /// </remarks>
        [SuppressMessage("Design", "SA1401:Fields should be private",
                         Justification =
                             "Volatile cross-thread flag on a test double; a property cannot carry the volatile semantics.")]
        public volatile bool IsHeld;

        public int TelemetryCount
        {
            get
            {
                lock (_sync)
                {
                    return _telemetryCount;
                }
            }
        }

        /// <summary>Lets the held message go, and holds the loop again at the next telemetry.</summary>
        /// <remarks>
        /// <see cref="IsHeld"/> is cleared here rather than by the loop as it wakes, so once this returns,
        /// true means the next telemetry is held.
        /// </remarks>
        public void Step()
        {
            lock (_sync)
            {
                LetGo();
            }
        }

        /// <summary>Holds the loop at the next telemetry again, after a <see cref="Release"/>.</summary>
        public void Hold()
        {
            lock (_sync)
            {
                _open = false;
            }
        }

        /// <summary>Lets the held message go, and every telemetry after it until <see cref="Hold"/>.</summary>
        public void Release()
        {
            lock (_sync)
            {
                _open = true;
                LetGo();
            }
        }

        public void Enqueue(int printerId, DateTimeOffset receivedAt, TelemetryUpdate telemetry)
        {
            bool held;

            lock (_sync)
            {
                _telemetryCount++;
                held = !_open;
                IsHeld = held;
            }

            if (held)
            {
                _gate.Wait();
            }
        }

        public void Enqueue(int printerId, DateTimeOffset receivedAt, PrinterEventRecord eventRecord)
        {
        }

        /// <summary>One permit for the one held message, and none when nothing is held to use it.</summary>
        private void LetGo()
        {
            if (IsHeld)
            {
                IsHeld = false;
                _gate.Release();
            }
        }

        // Disposed by the test once the actor's loop has finished with it, unlike the production
        // write lock: this gate really does allocate a wait handle, and its lifetime ends with the
        // test rather than racing anything.
        public void Dispose()
        {
            _gate.Dispose();
        }
    }

    // ---------- Outbound command logging ----------

    /// <summary>
    /// Both halves of the pair, in one test because the correlation between them is the point: a
    /// "sent" line nobody can match to an answer is barely better than no line at all.
    /// </summary>
    [Fact]
    public async Task SendingAndAnsweringACommandAreBothLogged()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), logger: logger);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.PausePrint(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        uint commandId = CommandIdOf(sentFrames[0]);
        await actor.PostAsync(EventAnswering(commandId, PrinterEventType.Finished, null), CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        string[] messages = logger.Collector.GetSnapshot()
                                  .Where(record => record.Level == LogLevel.Debug)
                                  .Select(record => record.Message)
                                  .ToArray();

        messages.Should().Contain(message => message.Contains("sent PAUSE_PRINT", StringComparison.Ordinal) &&
                                             message.Contains(commandId.ToString(), StringComparison.Ordinal));

        messages.Should().Contain(message => message.Contains("answered with Finished", StringComparison.Ordinal) &&
                                             message.Contains(commandId.ToString(), StringComparison.Ordinal) &&
                                             message.Contains("ms", StringComparison.Ordinal));

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// Firmware's own rejection text is the usual explanation of a <c>Rejected</c>, and it is
    /// composed by the printer (<c>JC</c>'s macro strings) rather than by us - so it belongs in the
    /// line rather than only in the caller's return value.
    /// </summary>
    [Fact]
    public async Task ARejectionsReasonReachesTheLog()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), logger: logger);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SetPrinterIdle(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]), PrinterEventType.Rejected, "Can't set idle now"),
                              CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        logger.Collector.GetSnapshot()
              .Should().Contain(record => record.Message.Contains("Can't set idle now", StringComparison.Ordinal));

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// And reaches it cleaned and bounded: the text is the far end's, in a message of up to a
    /// megabyte, and an enrolled printer is still somebody else's program.
    /// </summary>
    [Fact]
    public async Task ARejectionsReasonReachesTheLogCleaned()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), logger: logger);

        Task<CommandSendResult> sendTask = actor.SendCommandAsync(new PrusaConnect.Commands.SetPrinterIdle(), CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);

        // Act
        await actor.PostAsync(EventAnswering(CommandIdOf(sentFrames[0]),
                                             PrinterEventType.Rejected,
                                             "No\u001B[2J" + new string('x', 5000),
                                             machineReason: "CODE\u001B[31m"),
                              CancellationToken.None);
        await Eventually(sendTask);

        // Assert
        FakeLogRecord answered = logger.Collector.GetSnapshot().Should()
                                       .ContainSingle(record => record.Message.Contains("answered with", StringComparison.Ordinal))
                                       .Subject;

        answered.StructuredState.Should().Contain(pair => pair.Key == "MachineReason" && pair.Value == "CODE\uFFFD[31m");
        answered.StructuredState.Should().Contain(
            pair => pair.Key == "Reason" &&
                    pair.Value!.StartsWith(": No\uFFFD[2Jxxx", StringComparison.Ordinal) &&
                    pair.Value.EndsWith("<5006 characters in all>", StringComparison.Ordinal));

        actor.Complete();
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// A command's arguments never reach the log - only its wire name and id.
    /// <see cref="StartConnectDownload.Hash"/> is the live case rather than a hypothetical one: it is
    /// today the capability token that lets whoever holds it fetch the file - once ownership is
    /// enforced by path the wire token no longer has to be unguessable - and <c>SET_TOKEN</c> will
    /// be a sharper one when token rotation is built.
    /// </summary>
    [Fact]
    public async Task ACommandsArgumentsAreNeverLogged()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), logger: logger);

        StartConnectDownload command = new()
        {
            Path = "/usb/secret-model.bgcode",
            Hash = "CAPABILITY-TOKEN-abc123",
            TeamId = 7,
            OriginalSize = 4096,
        };

        // Act
        Task<CommandSendResult> sendTask = actor.SendCommandAsync(command, CancellationToken.None);
        await WaitUntilAsync(() => sentFrames.Count == 1);
        await WaitForLogAsync(logger, "START_CONNECT_DOWNLOAD");

        // Assert - the frame carries them, the log does not
        sentFrames[0].Should().NotBeEmpty();

        string log = string.Join('\n', logger.Collector.GetSnapshot().Select(record => record.Message));

        log.Should().Contain("START_CONNECT_DOWNLOAD", "the wire name is the whole point of the line");
        log.Should().NotContain("CAPABILITY-TOKEN-abc123");
        log.Should().NotContain("secret-model.bgcode");

        actor.Complete();
        await Eventually(sendTask);
        await Eventually(actor.Completion);
    }

    /// <summary>
    /// The same rule against the command where breaking it would be worst. <c>SET_TOKEN</c> carries a
    /// printer's replacement credential, and its own remarks describe it as remote credential
    /// management - so logging its arguments would write the new secret to disk at the exact moment
    /// it is issued, in the log an operator is most likely to be reading and sharing when a printer
    /// is misbehaving.
    /// </summary>
    /// <remarks>
    /// This case only became possible when <c>SetToken</c> became <see cref="ISendableCommand"/>.
    /// While it was a hollow marker the assertion could not fail whatever the code did, which is why
    /// <see cref="ACommandsArgumentsAreNeverLogged"/> was written against
    /// <see cref="StartConnectDownload"/> instead.
    /// </remarks>
    [Fact]
    public async Task ARotatedTokenIsNeverLogged()
    {
        // Arrange
        List<byte[]> sentFrames = [];
        FakeLogger<PrinterConnectionActor> logger = new();
        PrinterConnectionActor actor = NewActor(OpenConnection(sentFrames), logger: logger);

        // Act
        Task<CommandSendResult> sendTask = actor.SendCommandAsync(
            new SetToken { Token = "replacement-token99" }, CancellationToken.None);

        await WaitUntilAsync(() => sentFrames.Count == 1);
        await WaitForLogAsync(logger, "SET_TOKEN");

        // Assert - it really is in the frame, and really is not in the log
        System.Text.Encoding.ASCII.GetString(sentFrames[0])
              .Should().Contain("replacement-token99", "the printer has to receive it, or the test proves nothing");

        string log = string.Join('\n', logger.Collector.GetSnapshot().Select(record => record.Message));

        log.Should().Contain("SET_TOKEN");
        log.Should().NotContain("replacement-token99");

        actor.Complete();
        await Eventually(sendTask);
        await Eventually(actor.Completion);
    }

    /// <summary>Records every call instead of acting on it - captured-value assertions
    /// (<c>sink.TelemetryCalls[0].Telemetry.Status</c>) fail far more legibly than an
    /// <c>Arg.Is&lt;&gt;</c> lambda, which is why this stays a class rather than a substitute.</summary>
    private sealed class RecordingTelemetrySink : ITelemetrySink
    {
        public List<(int printerId, DateTimeOffset receivedAt, TelemetryUpdate telemetry)> TelemetryCalls { get; } = [];

        public List<(int printerId, DateTimeOffset receivedAt, PrinterEventRecord eventRecord)> EventCalls { get; } = [];

        public void Enqueue(int printerId, DateTimeOffset receivedAt, TelemetryUpdate telemetry)
        {
            TelemetryCalls.Add((printerId, receivedAt, telemetry));
        }

        public void Enqueue(int printerId, DateTimeOffset receivedAt, PrinterEventRecord eventRecord)
        {
            EventCalls.Add((printerId, receivedAt, eventRecord));
        }
    }
}
