using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

using NSubstitute;

using Homespool.Host.Exceptions;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Queue;
using Homespool.Host.Telemetry;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterConnectionSession"/>'s teardown sequence - the six ordered steps that used to
/// live in <c>PrusaConnectPrinterController.ConnectWebSocket</c>'s <c>finally</c>, where nothing but
/// comments enforced them because nothing could reach them without a real WebSocket upgrade.
/// </summary>
/// <remarks>
/// <para>
/// Every case here pins an invariant that cost a defect on 2026-07-25. They are unit tests, with no
/// <c>HttpContext</c> and no socket: the read loop's end is supplied by a stub handler, so each way
/// a connection can finish is produced directly rather than raced for.
/// </para>
/// <para>
/// Unregister-before-close is asserted as the invariant it actually is - the connection is no longer
/// reachable through the registry when the close frame goes out - rather than as a call order. That
/// uses the real <see cref="PrinterConnectionRegistry"/>, which is what a command would consult, so
/// the test fails for the reason the bug would have happened rather than for a sequence that merely
/// implies it.
/// </para>
/// </remarks>
public class PrinterConnectionSessionTests
{
    private const int PrinterId = 7;

    /// <summary>
    /// Shared and never observed: the session pokes it when a printer registers, and nothing here
    /// cares. Static because it is a process-wide singleton in production too, which also keeps four
    /// test classes from growing disposal ceremony for a semaphore that outlives them all.
    /// </summary>
    private static readonly QueueSignal QueueSignal = new();

    /// <summary>
    /// Short, because two of the cases below deliberately wait it out. The production default (5s)
    /// is generous for a mailbox holding seconds of traffic; nothing here depends on the value.
    /// </summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMilliseconds(150);

    private readonly PrinterConnectionRegistry _registry = new(TimeProvider.System, NullLogger<PrinterConnectionRegistry>.Instance);
    private readonly FakeLogger<PrinterConnectionSession> _logger = new();

    private IReadOnlyList<FakeLogRecord> LogRecords => _logger.Collector.GetSnapshot();

    /// <summary>An actor whose mailbox drains the moment it is completed - the ordinary case.</summary>
    private static IPrinterConnectionActor DrainedActor()
    {
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.Completion.Returns(Task.CompletedTask);

        return actor;
    }

    /// <summary>
    /// An actor that does what the real one does when it is completed: its loop finishes, because a
    /// completed mailbox with nothing left in it is the end of the loop. That is the whole of the
    /// actor behaviour the two shut-down-from-outside cases turn on.
    /// </summary>
    private static IPrinterConnectionActor CompletableActor()
    {
        TaskCompletionSource loop = new();
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();

        actor.Completion.Returns(loop.Task);

        // TrySet, because the session's own teardown completes the actor a second time.
        actor.When(a => a.Complete()).Do(_ => loop.TrySetResult());

        return actor;
    }

    private PrinterConnectionSession NewSession(WebSocketHandler handler, IPrinterConnectionActor actor)
    {
        // The signal is poked when a printer registers. Nothing here observes it - these cases are
        // about the teardown sequence - so it is a live instance rather than a substitute, which is
        // also what makes the poke itself unable to affect the results.
        return new(handler, _registry, new StubActorFactory(actor), QueueSignal, _logger)
        {
            ActorDrainTimeout = DrainTimeout,
        };
    }

    /// <summary>
    /// Runs a session whose read loop ends the way <paramref name="handlerEnd"/> says, over a pipe
    /// nothing ever writes to.
    /// </summary>
    private (FakeConnection connection, Func<Task> run) Arrange(Func<Task> handlerEnd,
                                                                IPrinterConnectionActor? actor = null)
    {
        return Arrange(_ => handlerEnd(), actor);
    }

    /// <summary>
    /// As above, for the cases whose read loop has no end of its own: the session's own token is the
    /// only thing that can finish it, which is exactly what a silent client leaves behind.
    /// </summary>
    private (FakeConnection connection, Func<Task> run) Arrange(Func<CancellationToken, Task> handlerEnd,
                                                                IPrinterConnectionActor? actor = null)
    {
        FakeConnection connection = new(_registry);
        Pipe wire = new();
        PrinterConnectionSession session = NewSession(new StubWebSocketHandler(handlerEnd), actor ?? DrainedActor());

        return (connection, () => session.RunAsync(PrinterId, connection, wire.Reader, overPlaintext: false, CancellationToken.None));
    }

