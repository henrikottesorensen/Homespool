using System;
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
        await Task.Delay(100, TestContext.Current.CancellationToken);

        PlateReading afterGivingUp = reader.Read(PrinterId, jobId: 7);
        reader.Request(PrinterId, jobId: 7);

        // Assert
        afterGivingUp.Settled.Should().BeFalse();
        await WaitUntilAsync(() => Volatile.Read(ref asked) == 2);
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
    /// Connects a printer that answers the plate's two questions, counting each one asked.
    /// </summary>
    private void ConnectAnswering()
    {
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        actor.SendCommandAsync(default!, TestContext.Current.CancellationToken)
             .ReturnsForAnyArgs(call =>
             {
                 Interlocked.Increment(ref _asked);

                 return Task.FromResult(call.Arg<ISendableCommand>() switch
                 {
                     SendJobInfo => Answered(PrinterEventType.JobInfo, """{"state":"PRINTING","path":"/usb/PLATE.GCO"}"""),
                     SendPlateInfo => Answered(PrinterEventType.FileInfo, JsonSerializer.Serialize(new { objects_info = ObjectsInfo })),
                     _ => throw new InvalidOperationException("the plate asks nothing else"),
                 });
             });
        _registry.Register(PrinterId, actor, overPlaintext: false);
    }

    private static CommandSendResult Answered(PrinterEventType eventType, string json)
    {
        return new CommandSendResult(CommandSendOutcome.Completed,
                                     new CommandOutcome(eventType, null),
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
}
