using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using NSubstitute;

using Homespool.Data;
using Homespool.Host.Authorisation;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Commands;
using Homespool.Host.Telemetry;
using Homespool.Model;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterPlateReader"/>'s fetch, which <see cref="PlateWatch"/> requests and nothing waits
/// on, and the read a page makes of it.
/// </summary>
/// <remarks>
/// <b>The database is never created.</b> The fetch asks on Homespool's own account, so it has no
/// permission to look up; a lookup made anyway would fail on the missing tables and fail the fetch.
/// </remarks>
public sealed class PrinterPlateReaderTests : IDisposable
{
    private const int PrinterId = 1;

    private const string ObjectsInfo =
        """{"objects":[{"name":"Lid","polygon":[[20,20],[60,20],[60,60],[20,60]]},{"name":"Hinge","polygon":[[80,20],[120,20],[120,60],[80,60]]}]}""";

    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"plate-reader-{Guid.NewGuid():N}.sqlite");

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch.AddYears(56));
    private readonly PrinterConnectionRegistry _registry = new(TimeProvider.System, NullLogger<PrinterConnectionRegistry>.Instance);

    // Questions the answering printer has been asked.
    private int _asked;

    // What the answering printer says of the file. One reference, swapped whole, because the fetch reads
    // it on another thread.
    private volatile FileAnswer _file = new(JsonSerializer.Serialize(new { objects_info = ObjectsInfo }), TransferId: null);

    // What becomes of the question about the file. Read on the fetch's thread too.
    private volatile CommandSendOutcome _fileOutcome = CommandSendOutcome.Completed;

    public void Dispose()
    {
        foreach (string path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// A request reads the plate from the printer on nobody's authority, and a read then returns it -
    /// for a printer no account here is a member of.
    /// </summary>
    [Fact]
    public async Task ARequestReadsThePlateWithNobodysPermission()
    {
        // Arrange
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        // Act
        reader.Request(PrinterId, jobId: 7);
        PlateReading reading = await ReadSettledAsync(reader, jobId: 7);

        // Assert
        reading.Layout!.Objects.Should().HaveCount(2);
        reading.Layout.Objects[1].Name.Should().Be("Hinge");
        Volatile.Read(ref _asked).Should().Be(2, "one SEND_JOB_INFO and one SEND_FILE_INFO");
    }

    /// <summary>
    /// <b>A read never reaches the printer</b> - it is what a page's <c>GET</c> makes, and with nothing
    /// requested it reports the plate as not read yet.
    /// </summary>
    [Fact]
    public async Task AReadNeverAsksThePrinter()
    {
        // Arrange
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        // Act
        PlateReading reading = reader.Read(PrinterId, jobId: 7);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        // Assert
        reading.Settled.Should().BeFalse();
        Volatile.Read(ref _asked).Should().Be(0);
    }

    /// <summary>
    /// A request waits out the delay before asking, so the queue's own questions at the start of a print
    /// are not refused for the plate's.
    /// </summary>
    [Fact]
    public async Task ARequestWaitsOutTheDelayBeforeAsking()
    {
        // Arrange
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.FromSeconds(10));

        reader.Request(PrinterId, jobId: 7);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        int beforeTheDelay = Volatile.Read(ref _asked);

        // Act
        _clock.Advance(TimeSpan.FromSeconds(10));

        // Assert
        beforeTheDelay.Should().Be(0);
        await WaitUntilAsync(() => Volatile.Read(ref _asked) == 2);
    }

    /// <summary>
    /// Requests for a job already read ask nothing more - the watch requests on every telemetry report.
    /// </summary>
    [Fact]
    public async Task RepeatedRequestsForOneJobAskOnce()
    {
        // Arrange
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        reader.Request(PrinterId, jobId: 7);
        _ = await ReadSettledAsync(reader, jobId: 7);

        // Act
        for (int i = 0; i < 5; i++)
        {
            reader.Request(PrinterId, jobId: 7);
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);

        // Assert
        Volatile.Read(ref _asked).Should().Be(2);
    }

    /// <summary>
    /// A question the printer takes and never finishes gives up at the response timeout, and the
    /// fetch is asked again on a later request rather than left cached for the job for good.
    /// </summary>
    /// <remarks>
    /// The case: a Python-SDK printer accepts <c>SEND_JOB_INFO</c> and its telemetry goes on naming it,
    /// so nothing ends the command - a stuck PrusaLink handler. The fetch's own bound ends as a
    /// cancellation rather than a fault, which is why the retry has to treat the two alike.
    /// </remarks>
    [Fact]
    public async Task AQuestionThePrinterNeverFinishesGivesUpAndIsAskedAgain()
    {
        // Arrange
        int asked = 0;
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        actor.SendCommandAsync(default!, TestContext.Current.CancellationToken)
             .ReturnsForAnyArgs(call =>
             {
                 Interlocked.Increment(ref asked);

                 return Never(call.ArgAt<CancellationToken>(1));
             });
        _registry.Register(PrinterId, actor, overPlaintext: false);

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        reader.Request(PrinterId, jobId: 7);
        await WaitUntilAsync(() => Volatile.Read(ref asked) == 1);

        // Act
        _clock.Advance(PrinterPlateReader.RetryAfter + TimeSpan.FromSeconds(1));

        // Assert - requested as telemetry does, over and over: a request made while the first question
        // is still being given up on does nothing, and only one made after it asks again.
        await WaitUntilAsync(() =>
        {
            reader.Request(PrinterId, jobId: 7);

            return Volatile.Read(ref asked) == 2;
        });

        reader.Read(PrinterId, jobId: 7).Settled.Should().BeFalse("the printer has answered neither question");
    }

    /// <summary>
    /// <b>A print that starts before its file has finished arriving gets its plate once it has.</b> The
    /// printer leaves the slicer's headers out of its answer until then, and that is not a file without
    /// a layout.
    /// </summary>
    /// <remarks>
    /// Replays a Core One+ on 9.2.0 printing a 7 MB <c>.bgcode</c>: started 7 s into the transfer, asked
    /// 9 s before it ended, and shown as undescribed for the rest of the print. The answers are the
    /// printer's own, down to <c>read_only</c> staying true after the transfer has ended.
    /// </remarks>
    [Fact]
    public async Task AFileStillArrivingIsAskedAboutAgainOnceItHas()
    {
        // Arrange
        AnswerWithFile(objectsInfo: null, transferId: 687321792);
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);
        PlateWatch watch = new(reader);
        LiveStateSnapshot printing = new(PrinterStatus.Printing, null, null, 865, CancellableObjectCount: 2);

        watch.Observed(PrinterId, printing, printing, _clock.GetUtcNow());
        await WaitUntilAsync(() => Volatile.Read(ref _asked) == 2);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        PlateReading whileArriving = reader.Read(PrinterId, jobId: 865);

        // Act
        AnswerWithFile(ObjectsInfo, transferId: null);
        watch.Observed(PrinterId, printing, printing, _clock.GetUtcNow());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        int askedBeforeTheRetry = Volatile.Read(ref _asked);

        _clock.Advance(PrinterPlateReader.RetryAfter);
        watch.Observed(PrinterId, printing, printing, _clock.GetUtcNow());

        // Assert
        whileArriving.Settled.Should().BeFalse("the page would say the file does not describe its objects");
        askedBeforeTheRetry.Should().Be(2, "telemetry reports every second or so, and must not ask that often");
        (await ReadSettledAsync(reader, jobId: 865)).Layout!.Objects.Should().HaveCount(2);
    }

    /// <summary>
    /// A file that has arrived and carries no layout is settled, though the printer still calls it read
    /// only - asking again would repeat a large answer for the length of the print.
    /// </summary>
    /// <remarks>
    /// The second case is a file that was on the drive already, printed while another is transferred: it
    /// is not read only, so the transfer is not its own.
    /// </remarks>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 687321792u)]
    public async Task AWholeFileWithNoLayoutIsNotAskedAboutAgain(bool readOnly, uint? transferId)
    {
        // Arrange
        AnswerWithFile(objectsInfo: null, transferId, readOnly);
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        reader.Request(PrinterId, jobId: 7);
        PlateReading reading = await ReadSettledAsync(reader, jobId: 7);

        // Act
        _clock.Advance(PrinterPlateReader.RetryAfter);
        reader.Request(PrinterId, jobId: 7);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        // Assert
        reading.Layout.Should().BeNull();
        Volatile.Read(ref _asked).Should().Be(2);
    }

    /// <summary>
    /// A layout the printer did send is used even while it names a transfer - the headers are only there
    /// once the file is whole, so the transfer is another file's.
    /// </summary>
    [Fact]
    public async Task ALayoutSentDuringATransferIsUsed()
    {
        // Arrange
        AnswerWithFile(ObjectsInfo, transferId: 687321792);
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        // Act
        reader.Request(PrinterId, jobId: 7);

        // Assert
        (await ReadSettledAsync(reader, jobId: 7)).Layout!.Objects.Should().HaveCount(2);
    }

    /// <summary>
    /// A plate whose question costs the printer its connection every time is given up on for that print,
    /// and the next print's is asked for as if nothing had happened - a connection lost over it included.
    /// </summary>
    /// <remarks>
    /// Firmware can answer <c>SEND_FILE_INFO</c> with something that is not JSON, and does so every time
    /// for the file it happens to. The socket is closed on it, so without a bound the printer would go on
    /// dropping off for as long as the print runs.
    /// </remarks>
    [Fact]
    public async Task APlateThatKeepsCostingTheConnectionIsGivenUpOnForThatPrint()
    {
        // Arrange
        _fileOutcome = CommandSendOutcome.ConnectionLost;
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        for (int attempt = 1; attempt <= PrinterPlateReader.GiveUpAfter; attempt++)
        {
            reader.Read(PrinterId, jobId: 7).Settled.Should().BeFalse("it has been asked for {0} times", attempt - 1);
            await RequestUntilAskedAsync(reader, jobId: 7, times: 2 * attempt);
        }

        // Act
        PlateReading givenUp = await ReadSettledAsync(reader, jobId: 7);

        _clock.Advance(PrinterPlateReader.RetryAfter);
        reader.Request(PrinterId, jobId: 7);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        int askedForTheFirst = Volatile.Read(ref _asked);

        await RequestUntilAskedAsync(reader, jobId: 8, times: askedForTheFirst + 2);
        _fileOutcome = CommandSendOutcome.Completed;
        await RequestUntilAskedAsync(reader, jobId: 8, times: askedForTheFirst + 4);

        // Assert
        givenUp.Layout.Should().BeNull();
        askedForTheFirst.Should().Be(2 * PrinterPlateReader.GiveUpAfter);
        (await ReadSettledAsync(reader, jobId: 8)).Layout!.Objects.Should().HaveCount(2);
    }

    /// <summary>
    /// A connection lost short of the bound is an ordinary failure: the plate is still asked for, and used.
    /// </summary>
    [Fact]
    public async Task APlateReadAfterAFewLostConnectionsIsUsed()
    {
        // Arrange
        _fileOutcome = CommandSendOutcome.ConnectionLost;
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        for (int attempt = 1; attempt < PrinterPlateReader.GiveUpAfter; attempt++)
        {
            await RequestUntilAskedAsync(reader, jobId: 7, times: 2 * attempt);
        }

        // Act
        _fileOutcome = CommandSendOutcome.Completed;
        await RequestUntilAskedAsync(reader, jobId: 7, times: 2 * PrinterPlateReader.GiveUpAfter);

        // Assert
        (await ReadSettledAsync(reader, jobId: 7)).Layout!.Objects.Should().HaveCount(2);
    }

    /// <summary>
    /// A failure of another kind between lost connections neither counts nor starts the count over: a
    /// printer that is dropping off is often found offline in between.
    /// </summary>
    [Fact]
    public async Task AFailureBetweenLostConnectionsLeavesTheCountAsItWas()
    {
        // Arrange
        _fileOutcome = CommandSendOutcome.ConnectionLost;
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        await RequestUntilAskedAsync(reader, jobId: 7, times: 2);
        _fileOutcome = CommandSendOutcome.NotConnected;
        await RequestUntilAskedAsync(reader, jobId: 7, times: 4);
        _fileOutcome = CommandSendOutcome.ConnectionLost;

        // Act
        for (int attempt = 2; attempt <= PrinterPlateReader.GiveUpAfter; attempt++)
        {
            reader.Read(PrinterId, jobId: 7).Settled.Should().BeFalse();
            await RequestUntilAskedAsync(reader, jobId: 7, times: 2 * (attempt + 1));
        }

        // Assert
        (await ReadSettledAsync(reader, jobId: 7)).Layout.Should().BeNull();
        Volatile.Read(ref _asked).Should().Be(2 * (PrinterPlateReader.GiveUpAfter + 1));
    }

    /// <summary>
    /// A question that went unanswered without costing the connection is not counted, and goes on being
    /// asked: the printer may be offline for a while, or busy, and nothing is lost by trying.
    /// </summary>
    /// <param name="failure">What became of the question.</param>
    [Theory]
    [InlineData(CommandSendOutcome.NotConnected)]
    [InlineData(CommandSendOutcome.ResponseTimedOut)]
    [InlineData(CommandSendOutcome.AlreadyInFlight)]
    public async Task AFailureThatDidNotCostTheConnectionIsNotCounted(CommandSendOutcome failure)
    {
        // Arrange
        _fileOutcome = failure;
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);

        // Act
        for (int attempt = 1; attempt <= PrinterPlateReader.GiveUpAfter + 1; attempt++)
        {
            await RequestUntilAskedAsync(reader, jobId: 7, times: 2 * attempt);
        }

        // Assert
        reader.Read(PrinterId, jobId: 7).Settled.Should().BeFalse();
    }

    // ---- PlateWatch ----
    [Theory]
    [InlineData(PrinterStatus.Printing, 4, 7, true)]
    [InlineData(PrinterStatus.Paused, 2, 7, true)]
    [InlineData(PrinterStatus.Attention, 4, 7, true)]
    [InlineData(PrinterStatus.Printing, 1, 7, false)]
    [InlineData(PrinterStatus.Printing, null, 7, false)]
    [InlineData(PrinterStatus.Idle, 4, 7, false)]
    [InlineData(PrinterStatus.Finished, 4, 7, false)]
    [InlineData(PrinterStatus.Printing, 4, null, false)]
    public async Task TheWatchRequestsThePlateOnlyWhileThePrintHasOne(PrinterStatus status, int? objects, int? jobId, bool asks)
    {
        // Arrange
        ConnectAnswering();

        await using ServiceProvider services = NewServices();
        PrinterPlateReader reader = NewReader(services, delay: TimeSpan.Zero);
        PlateWatch watch = new(reader);

        LiveStateSnapshot before = new(PrinterStatus.Printing, null, null, jobId);
        LiveStateSnapshot after = new(status, null, null, jobId, CancellableObjectCount: objects);

        // Act
        watch.Observed(PrinterId, before, after, _clock.GetUtcNow());

        // Assert
        if (asks)
        {
            (await ReadSettledAsync(reader, jobId!.Value)).Layout.Should().NotBeNull();
        }
        else
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Volatile.Read(ref _asked).Should().Be(0);
        }
    }

    /// <summary>
    /// Sets the answering printer's <c>FILE_INFO</c>: firmware's own fields, and the slicer's header
    /// only when <paramref name="objectsInfo"/> is given.
    /// </summary>
    private void AnswerWithFile(string? objectsInfo, uint? transferId, bool readOnly = true)
    {
        Dictionary<string, object> file = new()
        {
            ["size"] = 7067238,
            ["m_timestamp"] = 1798090266,
            ["read_only"] = readOnly,
            ["display_name"] = "plate.bgcode",
            ["type"] = "PRINT_FILE",
            ["path"] = "/usb/PLATE.BGC",
        };

        if (objectsInfo is not null)
        {
            file["objects_info"] = objectsInfo;
        }

        _file = new FileAnswer(JsonSerializer.Serialize(file), transferId);
    }

    /// <summary>
    /// Connects a printer that answers the plate's two questions, counting each one asked.
    /// </summary>
    private void ConnectAnswering()
    {
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        actor.SendCommandAsync(default!, TestContext.Current.CancellationToken)
             .ReturnsForAnyArgs(call =>
             {
                 FileAnswer file = _file;
                 CommandSendResult answer = call.Arg<ISendableCommand>() switch
                 {
                     SendJobInfo => Answered(PrinterEventType.JobInfo, """{"state":"PRINTING","path":"/usb/PLATE.BGC"}"""),
                     SendPlateInfo when _fileOutcome is not CommandSendOutcome.Completed => new CommandSendResult(_fileOutcome, null),
                     SendPlateInfo => Answered(PrinterEventType.FileInfo, file.Json, file.TransferId),
                     _ => throw new InvalidOperationException("the plate asks nothing else"),
                 };

                 // Counted once the answer is settled: a test that has seen the count goes on to change
                 // what the next question is told.
                 Interlocked.Increment(ref _asked);

                 return Task.FromResult(answer);
             });
        _registry.Register(PrinterId, actor, overPlaintext: false);
    }

    private static CommandSendResult Answered(PrinterEventType eventType, string json, uint? transferId = null)
    {
        return new CommandSendResult(CommandSendOutcome.Completed,
                                     new CommandOutcome(eventType, null) { TransferId = transferId },
                                     JsonSerializer.Deserialize<JsonElement>(json));
    }

    /// <summary>A send that never ends unless its caller's token is cancelled.</summary>
    private static Task<CommandSendResult> Never(CancellationToken cancellationToken)
    {
        TaskCompletionSource<CommandSendResult> never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        cancellationToken.Register(() => never.TrySetCanceled(cancellationToken));

        return never.Task;
    }

    private static IOptionsMonitor<PrusaConnectOptions> Options(TimeSpan delay)
    {
        IOptionsMonitor<PrusaConnectOptions> options = Substitute.For<IOptionsMonitor<PrusaConnectOptions>>();
        options.CurrentValue.Returns(new PrusaConnectOptions
        {
            CommandResponseTimeoutSeconds = 30,
            PlateReadDelaySeconds = delay.TotalSeconds,
        });

        return options;
    }

    /// <summary>
    /// Requests the plate as telemetry does, past the retry wait, until the printer has been asked
    /// <paramref name="times"/> questions in all.
    /// </summary>
    private async Task RequestUntilAskedAsync(PrinterPlateReader reader, int jobId, int times)
    {
        _clock.Advance(PrinterPlateReader.RetryAfter);

        await WaitUntilAsync(() =>
        {
            reader.Request(PrinterId, jobId);

            return Volatile.Read(ref _asked) >= times;
        });
    }

    private static async Task<PlateReading> ReadSettledAsync(PrinterPlateReader reader, int jobId)
    {
        PlateReading reading = reader.Read(PrinterId, jobId);

        for (int i = 0; i < 500 && !reading.Settled; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            reading = reader.Read(PrinterId, jobId);
        }

        reading.Settled.Should().BeTrue("the fetch should have finished by now");

        return reading;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        condition().Should().BeTrue("the fetch should have reached the printer by now");
    }

    private PrinterPlateReader NewReader(ServiceProvider services, TimeSpan delay)
    {
        return new PrinterPlateReader(services.GetRequiredService<IServiceScopeFactory>(), _clock,
                                      NullLogger<PrinterPlateReader>.Instance, Options(delay));
    }

    private ServiceProvider NewServices()
    {
        ServiceCollection services = new();

        services.AddLogging();
        services.AddDbContext<HomespoolDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<PrinterAccessService>();
        services.AddSingleton(_registry);
        services.AddScoped<PrinterCommandService>();

        return services.BuildServiceProvider();
    }

    /// <summary>The answering printer's <c>FILE_INFO</c> data, and the transfer it names beside it.</summary>
    private sealed record FileAnswer(string Json, uint? TransferId);
}
