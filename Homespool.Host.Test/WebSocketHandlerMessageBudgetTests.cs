using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;

using NSubstitute;

using Homespool.Host.Exceptions;
using Homespool.Host.PrusaConnect;

namespace Homespool.Host.Test;

/// <summary>
/// <c>WebSocketHandler</c> spends a <see cref="MessageBudget"/> per message: past the burst it
/// waits before reading on, it says so once per printer, a shutdown does not wait for it, and a
/// socket over its budget for too long is closed.
/// </summary>
/// <remarks>
/// On a <see cref="FakeTimeProvider"/>, so a wait holds until the test moves the clock - and the
/// test moves it only once the handler is waiting on it, never on a guess at how far the loop has
/// got. Every message is written up front, which is what a sender over its budget looks like: the
/// bytes are there, and whether they are handled is the handler's choice.
/// </remarks>
public class WebSocketHandlerMessageBudgetTests
{
    private const string Telemetry = """{"state":"PRINTING"}""";

    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private readonly WaitAnnouncingClock _clock = new();
    private readonly FakeLogger<WebSocketHandler> _handlerLog = new();
    private readonly FakeLogger<PrinterWireComplaints> _complaintLog = new();
    private readonly CountingMessageDispatcher _dispatcher = new();
    private readonly PrinterFloodTimeouts _floodTimeouts;

    public WebSocketHandlerMessageBudgetTests()
    {
        _floodTimeouts = new PrinterFloodTimeouts(_clock);
    }