    /// <summary>
    /// The printer closed its end: the handler returns, and the connection is closed normally. Also
    /// the base case for unregister-before-close.
    /// </summary>
    [Fact]
    public async Task HandlerReturningClosesNormallyAfterUnregistering()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) = Arrange(() => Task.CompletedTask);

        // Act
        await run();

        // Assert
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        connection.WasRegisteredAtClose.Should().BeFalse(
            "a command that passes IsOpen while the connection is still in the registry can start writing, and the close frame is a write too");
        _registry.IsConnected(PrinterId).Should().BeFalse();
    }

    /// <summary>
    /// Cancellation landing inside a read throws out of the handler. That is an ordinary end to a
    /// WebSocket request - shutdown, or Kestrel aborting it - so it must not escape, and must not be
    /// logged as a fault.
    /// </summary>
    [Fact]
    public async Task CancellationClosesNormallyAndIsNotRethrown()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) =
            Arrange(() => throw new OperationCanceledException());

        // Act
        Func<Task> act = run;

        // Assert
        await act.Should().NotThrowAsync();
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
        connection.WasRegisteredAtClose.Should().BeFalse();
        LogRecords.Should().OnlyContain(r => r.Level == LogLevel.Debug,
                                        "an aborted or shutting-down connection is not a fault");
    }

    /// <summary>
    /// The handler's contract: malformed JSON is a protocol violation. The close says so, and the
    /// exception still surfaces to the caller.
    /// </summary>
    [Fact]
    public async Task MalformedJsonClosesWithPolicyViolationAndStillPropagates()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) =
            Arrange(() => throw new JsonException("malformed"));

        // Act
        Func<Task> act = run;

        // Assert
        await act.Should().ThrowAsync<JsonException>();
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        connection.WasRegisteredAtClose.Should().BeFalse();
    }

    /// <summary>
    /// A socket closed for flooding is a policy violation, closed on and still propagated - the same
    /// shape as malformed JSON, so the controller swallows it rather than logging a 500 per reconnect.
    /// </summary>
    [Fact]
    public async Task AFloodClosesWithPolicyViolationAndStillPropagates()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) =
            Arrange(() => throw new PrinterFloodException(7, TimeSpan.FromMinutes(2), 5));

        // Act
        Func<Task> act = run;

        // Assert
        await act.Should().ThrowAsync<PrinterFloodException>();
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        connection.WasRegisteredAtClose.Should().BeFalse();
    }

    /// <summary>
    /// Printers drop off the network without a close handshake all the time. Routine, not a fault -
    /// and it must not escape into the request pipeline as a 500.
    /// </summary>
    [Fact]
    public async Task AbruptDisconnectIsNotRethrown()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) =
            Arrange(() => throw new WebSocketException("peer vanished"));

        // Act
        Func<Task> act = run;

        // Assert
        await act.Should().NotThrowAsync();
        connection.WasRegisteredAtClose.Should().BeFalse();
        LogRecords.Should().OnlyContain(r => r.Level == LogLevel.Debug);
    }

    /// <summary>
    /// A connection whose actor is shut down from outside must end, even though the printer has said
    /// nothing and will say nothing. Completing the mailbox is not enough on its own: the read loop
    /// only learns of a closed mailbox when it next posts to it, so a client that upgrades and stays
    /// silent would otherwise keep its socket, pipe and request indefinitely - once per upgrade, at
    /// whatever rate it cares to reconnect.
    /// </summary>
    /// <remarks>
    /// Bounded rather than a bare await, deliberately: a regression here does not fail an assertion,
    /// it hangs, and a hung suite is far more expensive to diagnose than a failed one.
    /// </remarks>
    [Fact]
    public async Task AnActorShutDownFromOutsideEndsAConnectionThatIsSayingNothing()
    {
        // Arrange - a read loop with no end of its own, which is what a silent client produces
        IPrinterConnectionActor actor = CompletableActor();
        (FakeConnection connection, Func<Task> run) = Arrange(token => Task.Delay(Timeout.Infinite, token), actor);

        Task session = run();

        // Act - all that displacement and printer deletion actually do
        actor.Complete();

        // Assert
        await session.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        connection.CloseStatus.Should().NotBeNull("a connection whose actor has finished must not keep its socket");
        _registry.IsConnected(PrinterId).Should().BeFalse();
    }

    /// <summary>
    /// The same invariant reached the way it is reached in production - through the registry, whose
    /// displacement log line says the loser has been shut down. Written against the real registry
    /// rather than a direct <c>Complete()</c> so it fails if that claim stops being true, whichever
    /// side stopped making it good.
    /// </summary>
    [Fact]
    public async Task ASecondConnectionForThePrinterTearsDownTheOneItDisplaced()
    {
        // Arrange
        (FakeConnection connection, Func<Task> run) =
            Arrange(token => Task.Delay(Timeout.Infinite, token), CompletableActor());

        Task session = run();

        // Act - one valid fingerprint and token is all this takes, and it can be repeated
        IPrinterConnectionActor newcomer = DrainedActor();
        _registry.Register(PrinterId, newcomer, overPlaintext: false);

        // Assert
        await session.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        connection.CloseStatus.Should().NotBeNull();

        // The loser's teardown unregisters by instance, so the newcomer keeps the slot - which is
        // also why WasRegisteredAtClose says nothing useful here.
        _registry.TryGet(PrinterId, out IPrinterLink? live).Should().BeTrue();
        live.Should().BeSameAs(newcomer);
    }

    /// <summary>
    /// The one step no token cancels is the actor loop's socket write, so the drain wait is bounded.
    /// An unbounded wait here would hold the request open with no ceiling at all - the shutdown
    /// stall the connection's linked ApplicationStopping token exists to prevent, without even
    /// Kestrel's 30s limit. Abandoning the actor is the deliberate outcome, and the close still goes.
    /// </summary>
    [Fact]
    public async Task AnActorThatNeverDrainsIsAbandonedWithinTheBound()
    {
        // Arrange
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();

        // Never completes: the wedged-send case, which the timeout is the only thing bounding.
        actor.Completion.Returns(new TaskCompletionSource().Task);

        (FakeConnection connection, Func<Task> run) = Arrange(() => Task.CompletedTask, actor);

        // Act
        Task session = run();

        // Assert
        await session.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure, "the close is attempted regardless");
        LogRecords.Should().ContainSingle(r => r.Level == LogLevel.Warning)
                  .Which.Message.Should().Contain("abandoning");
    }

    /// <summary>
    /// A faulted actor loop is logged, not rethrown: this happens in a <c>finally</c>, where throwing
    /// would replace whatever exception sent us into it.
    /// </summary>
    [Fact]
    public async Task AFaultedActorLoopIsLoggedAndNotRethrown()
    {
        // Arrange
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.Completion.Returns(Task.FromException(new InvalidOperationException("loop broke")));

        (FakeConnection connection, Func<Task> run) =
            Arrange(() => throw new JsonException("malformed"), actor);

        // Act
        Func<Task> act = run;

        // Assert - the JsonException still wins; the actor's fault does not replace it
        await act.Should().ThrowAsync<JsonException>();
        connection.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        LogRecords.Should().ContainSingle(r => r.Level == LogLevel.Error);
    }

    /// <summary>
    /// The session consumes the reader, so the session completes it - the pipelines contract the
    /// controller hands it over on. Observed from the writer's side, which is where a reader's
    /// completion becomes visible.
    /// </summary>
    [Fact]
    public async Task TheReaderIsCompleted()
    {
        // Arrange
        Pipe wire = new();
        FakeConnection connection = new(_registry);
        PrinterConnectionSession session = NewSession(new StubWebSocketHandler(_ => Task.CompletedTask), DrainedActor());

        // Act
        await session.RunAsync(PrinterId, connection, wire.Reader, overPlaintext: false, CancellationToken.None);

        // Assert - a write after the reader completed reports it, which is how a producer learns
        FlushResult flush = await wire.Writer.WriteAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        flush.IsCompleted.Should().BeTrue();
    }

    /// <summary>Hands the session a caller-supplied actor instead of building one over a socket.</summary>
    private sealed class StubActorFactory(IPrinterConnectionActor actor)
        : PrinterConnectionActorFactory(Substitute.For<ITelemetrySink>(),
                                        NullLogger<PrinterConnectionActor>.Instance,
                                        TestOptions.Monitor(new PrusaConnectOptions()),
                                        Substitute.For<ITransferContentStore>(),
                                        PrinterTrafficLogTests.Off)
    {
        public override IPrinterConnectionActor Create(int printerId, IPrinterConnection connection)
        {
            return actor;
        }
    }

    /// <summary>
    /// Supplies the read loop's ending, which is all the session cares about. The token is handed to
    /// <paramref name="end"/> rather than ignored, so a case can produce the one ending that is not
    /// the printer's doing: a loop that returns only because the session cancelled it.
    /// </summary>
    private sealed class StubWebSocketHandler(Func<CancellationToken, Task> end)
        : WebSocketHandler(NullLogger<WebSocketHandler>.Instance,
                           new MessageDispatcher(NullLogger<MessageDispatcher>.Instance,
                                                 new UnknownFieldTracker(NullLogger<UnknownFieldTracker>.Instance),
                                                 TimeProvider.System,
                                                 PrinterTrafficLogTests.Off,
                                                 new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance)),
                           TestOptions.Monitor(new PrusaConnectOptions()),
                           new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance),
                           new PrinterFloodTimeouts(TimeProvider.System),
                           TimeProvider.System)
    {
        public override Task HandlePrusaWebsocket(PipeReader input,
                                                  int printerId,
                                                  IPrinterConnectionActor actor,
                                                  CancellationToken cancellationToken)
        {
            return end(cancellationToken);
        }
    }

    /// <summary>
    /// A connection that records how it was closed, and - the point of it - whether the printer was
    /// still reachable through the registry at that moment. A substitute could assert the call
    /// order; only this can assert the state a racing command would actually have observed.
    /// </summary>
    private sealed class FakeConnection(PrinterConnectionRegistry registry) : IClosablePrinterConnection
    {
        public WebSocketCloseStatus? CloseStatus { get; private set; }

        public bool WasRegisteredAtClose { get; private set; }

        public bool IsOpen => true;

        public ValueTask<CommandHandover> SendCommandAsync(uint commandId, ISendableCommand command, CancellationToken cancellationToken, PrusaConnect.PrinterDialect? dialect = null)
        {
            return ValueTask.FromResult(CommandHandover.Written);
        }

        public PendingCommand? TakeParkedCommand()
        {
            return null;
        }

        public Task CloseOutputAsync(WebSocketCloseStatus closeStatus)
        {
            CloseStatus = closeStatus;
            WasRegisteredAtClose = registry.TryGet(PrinterId, out _);

            return Task.CompletedTask;
        }
    }
}
