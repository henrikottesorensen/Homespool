using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authorisation;
using Homespool.Host.Exceptions;
using Homespool.Host.Firmware;
using Homespool.Host.Localisation;
using Homespool.Host.PrintFiles;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Queue;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrintQueueService"/> - the list a printer pulls from, and who may change it.
/// </summary>
/// <remarks>
/// The permission split is the part worth pinning: <b>one shared queue per printer</b>, added to
/// with <c>Print</c>, reordered and cleared of anybody's entries with <c>ControlPrinter</c>, and
/// merely readable with <c>ViewQueue</c>.
/// </remarks>
[SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
                 Justification = "TestTelemetryContext.For builds a second context over the same SQLite file the " +
                                 "test already owns and deletes in Dispose. EF opens and closes the connection per " +
                                 "query, so nothing is held between them, and a per-call context is what keeps each " +
                                 "read free of another one's change tracking.")]
public sealed class PrintQueueServiceTests : IDisposable
{
    private const long Alice = 1;
    private const long Bob = 2;

    private readonly QueueSignal _signal = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "homespool-queue-" + Guid.NewGuid().ToString("N"));
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-queue-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        _signal.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        foreach (string path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task QueuedFilesComeBackInTheOrderTheyWereAdded()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode", "three.gcode");

        // Act
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "one.gcode",
                                 TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "two.gcode",
                                 TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "three.gcode",
                                 TestContext.Current.CancellationToken);

        // Assert
        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("one.gcode", "two.gcode", "three.gcode");
    }

    /// <summary>
    /// Moving renumbers the queue rather than swapping two rows, so the positions keep describing the
    /// order plainly.
    /// </summary>
    [Fact]
    public async Task MovingAJobReordersTheQueueAndRenumbersIt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode", "three.gcode");

        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode", TestContext.Current.CancellationToken);
        QueuedPrint third = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "three.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;

        // Act
        bool moved = await queue.MoveAsync(printer.Id, third.PrintUuid, TestCallers.Scoped(Alice, Capability.ControlPrinter), 0,
                                           TestContext.Current.CancellationToken);

        // Assert
        moved.Should().BeTrue();

        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("three.gcode", "one.gcode", "two.gcode");
        jobs.Select(job => job.Position).Should().Equal(0, 1, 2);
    }

    /// <summary>An index past the end is clamped rather than refused - "send it to the back".</summary>
    [Fact]
    public async Task MovingPastTheEndPutsAJobLast()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode");

        QueuedPrint first = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode", TestContext.Current.CancellationToken);

        // Act
        await queue.MoveAsync(printer.Id, first.PrintUuid, TestCallers.Scoped(Alice, Capability.ControlPrinter), 99,
                              TestContext.Current.CancellationToken);

        // Assert
        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("two.gcode", "one.gcode");
    }

    /// <summary>
    /// Cancelling from the middle leaves a gap in the positions, which is harmless - the order is the
    /// sort, not the values - and a later enqueue must not collide with a position still in use.
    /// </summary>
    [Fact]
    public async Task EnqueueingAfterACancelDoesNotReuseAPosition()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode", "three.gcode");

        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        QueuedPrint second = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode",
                                                      TestContext.Current.CancellationToken)).Queued;

        // Act
        await queue.CancelAsync(printer.Id, second.PrintUuid, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "three.gcode",
                                 TestContext.Current.CancellationToken);

        // Assert
        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("one.gcode", "three.gcode");
        jobs.Select(job => job.Position).Should().OnlyHaveUniqueItems();
    }

    /// <summary>The same file twice is allowed - two copies is an ordinary thing to want.</summary>
    [Fact]
    public async Task TheSameFileCanBeQueuedTwice()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        // Act
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "one.gcode",
                                 TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "one.gcode",
                                 TestContext.Current.CancellationToken);

        // Assert
        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Should().HaveCount(2);
        jobs.Select(job => job.FileId).Distinct().Should().HaveCount(1);
    }

    /// <summary>
    /// Queueing a file again lifts the holds whose exit is a person, and only those - with a fresh
    /// refusal count, so the next attempt is not re-held at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Seven holds say "look, then decide"</b>: an unresolved print start, a transfer the printer
    /// kept refusing or kept abandoning, a print it kept refusing to start, a transfer somebody stopped
    /// at the printer, a file too large to send, and a file the printer would not name. Asking for the file again is that decision. The other holds are conditions the
    /// loop re-checks itself, and wanting the file more changes none of them, so they stay.
    /// </para>
    /// <para>
    /// The count matters as much as the reason: left at the bound, the very next identical refusal
    /// would re-hold, and the re-queue would have bought one attempt instead of a fresh set.
    /// </para>
    /// <para>
    /// <b>A file already on the drive is both kinds</b>: a person's once the printer has been asked
    /// about it as often as it is asked, and the loop's until then.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(PrintHoldReason.PrintStartUnresolved, true)]
    [InlineData(PrintHoldReason.TransferRefused, true)]
    [InlineData(PrintHoldReason.TransferAborted, true)]
    [InlineData(PrintHoldReason.TransferStopped, true)]
    [InlineData(PrintHoldReason.FileTooLarge, true)]
    [InlineData(PrintHoldReason.PrintRefused, true)]
    [InlineData(PrintHoldReason.PrinterPathUnknown, true)]
    [InlineData(PrintHoldReason.InsufficientSpace, false)]
    [InlineData(PrintHoldReason.FileExistsDifferentSize, false)]
    [InlineData(PrintHoldReason.FileExistsUnknownSize, false)]
    [InlineData(PrintHoldReason.FileExistsUnknownSize, true, TransferRetryRules.FileExistsCode)]
    [InlineData(PrintHoldReason.FileExistsUnknownSize, false, TransferRetryRules.FileExistsCode, RefusalRetries.HoldAfter - 1)]
    public async Task QueueingAgainLiftsOnlyTheHoldsAPersonClears(PrintHoldReason hold,
                                                                  bool lifted,
                                                                  string refusalCode = "STORAGE_FAILURE",
                                                                  int refusalCount = RefusalRetries.HoldAfter)
    {
        // Arrange - the file queued once and held
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");
        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);

        HSFile file = await context.Files.SingleAsync(TestContext.Current.CancellationToken);

        context.FilesOnPrinters.Add(new FileOnPrinter
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            HoldReason = hold,
            BlockedAt = DateTimeOffset.UnixEpoch,
            TransferRefusalCount = refusalCount,
            TransferRefusedAt = DateTimeOffset.UnixEpoch,
            TransferRefusalCode = refusalCode,
            TransferRefusalReason = "Failed to create directory",
            StartRefusalCount = RefusalRetries.HoldAfter,
            StartRefusedAt = DateTimeOffset.UnixEpoch,
            StartRefusalReason = "Can't print now",
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "one.gcode",
                                 TestContext.Current.CancellationToken);

        // Assert
        context.ChangeTracker.Clear();
        FileOnPrinter row = await context.FilesOnPrinters.SingleAsync(TestContext.Current.CancellationToken);

        if (lifted)
        {
            row.HoldReason.Should().BeNull("queueing again is somebody saying they have looked");
            row.TransferRefusalCount.Should().BeNull("a lifted hold starts a fresh set of attempts");
            row.TransferRefusalReason.Should().BeNull("no stale words may outlive the hold they explained");
            row.StartRefusalCount.Should().BeNull("a refused start's count is lifted with its hold");
            row.StartRefusalReason.Should().BeNull();
        }
        else
        {
            row.HoldReason.Should().Be(hold, "wanting the file more does not change the printer");
        }
    }

    [Fact]
    public async Task QueueingAFileTheCallerDoesNotHaveIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);

        // Act
        Func<Task> act = () => queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "nothing.gcode",
                                                  TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<PrintFileNotFoundException>();
    }

    /// <summary>
    /// <c>ViewQueue</c> without <c>Print</c> sees the queue but cannot add to it - the split this
    /// service exists to hold.
    /// </summary>
    [Fact]
    public async Task ReadingIsAllowedWithoutPrintButQueueingIsNot()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Viewer);
        PrintQueueService queue = NewQueue(context);

        // Act
        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);
        Func<Task> enqueue = () => queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                      TestContext.Current.CancellationToken);

        // Assert
        jobs.Should().BeEmpty();
        await enqueue.Should().ThrowAsync<TeamAccessDeniedException>();
    }

    /// <summary>A person with no membership at all sees nothing, rather than an empty queue.</summary>
    [Fact]
    public async Task SomeoneOutsideTheTeamCannotEvenReadTheQueue()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);

        // Act
        Func<Task> act = () => queue.ListAsync(printer.Id, Caller.Unscoped(Bob), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<TeamAccessDeniedException>();
    }

    /// <summary>
    /// The queue is the printer's, not the queuer's: anyone with <c>ControlPrinter</c> may cancel
    /// anyone's entry.
    /// </summary>
    [Fact]
    public async Task AMemberWhoMayControlThePrinterMayCancelSomebodyElsesJob()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await AddMemberAsync(context, printer.TeamId, Bob, [.. CapabilityPresets.Operator]);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint job = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                   TestContext.Current.CancellationToken)).Queued;

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, job.PrintUuid, TestCallers.Scoped(Bob, Capability.ControlPrinter),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.Removed);
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// <c>Print</c> withdraws your own work. Somebody who may put work on a printer may take it off
    /// again without also being trusted to touch the machine.
    /// </summary>
    [Fact]
    public async Task SomebodyWhoMayOnlyPrintMayCancelTheirOwnEntry()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await AddUserAsync(context, Bob, "bob@example.com");
        await AddMemberAsync(context, printer.TeamId, Bob, Capability.ViewQueue, Capability.Print);
        PrintQueueService queue = NewQueue(context);
        await UploadForAsync(context, Bob, "one.gcode");

        QueuedPrint job = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Bob), "one.gcode",
                                                   TestContext.Current.CancellationToken)).Queued;

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, job.PrintUuid, TestCallers.Scoped(Bob, Capability.Print),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.Removed);
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// <b>The refusal that gives <c>Print</c> its shape.</b> Withdrawing somebody else's work is
    /// <c>ControlPrinter</c>, so a contributor cannot cancel a print they did not queue - and the
    /// entry is still there afterwards, which is the half that a throw alone would not prove.
    /// </summary>
    [Fact]
    public async Task SomebodyWhoMayOnlyPrintMayNotCancelSomebodyElsesEntry()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await AddMemberAsync(context, printer.TeamId, Bob, Capability.ViewQueue, Capability.Print);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint job = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                   TestContext.Current.CancellationToken)).Queued;

        // Act
        Func<Task> act = () => queue.CancelAsync(printer.Id, job.PrintUuid, Caller.Unscoped(Bob), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<TeamAccessDeniedException>();
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task CancellingAJobThatIsNotThereIsNotFoundRatherThanAThrow()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, Guid.NewGuid(), TestCallers.Scoped(Alice, Capability.Print),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.NotFound);
    }

    /// <summary>
    /// Withdrawing an entry whose <c>START_PRINT</c> is still unanswered asks for its print to be
    /// stopped: the open row is marked with who withdrew it and the credential they did it with, which
    /// is what the queue's loop sends the stop as.
    /// </summary>
    /// <remarks>
    /// <b>The marking is the whole of it here</b> - nothing is sent, because a printer still deciding
    /// has nothing to stop. Without the mark the print starts with nobody having asked for it, and its
    /// owner learns that the cancel did nothing only by watching it print.
    /// </remarks>
    [Fact]
    public async Task WithdrawingAnEntryWhoseStartIsUnansweredAsksForItToBeStopped()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint entry = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        PrintJob starting = await AddCommandedAsync(context, entry, PrintState.Unconfirmed, ended: false);
        Caller withdrawer = TestCallers.Scoped(Alice, Capability.Print);

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, entry.PrintUuid, withdrawer,
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.StopRequested);
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        context.ChangeTracker.Clear();
        PrintJob marked = await context.PrintJobs.SingleAsync(row => row.Id == starting.Id, TestContext.Current.CancellationToken);
        marked.WithdrawnByUserId.Should().Be(Alice);
        marked.WithdrawnByScope.Should().Be(withdrawer.ScopeToRecord, "the stop goes out with no more than the withdrawal had");
        marked.StoppedByUserId.Should().BeNull("nothing has been stopped - only asked for");
    }

    /// <summary>
    /// Somebody else's entry, withdrawn by an operator: the stop is the operator's to send, and is
    /// recorded as theirs.
    /// </summary>
    [Fact]
    public async Task AnOperatorWithdrawingSomebodyElsesStartingEntryIsTheOneTheStopIsSentAs()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await AddMemberAsync(context, printer.TeamId, Bob, [.. CapabilityPresets.Operator]);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint entry = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        PrintJob starting = await AddCommandedAsync(context, entry, PrintState.Starting, ended: false);

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, entry.PrintUuid,
                                                              TestCallers.Scoped(Bob, Capability.ControlPrinter),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.StopRequested);

        context.ChangeTracker.Clear();
        PrintJob marked = await context.PrintJobs.SingleAsync(row => row.Id == starting.Id, TestContext.Current.CancellationToken);
        marked.WithdrawnByUserId.Should().Be(Bob);
        marked.WithdrawnByScope.Should().Be(TestCallers.Scoped(Bob, Capability.ControlPrinter).ScopeToRecord);
    }

    /// <summary>
    /// A closed row under the same handle - a refused attempt, a full-drive hold - is history, not a
    /// print being started, and withdrawing the entry beside it leaves it alone.
    /// </summary>
    [Fact]
    public async Task WithdrawingAnEntryLeavesItsClosedRowsAlone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint entry = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        PrintJob held = await AddCommandedAsync(context, entry, PrintState.Failed, ended: true);

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(printer.Id, entry.PrintUuid, Caller.Unscoped(Alice),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.Removed);

        context.ChangeTracker.Clear();
        PrintJob untouched = await context.PrintJobs.SingleAsync(row => row.Id == held.Id, TestContext.Current.CancellationToken);
        untouched.WithdrawnByUserId.Should().BeNull();
        untouched.WithdrawnByScope.Should().BeNull();
    }

    /// <summary>
    /// An entry is found only in the queue of the printer it was named through. The caller may
    /// control both printers, so this is not an access rule: a move addressed to one printer must not
    /// reorder another's queue.
    /// </summary>
    [Fact]
    public async Task MovingAnEntryThroughAnotherPrintersQueueFindsNothing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);

        Printer other = new() { Uuid = Guid.NewGuid(), TeamId = printer.TeamId };
        context.Printers.Add(other);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode");

        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        QueuedPrint second = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode",
                                                      TestContext.Current.CancellationToken)).Queued;

        // Act
        bool moved = await queue.MoveAsync(other.Id, second.PrintUuid, TestCallers.Scoped(Alice, Capability.ControlPrinter), 0,
                                           TestContext.Current.CancellationToken);

        // Assert
        moved.Should().BeFalse();

        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("one.gcode", "two.gcode");
    }

    /// <summary>
    /// The cancelling half of the rule above, and the one that loses work: the entry is still there
    /// afterwards.
    /// </summary>
    [Fact]
    public async Task CancellingAnEntryThroughAnotherPrintersQueueFindsNothing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);

        Printer other = new() { Uuid = Guid.NewGuid(), TeamId = printer.TeamId };
        context.Printers.Add(other);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint job = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                   TestContext.Current.CancellationToken)).Queued;

        // Act
        QueueCancellation cancelled = await queue.CancelAsync(other.Id, job.PrintUuid, TestCallers.Scoped(Alice, Capability.Print),
                                                              TestContext.Current.CancellationToken);

        // Assert
        cancelled.Should().Be(QueueCancellation.NotFound);
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>
    /// Reordering is <c>ControlPrinter</c>, whoever's entry it is: a key that may only print is refused
    /// by the key, and the queue keeps its order.
    /// </summary>
    [Fact]
    public async Task AKeyThatMayOnlyPrintCannotMoveAnEntry()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode");

        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        QueuedPrint second = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode",
                                                      TestContext.Current.CancellationToken)).Queued;

        // Act - the entry is Alice's own, and still the key may not move it
        Func<Task> move = () => queue.MoveAsync(printer.Id, second.PrintUuid, TestCallers.Scoped(Alice, Capability.Print), 0,
                                                TestContext.Current.CancellationToken);

        // Assert
        (await move.Should().ThrowAsync<CredentialScopeDeniedException>()).Which.Missing.Should().Be(Capability.ControlPrinter);

        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("one.gcode", "two.gcode");
    }

    /// <summary>The team half of the same rule: a member who may only print is refused by the team.</summary>
    [Fact]
    public async Task AMemberWhoMayOnlyPrintCannotMoveAnEntry()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Contributor);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode", "two.gcode");

        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        QueuedPrint second = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "two.gcode",
                                                      TestContext.Current.CancellationToken)).Queued;

        // Act
        Func<Task> move = () => queue.MoveAsync(printer.Id, second.PrintUuid, Caller.Unscoped(Alice), 0,
                                                TestContext.Current.CancellationToken);

        // Assert
        await move.Should().ThrowAsync<TeamAccessDeniedException>();
    }

    /// <summary>
    /// A caller who may not reorder this queue gets one answer whether the handle names an entry or
    /// not, so a refusal cannot be told from <see langword="false"/> to learn which handles are live.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MovingIsRefusedAlikeForALiveAndADeadHandle(bool live)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Contributor);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "one.gcode");

        QueuedPrint entry = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        Guid handle = live ? entry.PrintUuid : Guid.NewGuid();

        // Act
        Func<Task> move = () => queue.MoveAsync(printer.Id, handle, Caller.Unscoped(Alice), 0, TestContext.Current.CancellationToken);

        // Assert
        await move.Should().ThrowAsync<TeamAccessDeniedException>();
    }

    /// <summary>
    /// The cancelling half: somebody who may withdraw nothing on this printer - a viewer by the team,
    /// or a key naming neither <c>Print</c> nor <c>ControlPrinter</c> - is refused the same way for a
    /// live handle and a dead one, each by the half that refuses.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CancellingIsRefusedAlikeForALiveAndADeadHandle(bool live, bool refusedByTheKey)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, refusedByTheKey ? CapabilityPresets.Operator : CapabilityPresets.Viewer);
        await AddMemberAsync(context, printer.TeamId, Bob, [.. CapabilityPresets.Operator]);
        PrintQueueService queue = NewQueue(context);
        await UploadForAsync(context, Bob, "one.gcode");

        QueuedPrint entry = (await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Bob), "one.gcode",
                                                     TestContext.Current.CancellationToken)).Queued;
        Guid handle = live ? entry.PrintUuid : Guid.NewGuid();
        Caller caller = refusedByTheKey ? TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue) : Caller.Unscoped(Alice);

        // Act
        Func<Task> cancel = () => queue.CancelAsync(printer.Id, handle, caller, TestContext.Current.CancellationToken);

        // Assert
        if (refusedByTheKey)
        {
            (await cancel.Should().ThrowAsync<CredentialScopeDeniedException>()).Which.Missing.Should().Be(Capability.Print);
        }
        else
        {
            await cancel.Should().ThrowAsync<TeamAccessDeniedException>();
        }

        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>
    /// A reprint is queued again from the history row, by a key holding exactly what it needs: seeing
    /// the history, and printing.
    /// </summary>
    [Fact]
    public async Task AReprintQueuesTheFileThatPrintedAgain()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Manager);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "benchy.gcode");
        PrintJob printed = await AddPrintedAsync(context, printer.Id, Alice, "benchy.gcode");

        // Act
        EnqueueOutcome? outcome = await queue.ReprintAsync(printer.Id, printed.PrintUuid,
                                                           TestCallers.Scoped(Alice, Capability.ViewHistory, Capability.Print),
                                                           acceptChanged: false, TestContext.Current.CancellationToken);

        // Assert
        outcome.Should().NotBeNull();
        outcome!.Queued.PrintUuid.Should().NotBe(printed.PrintUuid, "a reprint is a new entry with a handle of its own");

        IReadOnlyList<QueuedPrint> jobs = await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        jobs.Select(job => job.File!.Name).Should().Equal("benchy.gcode");
    }

    /// <summary>A handle this printer has no print under answers null, not a refusal.</summary>
    [Fact]
    public async Task AReprintOfAHandleThePrinterNeverPrintedIsNull()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Manager);
        PrintQueueService queue = NewQueue(context);

        // Act
        EnqueueOutcome? outcome = await queue.ReprintAsync(printer.Id, Guid.NewGuid(),
                                                           TestCallers.Scoped(Alice, Capability.ViewHistory, Capability.Print),
                                                           acceptChanged: false, TestContext.Current.CancellationToken);

        // Assert
        outcome.Should().BeNull();
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// Finding the print is reading the history, so a key without <c>ViewHistory</c> is refused
    /// naming it.
    /// </summary>
    [Fact]
    public async Task AReprintFromAKeyThatCannotSeeTheHistoryIsRefusedNamingIt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Manager);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "benchy.gcode");
        PrintJob printed = await AddPrintedAsync(context, printer.Id, Alice, "benchy.gcode");

        // Act
        Func<Task> reprint = () => queue.ReprintAsync(printer.Id, printed.PrintUuid, TestCallers.Scoped(Alice, Capability.Print),
                                                      acceptChanged: false, TestContext.Current.CancellationToken);

        // Assert
        (await reprint.Should().ThrowAsync<CredentialScopeDeniedException>()).Which.Missing.Should().Be(Capability.ViewHistory);
        (await context.QueuedPrints.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// A key that cannot print is told that, before anything about the print itself: not that it is
    /// somebody else's, and not that the file has changed since. Those answers are about the job, and
    /// a replacement key is what this caller needs to hear about.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReprintFromAKeyThatCannotPrintIsToldThatFirst(bool somebodyElses)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Manager);
        await AddMemberAsync(context, printer.TeamId, Bob, [.. CapabilityPresets.Operator]);
        PrintQueueService queue = NewQueue(context);
        await UploadAsync(context, "benchy.gcode");

        // Alice's own print of a file whose bytes have changed since, or Bob's print of that name.
        PrintJob printed = await AddPrintedAsync(context, printer.Id, somebodyElses ? Bob : Alice, "benchy.gcode",
                                                 digest: "not-what-is-on-disk-now");

        // Act
        Func<Task> reprint = () => queue.ReprintAsync(printer.Id, printed.PrintUuid, TestCallers.Scoped(Alice, Capability.ViewHistory),
                                                      acceptChanged: false, TestContext.Current.CancellationToken);

        // Assert
        (await reprint.Should().ThrowAsync<CredentialScopeDeniedException>()).Which.Missing.Should().Be(Capability.Print);
    }

    /// <summary>A finished print in the printer's history, as the queue loop leaves one.</summary>
    private static async Task<PrintJob> AddPrintedAsync(HomespoolDbContext context,
                                                        int printerId,
                                                        long queuedBy,
                                                        string fileName,
                                                        string? digest = null)
    {
        PrintJob job = new()
        {
            PrintUuid = Guid.NewGuid(),
            PrinterId = printerId,
            FileName = fileName,
            Digest = digest,
            QueuedByUserId = queuedBy,
            StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
            EndedAt = DateTimeOffset.UtcNow.AddHours(-1),
        };

        context.PrintJobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return job;
    }

    /// <summary>A row the queue loop opened for <paramref name="entry"/>, in <paramref name="state"/>.</summary>
    private static async Task<PrintJob> AddCommandedAsync(HomespoolDbContext context,
                                                          QueuedPrint entry,
                                                          PrintState state,
                                                          bool ended)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        PrintJob job = new()
        {
            PrintUuid = entry.PrintUuid,
            PrinterId = entry.PrinterId,
            FileName = "one.gcode",
            QueuedByUserId = entry.QueuedByUserId,
            QueuedByScope = entry.QueuedByScope,
            StartedAt = now,
            CommandedAt = now,
            EndedAt = ended ? now : null,
            State = state,
        };

        context.PrintJobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return job;
    }

    /// <summary>A second account, needed before that person can own a file.</summary>
    private static async Task AddUserAsync(HomespoolDbContext context, long userId, string email)
    {
        context.Users.Add(new HSUser(email)
        {
            Id = userId,
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            NormalizedUserName = email.ToUpperInvariant(),
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task AddMemberAsync(HomespoolDbContext context,
                                             int teamId,
                                             long userId,
                                             params Capability[] capabilities)
    {
        TestAccounts.Add(context, userId);
        context.TeamMembers.Add(TestMemberships.With(teamId, userId, capabilities));

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Queueing a file the printer should not print warns, and still queues it.
    /// </summary>
    /// <remarks>
    /// <b>The point of warning rather than refusing</b>: the entry exists, the person is told at the
    /// moment they pressed Queue, and the loop is what declines to start the job while the
    /// disagreement stands. Refusing would lose the self-clearing property - fit the right nozzle and
    /// the held entry simply runs. The one disagreement nothing can clear is the model, and that one
    /// refuses; see the case below.
    /// </remarks>
    [Fact]
    public async Task QueueingAFileThePrinterShouldNotPrintWarnsAndStillQueuesIt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "abrasive.gcode");

        printer.Model = "1.3.5";
        context.PrinterTools.Add(new PrinterTool
        {
            PrinterId = printer.Id,
            ToolNumber = 1,
            NozzleDiameter = 0.4f,
            Hardened = false,
            HighFlow = false,
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrintQueueService queue = NewQueue(context);

        // The file's own account of itself, as the reader would have written it at upload. Sliced for
        // the same machine, so what is left is the three findings a person can go and answer.
        HSFile file = await context.Files.SingleAsync(row => row.Name == "abrasive.gcode",
                                                      TestContext.Current.CancellationToken);
        file.MetadataState = PrintFileMetadataState.Read;
        file.PrinterModel = "MK3.5";
        file.NozzleDiameter = 0.6f;
        file.RequiresHardenedNozzle = true;
        file.RequiresHighFlowNozzle = true;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        EnqueueOutcome outcome = await queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "abrasive.gcode",
                                                          TestContext.Current.CancellationToken);

        // Assert
        outcome.Findings.Should().Contain(PrintCompatibilityFinding.AbrasiveFilamentNeedsHardenedNozzle)
               .And.Contain(PrintCompatibilityFinding.NozzleDiameterMismatch)
               .And.Contain(PrintCompatibilityFinding.HighFlowNozzleRequired);

        outcome.Severity.Should().Be(PrintCompatibilitySeverity.Hold);
        outcome.Warnings.Should().HaveCount(outcome.Findings.Count, "every finding is said out loud");

        (await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken))
            .Should().ContainSingle("the entry is created regardless - the loop is what declines to start it");
    }

    /// <summary>
    /// A CORE One file aimed at a bed slinger is refused outright, and leaves no entry behind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The printer is seeded as it actually reports itself</b> - <c>1.3.5</c>, not <c>MK3.5</c>.
    /// <c>INFO</c> carries the version triple, and a suite written in designations compares two
    /// strings no printer ever sends - green whether or not the check works on a real machine.
    /// </para>
    /// <para>
    /// <b>Refused rather than held, because nothing clears it.</b> A soft nozzle can be swapped; a
    /// bed slinger cannot be swapped for a CoreXY, so an entry queued against this one would wait for
    /// an event that cannot happen while the queue behind it waited too.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task QueueingAFileSlicedForAFasterMachineIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "corexy.bgcode");

        printer.Model = "1.3.5";

        HSFile file = await context.Files.SingleAsync(row => row.Name == "corexy.bgcode",
                                                      TestContext.Current.CancellationToken);
        file.MetadataState = PrintFileMetadataState.Read;
        file.PrinterModel = "COREONE";
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrintQueueService queue = NewQueue(context);

        // Act
        Func<Task> queueing = () => queue.EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print), "corexy.bgcode",
                                                       TestContext.Current.CancellationToken);

        // Assert
        IncompatiblePrinterModelException refusal =
            (await queueing.Should().ThrowAsync<IncompatiblePrinterModelException>()).Which;

        refusal.FileModel.Should().Be("COREONE");
        refusal.PrinterModel.Should().Be("MK3.5", "the sentence names the machine, not the triple it reported");

        (await queue.ListAsync(printer.Id, Caller.Unscoped(Alice), TestContext.Current.CancellationToken))
            .Should().BeEmpty("a refused queue leaves nothing to withdraw");
    }

    /// <summary>A file and a printer that agree produce nothing to say.</summary>
    [Fact]
    public async Task QueueingAFileThePrinterCanPrintSaysNothing()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "fine.gcode");

        printer.Model = "1.4.1"; // As INFO reports it; MK4S is the name it resolves to.
        context.PrinterTools.Add(new PrinterTool
        {
            PrinterId = printer.Id,
            ToolNumber = 1,
            NozzleDiameter = 0.4f,
            Hardened = true,
            HighFlow = true,
        });

        HSFile file = await context.Files.SingleAsync(row => row.Name == "fine.gcode",
                                                      TestContext.Current.CancellationToken);
        file.MetadataState = PrintFileMetadataState.Read;
        file.PrinterModel = "MK4S";
        file.NozzleDiameter = 0.4f;
        file.RequiresHardenedNozzle = false;
        file.RequiresHighFlowNozzle = false;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        EnqueueOutcome outcome = await NewQueue(context).EnqueueAsync(printer.Id, TestCallers.Scoped(Alice, Capability.Print),
                                                                     "fine.gcode", TestContext.Current.CancellationToken);

        outcome.Findings.Should().BeEmpty();
        outcome.Warnings.Should().BeEmpty();
        outcome.Severity.Should().BeNull();
    }

    /// <summary>
    /// A queue held by a disagreement says why, in words a person reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the half that is easy to leave out.</b> The loop declining to start a job is
    /// invisible: nobody is watching it, and a held queue with no reason on the page is
    /// indistinguishable from one that stopped for no reason - the failure the hold vocabulary was
    /// invented to fix in the first place.
    /// </para>
    /// <para>
    /// It goes through <see cref="PrintHistoryService"/> rather than asserting the finding, because
    /// the finding was never the risk: the wiring between a computed hold and the page that reads a
    /// stored column is.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AQueueHeldByTheWrongNozzleSaysSoOnThePage()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "abrasive.gcode");

        printer.Model = "1.4.1"; // As INFO reports it; MK4S is the name it resolves to.
        context.PrinterTools.Add(new PrinterTool
        {
            PrinterId = printer.Id, ToolNumber = 1, NozzleDiameter = 0.4f, Hardened = false, HighFlow = true,
        });

        HSFile file = await context.Files.SingleAsync(row => row.Name == "abrasive.gcode",
                                                      TestContext.Current.CancellationToken);
        file.MetadataState = PrintFileMetadataState.Read;
        file.PrinterModel = "MK4S";
        file.NozzleDiameter = 0.4f;
        file.RequiresHardenedNozzle = true;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await NewQueue(context).EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "abrasive.gcode",
                                             TestContext.Current.CancellationToken);

        Caller viewing = TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue);
        MessageKey? hold = await NewHistory(context).GetHoldReasonAsync(printer.Id, viewing,
                                                                        TestContext.Current.CancellationToken);

        hold.Should().NotBeNull("a held queue that explains nothing is the failure this exists to prevent");
        hold!.Key.Should().Be("Queue_HoldAbrasiveFilament");
        hold.Arguments.Should().Equal("abrasive.gcode");
    }

    /// <summary>
    /// A queue held on a refused transfer says so on the page, with the printer's own words in it.
    /// </summary>
    /// <remarks>
    /// The words are the point of the hold - a person reads "Failed to create directory" once and
    /// acts - so the test is that they reach the sentence, and that the code stands in when a printer
    /// sent none.
    /// </remarks>
    [Theory]
    [InlineData("Failed to create directory", "Failed to create directory")]
    [InlineData(null, "STORAGE_FAILURE")]
    public async Task AQueueHeldOnARefusedTransferQuotesThePrinter(string? words, string quoted)
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "plus+sign.gcode");
        await NewQueue(context).EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "plus+sign.gcode",
                                             TestContext.Current.CancellationToken);

        HSFile file = await context.Files.SingleAsync(TestContext.Current.CancellationToken);

        context.FilesOnPrinters.Add(new FileOnPrinter
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            HoldReason = PrintHoldReason.TransferRefused,
            BlockedAt = DateTimeOffset.UnixEpoch,
            TransferRefusalCount = RefusalRetries.HoldAfter,
            TransferRefusedAt = DateTimeOffset.UnixEpoch,
            TransferRefusalCode = "STORAGE_FAILURE",
            TransferRefusalReason = words,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        Caller viewing = TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue);
        MessageKey? hold = await NewHistory(context).GetHoldReasonAsync(printer.Id, viewing,
                                                                        TestContext.Current.CancellationToken);

        hold.Should().NotBeNull();
        hold!.Key.Should().Be("Queue_HoldTransferRefused");
        hold.Arguments.Should().Equal("plus+sign.gcode", RefusalRetries.HoldAfter, quoted);
    }

    /// <summary>
    /// A queue held on a refused start says so on the page, with the printer's own words in it.
    /// </summary>
    [Fact]
    public async Task AQueueHeldOnARefusedStartQuotesThePrinter()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "bracket.gcode");
        await NewQueue(context).EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "bracket.gcode",
                                             TestContext.Current.CancellationToken);

        HSFile file = await context.Files.SingleAsync(TestContext.Current.CancellationToken);

        context.FilesOnPrinters.Add(new FileOnPrinter
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            HoldReason = PrintHoldReason.PrintRefused,
            BlockedAt = DateTimeOffset.UnixEpoch,
            StartRefusalCount = RefusalRetries.HoldAfter,
            StartRefusedAt = DateTimeOffset.UnixEpoch,
            StartRefusalReason = "Can't print now",
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        Caller viewing = TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue);
        MessageKey? hold = await NewHistory(context).GetHoldReasonAsync(printer.Id, viewing,
                                                                        TestContext.Current.CancellationToken);

        hold.Should().NotBeNull();
        hold!.Key.Should().Be("Queue_HoldPrintRefused");
        hold.Arguments.Should().Equal("bracket.gcode", RefusalRetries.HoldAfter, "Can't print now");
    }

    /// <summary>Nothing wrong, nothing said - the banner stays off.</summary>
    [Fact]
    public async Task AQueueNothingIsWrongWithSaysNothing()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "fine.gcode");

        printer.Model = "1.4.1"; // As INFO reports it; MK4S is the name it resolves to.
        context.PrinterTools.Add(new PrinterTool
        {
            PrinterId = printer.Id, ToolNumber = 1, NozzleDiameter = 0.4f, Hardened = true, HighFlow = true,
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await NewQueue(context).EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "fine.gcode",
                                             TestContext.Current.CancellationToken);

        (await NewHistory(context).GetHoldReasonAsync(printer.Id,
                                                      TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue),
                                                      TestContext.Current.CancellationToken))
            .Should().BeNull();
    }

    /// <summary>
    /// A hold is told as the snapshot has it: one stored after the reading, one lifted since, and one
    /// replaced by another all say nothing, until a reading that agrees.
    /// </summary>
    /// <remarks>
    /// The page takes the hold's kind and what the queue waits on from the same snapshot, so a sentence
    /// from a newer row would stand beside a page that knows of no hold, or of a different one.
    /// </remarks>
    [Theory]
    [InlineData(null, PrintHoldReason.InsufficientSpace, null)]
    [InlineData(PrintHoldReason.InsufficientSpace, null, null)]
    [InlineData(PrintHoldReason.InsufficientSpace, PrintHoldReason.TransferStopped, null)]
    [InlineData(PrintHoldReason.InsufficientSpace, PrintHoldReason.InsufficientSpace, "Queue_HoldInsufficientSpace")]
    public async Task AHoldIsToldOnlyAsTheSnapshotHasIt(PrintHoldReason? read, PrintHoldReason? stored, string? expected)
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        await UploadAsync(context, "large.gcode");

        HSFile file = await context.Files.SingleAsync(TestContext.Current.CancellationToken);
        context.FilesOnPrinters.Add(new FileOnPrinter
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            HoldReason = stored,
            HoldPrinterFreeBytes = 10,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        QueueSnapshot snapshot = new(Connected: true, PrinterStatus.Ready,
                                     new QueueHead(1, file.Id, file.Name, FileHasArrived: false, PrinterPath: null),
                                     TransferInFlight: false, HoldReason: read);

        MessageKey? hold = await NewHistory(context).GetHoldReasonAsync(
            printer.Id, snapshot, TestCallers.Scoped(Alice, Capability.ViewPrinter, Capability.ViewQueue),
            TestContext.Current.CancellationToken);

        hold?.Key.Should().Be(expected);
        (hold is null).Should().Be(expected is null);
    }

    /// <summary>Holding a snapshot already is no way past the queue's own permission.</summary>
    [Fact]
    public async Task AHoldFromASnapshotIsRefusedToACredentialThatCannotViewTheQueue()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);
        QueueSnapshot snapshot = new(Connected: true, PrinterStatus.Ready, Head: null, TransferInFlight: false);

        Func<Task> ask = () => NewHistory(context).GetHoldReasonAsync(printer.Id, snapshot,
                                                                      TestCallers.Scoped(Alice, Capability.ViewPrinter),
                                                                      TestContext.Current.CancellationToken);

        (await ask.Should().ThrowAsync<CredentialScopeDeniedException>()).Which.Missing.Should().Be(Capability.ViewQueue);
    }

    /// <summary>
    /// The front page's "3 queued", counted per printer in one query.
    /// </summary>
    /// <remarks>
    /// Whose entries they are does not matter, unlike the usage count next door: a queue is shared
    /// per printer, so what the tile reports is the depth of the queue rather than the reader's share
    /// of it.
    /// </remarks>
    [Fact]
    public async Task CountsWhatIsQueuedOnEachPrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer busy = await SeedAsync(context, CapabilityPresets.Operator);

        Printer quiet = new() { Uuid = Guid.NewGuid(), TeamId = busy.TeamId };
        context.Printers.Add(quiet);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await UploadAsync(context, "one.gcode", "two.gcode", "three.gcode");

        PrintQueueService queue = NewQueue(context);
        await queue.EnqueueAsync(busy.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(busy.Id, Caller.Unscoped(Alice), "two.gcode", TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(quiet.Id, Caller.Unscoped(Alice), "three.gcode", TestContext.Current.CancellationToken);

        // Act
        IReadOnlyDictionary<int, int> counts =
            await queue.CountByPrinterAsync([busy.Id, quiet.Id], Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        // Assert
        counts[busy.Id].Should().Be(2);
        counts[quiet.Id].Should().Be(1);
    }

    /// <summary>
    /// A printer outside the granted set contributes nothing, even with entries of its own - the
    /// front page must not leak the shape of a rack through a count.
    /// </summary>
    [Fact]
    public async Task CountsNothingForAPrinterOutsideTheGrantedSet()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer granted = await SeedAsync(context, CapabilityPresets.Operator);

        Printer withheld = new() { Uuid = Guid.NewGuid(), TeamId = granted.TeamId };
        context.Printers.Add(withheld);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await UploadAsync(context, "one.gcode", "two.gcode");

        PrintQueueService queue = NewQueue(context);
        await queue.EnqueueAsync(granted.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);
        await queue.EnqueueAsync(withheld.Id, Caller.Unscoped(Alice), "two.gcode", TestContext.Current.CancellationToken);

        // Act
        IReadOnlyDictionary<int, int> counts =
            await queue.CountByPrinterAsync([granted.Id], Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        // Assert
        counts.Should().ContainSingle();
        counts.ContainsKey(withheld.Id).Should().BeFalse();
    }

    /// <summary>
    /// A printer with an empty queue is absent rather than present with a zero, which is what lets
    /// the page render nothing for it without a second check.
    /// </summary>
    [Fact]
    public async Task LeavesAnEmptyQueueOutOfTheResult()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);

        // Act
        IReadOnlyDictionary<int, int> counts =
            await NewQueue(context).CountByPrinterAsync([printer.Id], Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        // Assert
        counts.Should().BeEmpty();
    }

    /// <summary>
    /// A printer the reader may see but whose queue they may not is left out of the counts, as an
    /// empty queue is: the depth of a queue is the queue's to tell, not the printer's.
    /// </summary>
    [Fact]
    public async Task CountsNothingWhereTheCallerMayNotSeeTheQueue()
    {
        // Arrange - queued by somebody who may, read by Alice who may only see the printer
        await using HomespoolDbContext context = await MigratedContextAsync();
        Printer printer = await SeedAsync(context, CapabilityPresets.Operator);

        await UploadAsync(context, "one.gcode");
        PrintQueueService queue = NewQueue(context);
        await queue.EnqueueAsync(printer.Id, Caller.Unscoped(Alice), "one.gcode", TestContext.Current.CancellationToken);

        TeamMember membership = await context.TeamMembers.SingleAsync(TestContext.Current.CancellationToken);
        membership.Capabilities = TestMemberships.Literal([Capability.ViewPrinter]);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IReadOnlyDictionary<int, int> counts =
            await NewQueue(context).CountByPrinterAsync([printer.Id], Caller.Unscoped(Alice), TestContext.Current.CancellationToken);

        // Assert
        counts.Should().BeEmpty();
    }

    /// <summary>A user, a team they belong to, and a printer that team owns.</summary>
    private async Task<Printer> SeedAsync(HomespoolDbContext context, IReadOnlyList<Capability> capabilities)
    {
        HSUser user = new("alice@example.com")
        {
            Id = Alice,
            Email = "alice@example.com",
            NormalizedEmail = "ALICE@EXAMPLE.COM",
            NormalizedUserName = "ALICE@EXAMPLE.COM",
        };

        context.Users.Add(user);

        Team team = new() { Name = "team" };
        context.Teams.Add(team);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await AddMemberAsync(context, team.Id, Alice, [.. capabilities]);

        Printer printer = new() { Uuid = Guid.NewGuid(), TeamId = team.Id };
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return printer;
    }

    /// <summary>Puts real files on disk for Alice, so the catalog has something to resolve.</summary>
    private async Task UploadAsync(HomespoolDbContext context, params string[] names)
    {
        await UploadForAsync(context, Alice, names);
    }

    /// <summary>The store is keyed by user, so a second person queueing needs a file of their own.</summary>
    private async Task UploadForAsync(HomespoolDbContext context, long userId, params string[] names)
    {
        PrintFileCatalog catalog = NewCatalog(context);

        foreach (string name in names)
        {
            await catalog.SaveAsync(Caller.Unscoped(userId), name, new MemoryStream([1, 2, 3]), overwrite: false,
                                    TestContext.Current.CancellationToken);
        }
    }

    private PrintFileCatalog NewCatalog(HomespoolDbContext context)
    {
        UserFileStore store = new(TestOptions.Monitor(new PrintFileStorageOptions { Directory = _root }),
                                  new HostEnvironmentAccessor(_root),
                                  TimeProvider.System,
                                  NullLogger<UserFileStore>.Instance);

        store.Confirm();

        return new PrintFileCatalog(store, context, NullLogger<PrintFileCatalog>.Instance);
    }

    private PrintHistoryService NewHistory(HomespoolDbContext context)
    {
        return new PrintHistoryService(context,
                                       new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                       new QueueSnapshotReader(context, TestTelemetryContext.For(context),
                                                               new PrinterConnectionRegistry(TimeProvider.System, NullLogger<PrinterConnectionRegistry>.Instance),
                                                               TimeProvider.System,
                                                               new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                                               Substitute.For<ITransferOffers>(), Substitute.For<IFirmwareInstallations>()),
                                       new UserNameLookup(context));
    }

    private PrintQueueService NewQueue(HomespoolDbContext context)
    {
        return new(context, new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), NewCatalog(context), TimeProvider.System, _signal, NewHistory(context),
                   new TeamCapabilityLookup(context));
    }

    private HomespoolDbContext NewContext()
    {
        DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                       .UseSqlite($"Data Source={_databasePath}")
                                                       .Options;

        return new HomespoolDbContext(options);
    }

    private async Task<HomespoolDbContext> MigratedContextAsync()
    {
        HomespoolDbContext context = NewContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        return context;
    }
}