    [Fact]
    public async Task PastTheBurstEachMessageWaitsForTheRefill()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 2).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 4))),
                                     TestContext.Current.CancellationToken);

        // Act, and assert as the clock moves
        (await HandlerWaitsAsync()).Should().Be(OneSecond);
        _dispatcher.Count.Should().Be(2, "the burst is spent");

        // Longer than the one-second wait itself, so a wait timed on the real clock rather than the
        // handler's would have ended by now.
        await Task.Delay(TimeSpan.FromMilliseconds(1200), TestContext.Current.CancellationToken);
        _dispatcher.Count.Should().Be(2, "the burst is spent and the clock has not moved");

        _clock.Advance(OneSecond);
        (await HandlerWaitsAsync()).Should().Be(OneSecond);
        _dispatcher.Count.Should().Be(3);

        _clock.Advance(OneSecond);
        await wire.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        _dispatcher.Count.Should().Be(4, "a message over the budget is delayed, never dropped");
    }

    [Fact]
    public async Task AMessageOverTheBudgetIsSaidOnceNamingThePrinterAndTheSettings()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 1).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        // Act
        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 3))),
                                     TestContext.Current.CancellationToken);

        // Both messages after the first go over the budget, so there are two waits to say once.
        for (int i = 0; i < 2; i++)
        {
            (await HandlerWaitsAsync()).Should().Be(OneSecond);
            _clock.Advance(OneSecond);
        }

        await wire.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        _dispatcher.Count.Should().Be(3);

        FakeLogRecord line = _complaintLog.Collector.GetSnapshot().Should().ContainSingle().Subject;

        line.Level.Should().Be(LogLevel.Warning);
        Property(line, "PrinterId").Should().Be("7");
        Property(line, "Complaint").Should().Be("sent messages faster than its budget, and is being read more slowly");
        Property(line, "Detail").Should().Contain("1000 ms").And.Contain("PrusaConnect:MessagesPerSecond");
    }

    [Fact]
    public async Task AMessageWithinTheBudgetSaysNothing()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 3).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        // Act
        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 3))),
                                     TestContext.Current.CancellationToken);
        await wire.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        _dispatcher.Count.Should().Be(3);
        _complaintLog.Collector.GetSnapshot().Should().BeEmpty();
    }

    /// <summary>
    /// A shutdown cancels the read loop, and a loop waiting out its budget must end on it at once -
    /// not after the wait, which an attacker's debt can make as long as they like.
    /// </summary>
    [Fact]
    public async Task CancellingWhileWaitingOutTheBudgetEndsTheLoopAtOnce()
    {
        // Arrange
        Pipe wire = new();
        using CancellationTokenSource connectionEnd = new();
        Task run = NewHandler(perSecond: 1, burst: 1).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), connectionEnd.Token);

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 100))),
                                     TestContext.Current.CancellationToken);
        (await HandlerWaitsAsync()).Should().Be(OneSecond);

        // Act
        await connectionEnd.CancelAsync();

        // Assert
        Func<Task> ending = () => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await ending.Should().ThrowAsync<OperationCanceledException>();
        _dispatcher.Count.Should().Be(1);
    }

    /// <summary>
    /// A socket over its budget for longer than the flood timeout is closed: the read loop throws,
    /// which the session turns into a close, and one warning names the setting that did it.
    /// </summary>
    [Fact]
    public async Task ASocketOverItsBudgetPastTheFloodTimeoutIsClosed()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 1, floodSeconds: 2).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 50))),
                                     TestContext.Current.CancellationToken);

        // Act - two seconds over the budget is the limit, not past it, so the third wait is the last.
        for (int i = 0; i < 3; i++)
        {
            (await HandlerWaitsAsync()).Should().Be(OneSecond);
            _clock.Advance(OneSecond);
        }

        // Assert
        Func<Task> ending = () => run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        PrinterFloodException flood = (await ending.Should().ThrowAsync<PrinterFloodException>()).Which;

        flood.PrinterId.Should().Be(7);
        flood.OverBudgetFor.Should().Be(TimeSpan.FromSeconds(3));
        _dispatcher.Count.Should().Be(3, "the message that found the timeout passed is not handled");

        FakeLogRecord line = _handlerLog.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Warning).Subject;

        Property(line, "PrinterId").Should().Be("7");
        line.Message.Should().Contain("PrusaConnect:MessageFloodTimeoutSeconds");
    }

    /// <summary>
    /// The limit belongs to the printer, not the connection: one that comes back and floods again gets
    /// twice as long before it is closed again, and a different printer still gets the first limit.
    /// </summary>
    [Fact]
    public async Task APrinterClosedForFloodingGetsLongerTheNextTime()
    {
        // Act
        TimeSpan first = await FloodUntilClosedAsync(printerId: 7, waits: 3);
        TimeSpan second = await FloodUntilClosedAsync(printerId: 7, waits: 5);
        TimeSpan another = await FloodUntilClosedAsync(printerId: 8, waits: 3);

        // Assert
        first.Should().Be(TimeSpan.FromSeconds(3), "the limit is two seconds, and this is the first wait past it");
        second.Should().Be(TimeSpan.FromSeconds(5), "the limit has doubled to four");
        another.Should().Be(TimeSpan.FromSeconds(3));

        _handlerLog.Collector.GetSnapshot()
                   .Where(line => line.Level == LogLevel.Warning)
                   .Select(line => (Property(line, "LimitSeconds"), Property(line, "NextLimitSeconds")))
                   .Should().Equal(("2", "4"), ("4", "8"), ("2", "4"));
    }

    /// <summary>
    /// A connection stays open for days, so its limit is the printer's as it stands when it floods, not
    /// as it stood when it connected: closes a day old are forgotten without it having to reconnect.
    /// </summary>
    [Fact]
    public async Task AConnectionOpenPastTheDayIsBackAtTheFirstLimit()
    {
        // Arrange
        await FloodUntilClosedAsync(printerId: 7, waits: 3);

        // Act
        TimeSpan overBudgetFor = await FloodUntilClosedAsync(printerId: 7, waits: 3, quietFirst: PrinterFloodTimeouts.ForgottenAfter);

        // Assert
        overBudgetFor.Should().Be(TimeSpan.FromSeconds(3));

        _handlerLog.Collector.GetSnapshot()
                   .Where(line => line.Level == LogLevel.Warning)
                   .Select(line => (Property(line, "LimitSeconds"), Property(line, "NextLimitSeconds")))
                   .Should().Equal(("2", "4"), ("2", "4"));
    }

    /// <summary>
    /// The timeout is on one unbroken run over the budget: a quiet spell ends the run, and the next
    /// one is counted from its own start rather than from the first.
    /// </summary>
    [Fact]
    public async Task AQuietSpellStartsTheFloodTimeoutAgain()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 1, floodSeconds: 2).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        // Act - one message over the budget, a silence far longer than the timeout, then the same again.
        for (int i = 1; i <= 2; i++)
        {
            await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 2))),
                                         TestContext.Current.CancellationToken);
            (await HandlerWaitsAsync()).Should().Be(OneSecond);
            _clock.Advance(OneSecond);

            // Handled means past the flood check, so the silence cannot land inside the wait.
            SpinWait.SpinUntil(() => _dispatcher.Count == i * 2, TimeSpan.FromSeconds(30)).Should().BeTrue();
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        await wire.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Assert
        _dispatcher.Count.Should().Be(4);
        _handlerLog.Collector.GetSnapshot().Should().NotContain(r => r.Level == LogLevel.Warning);
    }

    /// <summary>A flood timeout of zero keeps the wait and never closes.</summary>
    [Fact]
    public async Task AFloodTimeoutOfZeroNeverCloses()
    {
        // Arrange
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 1, floodSeconds: 0).HandlePrusaWebsocket(
            wire.Reader, printerId: 7, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 6))),
                                     TestContext.Current.CancellationToken);

        // Act
        for (int i = 0; i < 5; i++)
        {
            (await HandlerWaitsAsync()).Should().Be(OneSecond);
            _clock.Advance(OneSecond);
        }

        await wire.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Assert
        _dispatcher.Count.Should().Be(6);
        _handlerLog.Collector.GetSnapshot().Should().NotContain(r => r.Level == LogLevel.Warning);
    }

    private static string? Property(FakeLogRecord record, string name)
    {
        return record.StructuredState!.FirstOrDefault(pair => pair.Key == name).Value;
    }

    /// <summary>
    /// Waits for the handler to start waiting out its budget, and answers how long it will wait. Once
    /// this returns, moving the clock by that much is sure to end the wait.
    /// </summary>
    /// <remarks>
    /// The timeout is on the real clock and only for a handler that never waits at all; it is generous
    /// because nothing here depends on how soon the read loop is scheduled.
    /// </remarks>
    private async Task<TimeSpan> HandlerWaitsAsync()
    {
        return await _clock.Waits.ReadAsync(TestContext.Current.CancellationToken)
                                 .AsTask()
                                 .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Floods a new connection until it is closed, which must take exactly <paramref name="waits"/>
    /// one-second waits, and answers how long it had been over its budget. The connection is open and
    /// silent for <paramref name="quietFirst"/> before the flood.
    /// </summary>
    private async Task<TimeSpan> FloodUntilClosedAsync(int printerId, int waits, TimeSpan quietFirst = default)
    {
        Pipe wire = new();
        Task run = NewHandler(perSecond: 1, burst: 1, floodSeconds: 2).HandlePrusaWebsocket(
            wire.Reader, printerId, Substitute.For<IPrinterConnectionActor>(), CancellationToken.None);

        _clock.Advance(quietFirst);

        await wire.Writer.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Telemetry, 50))),
                                     TestContext.Current.CancellationToken);

        for (int i = 0; i < waits; i++)
        {
            (await HandlerWaitsAsync()).Should().Be(OneSecond);
            _clock.Advance(OneSecond);
        }

        Func<Task> ending = () => run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        return (await ending.Should().ThrowAsync<PrinterFloodException>()).Which.OverBudgetFor;
    }

    private WebSocketHandler NewHandler(int perSecond, int burst, int floodSeconds = 120)
    {
        return new(_handlerLog,
                   _dispatcher,
                   TestOptions.Monitor(new PrusaConnectOptions
                   {
                       MessagesPerSecond = perSecond,
                       MessageBurst = burst,
                       MessageFloodTimeoutSeconds = floodSeconds,
                   }),
                   new PrinterWireComplaints(_complaintLog),
                   _floodTimeouts,
                   _clock);
    }

    /// <summary>
    /// A <see cref="FakeTimeProvider"/> that announces every timer created on it, with its due time,
    /// so a test can move the clock only once the handler is waiting on it.
    /// </summary>
    /// <remarks>
    /// Moving a fake clock fires only the timers that already exist. The handler takes its token,
    /// complains, and only then creates the timer it waits on - so a test that moves the clock as soon
    /// as it sees a message handled can land in between, and the timer is then created a whole wait
    /// after a clock that has already moved: nothing ever fires it, however long the test waits.
    /// Waiting for the complaint instead leaves the same gap, since it is said before the timer exists.
    /// </remarks>
    private sealed class WaitAnnouncingClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _waits = Channel.CreateUnbounded<TimeSpan>();

        /// <summary>The due time of each timer, in the order they were created.</summary>
        public ChannelReader<TimeSpan> Waits => _waits.Reader;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            _waits.Writer.TryWrite(dueTime);

            return timer;
        }
    }

    /// <summary>
    /// Counts what reaches the dispatcher and posts nothing, so the actor can stay a bare substitute.
    /// </summary>
    private sealed class CountingMessageDispatcher()
        : MessageDispatcher(NullLogger<MessageDispatcher>.Instance,
                            new UnknownFieldTracker(NullLogger<UnknownFieldTracker>.Instance),
                            TimeProvider.System,
                            PrinterTrafficLogTests.Off,
                            new PrinterWireComplaints(NullLogger<PrinterWireComplaints>.Instance))
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ConnectionMessage? Classify(int printerId, JsonElement root, IReadOnlyList<NonFiniteToken> nonFinite)
        {
            Interlocked.Increment(ref _count);

            return null;
        }
    }
}
