using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;

using NSubstitute;

using Homespool.Data;
using Homespool.Host.Authorisation;
using Homespool.Host.Exceptions;
using Homespool.Host.Firmware;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Queue;
using Homespool.Host.Services;
using Homespool.Host.Telemetry;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterRemovalService"/> - the ordered teardown behind the remove button, and the
/// two gates in front of it.
/// </summary>
/// <remarks>
/// Real SQLite rather than the in-memory provider, like the other service tests here, and for a
/// reason this suite depends on more than most: <b>the in-memory provider does not enforce foreign
/// keys or run cascades</b>, so the assertions about what a deleted printer takes with it would pass
/// against a provider that had deleted nothing at all.
/// </remarks>
[SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
                 Justification = "TestTelemetryContext.For builds a second context over the same SQLite file the " +
                                 "test already owns and deletes in Dispose. EF opens and closes the connection per " +
                                 "query, so nothing is held between them, and a per-call context is what keeps each " +
                                 "read free of another one's change tracking.")]
public sealed class PrinterRemovalServiceTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-printerremove-{Guid.NewGuid():N}.db");

    private readonly string _offeredPath = Path.Combine(Path.GetTempPath(), $"hs-printerremove-{Guid.NewGuid():N}.gcode");

    private readonly FakeLogger<PrinterConnectionRegistry> _registryLogger = new();

    public void Dispose()
    {
        foreach (string path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm", _offeredPath })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// Everything a printer owns, deleted in one go by the cascades rather than by hand here - except
    /// its cameras, which are unbound and stay, because the cascade would go round the camera rules.
    /// </summary>
    [Fact]
    public async Task RemovingAPrinterTakesItsTelemetryAndEventsAndUnbindsItsCameras()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Workshop");

        context.PrinterLiveStates.Add(new PrinterLiveState { PrinterId = printer.Id });
        context.TelemetrySamples.Add(new TelemetrySample { PrinterId = printer.Id, Timestamp = DateTimeOffset.UtcNow });
        context.PrinterEvents.Add(new PrinterEvent
        {
            PrinterId = printer.Id,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = PrinterEventType.Info,
        });
        Guid cameraUuid = Guid.NewGuid();
        context.Cameras.Add(new Camera
        {
            Uuid = cameraUuid,
            TeamId = membership.TeamId,
            PrinterId = printer.Id,
            Source = "http://camera.invalid/snapshot",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        // A fresh context, so the camera is not tracked and the database's own rule is what runs.
        await using HomespoolDbContext serviceContext = NewContext();
        string? name = await NewService(serviceContext).RemovePrinterAsync(printer.Uuid,
                                                                           TestCallers.Scoped(1, Capability.ManagePrinter),
                                                                           CancellationToken.None);

        // Assert
        name.Should().Be("Workshop");

        await using HomespoolDbContext verification = NewContext();

        verification.Printers.Should().BeEmpty();
        verification.PrinterLiveStates.Should().BeEmpty();
        verification.TelemetrySamples.Should().BeEmpty();
        verification.PrinterEvents.Should().BeEmpty();

        // Not deleted: a Manager without ManageCamera, or a non-administrator with an attached device,
        // could otherwise destroy a camera by removing its printer. Only the binding goes.
        Camera camera = await verification.Cameras.SingleAsync(TestContext.Current.CancellationToken);
        camera.Uuid.Should().Be(cameraUuid);
        camera.PrinterId.Should().BeNull();
        camera.TeamId.Should().Be(membership.TeamId);

        // The team is not a possession of the printer's and stays.
        verification.Teams.Should().ContainSingle();
    }

    /// <summary>
    /// The finding this closes: <c>ManagePrinter</c> alone removed an attached device's camera, which
    /// <c>CameraService.DeleteAsync</c> refuses to anybody who is not an administrator.
    /// </summary>
    [Fact]
    public async Task ManagePrinterAloneCannotDeleteAnAttachedCameraByRemovingItsPrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(
            context, userId: 1, [Capability.ViewPrinter, Capability.ManagePrinter]);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Workshop");

        context.Cameras.Add(new Camera
        {
            Uuid = Guid.NewGuid(),
            TeamId = membership.TeamId,
            PrinterId = printer.Id,
            Source = "ffmpeg:device?video=/dev/video0",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        // A fresh context, so the camera is not tracked and the database's own rule is what runs.
        await using HomespoolDbContext serviceContext = NewContext();
        await NewService(serviceContext).RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                            CancellationToken.None);

        // Assert
        await using HomespoolDbContext verification = NewContext();

        verification.Printers.Should().BeEmpty();
        verification.Cameras.Should().ContainSingle()
                    .Which.PrinterId.Should().BeNull();
    }

    /// <summary>
    /// The writer is told before the row goes, and told the removal is final only after it has gone -
    /// which is the whole reason this service exists rather than a <c>Remove</c> at the call site.
    /// </summary>
    /// <remarks>
    /// A flush commits its batch in one transaction and keeps the buffers when it fails, so a row
    /// still buffered for a deleted printer stops telemetry persisting for <em>every</em> printer.
    /// Asserting the calls is the cheap half; <c>TelemetryWriterTests</c> asserts that acting on them
    /// actually clears the buffers.
    /// </remarks>
    [Fact]
    public async Task RemovingAPrinterEvictsItAndCompletesTheEvictionOnceTheRowIsGone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        bool? rowPresentAtCompletion = null;
        IPrinterEviction eviction = Substitute.For<IPrinterEviction>();
        eviction.CompleteAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            using HomespoolDbContext probe = NewContext();
            rowPresentAtCompletion = probe.Printers.Any(p => p.Id == printer.Id);

            return Task.CompletedTask;
        });

        ITelemetryEviction telemetry = Substitute.For<ITelemetryEviction>();
        telemetry.BeginEvictionAsync(printer.Id, Arg.Any<CancellationToken>()).Returns(eviction);

        // Act
        await NewService(context, telemetry: telemetry)
            .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), CancellationToken.None);

        // Assert
        await telemetry.Received(1).BeginEvictionAsync(printer.Id, Arg.Any<CancellationToken>());
        rowPresentAtCompletion.Should().BeFalse("completing tells the writer the printer is gone for good");
        await eviction.Received(1).DisposeAsync();
    }

    /// <summary>
    /// <b>A delete that fails releases the eviction</b>, so the printer it leaves behind is heard
    /// again when it reconnects - which it will, since its credential went nowhere.
    /// </summary>
    /// <remarks>
    /// Completing instead, or neither, leaves a connected printer whose every message the writer
    /// drops, reading <c>Unknown</c> - and a connected printer reading <c>Unknown</c> refuses the
    /// retry that would have cleared it up.
    /// </remarks>
    [Fact]
    public async Task ADeleteThatFailsReleasesTheEvictionAndKeepsThePrinter()
    {
        // Arrange
        await using (HomespoolDbContext seeding = await MigratedContextAsync())
        {
            TeamMember membership = await AddTeamAsync(seeding, userId: 1, CapabilityPresets.Manager);
            await AddPrinterAsync(seeding, membership.TeamId);
        }

        await using HomespoolDbContext context = NewContext(new RefusingSaves());
        Printer printer = await context.Printers.SingleAsync(TestContext.Current.CancellationToken);

        IPrinterEviction eviction = Substitute.For<IPrinterEviction>();
        ITelemetryEviction telemetry = Substitute.For<ITelemetryEviction>();
        telemetry.BeginEvictionAsync(printer.Id, Arg.Any<CancellationToken>()).Returns(eviction);
        ITransferOffers offers = Substitute.For<ITransferOffers>();

        // Act
        Func<Task> removing = () => NewService(context, telemetry: telemetry, offers: offers)
                                        .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                            CancellationToken.None);

        // Assert
        await removing.Should().ThrowAsync<DbUpdateException>();

        await eviction.Received(1).DisposeAsync();
        await eviction.DidNotReceive().CompleteAsync(Arg.Any<CancellationToken>());

        // The printer stays and will reconnect, so a transfer it was pulling must still be there.
        offers.DidNotReceive().RevokeAll(Arg.Any<int>());

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    /// <summary>
    /// <b>A request abandoned after the socket is closed still finishes the removal.</b> Stopping there
    /// would bounce the printer and leave the person who confirmed it unable to tell what happened.
    /// </summary>
    [Fact]
    public async Task ARequestAbandonedPartWayStillFinishesTheRemoval()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        using CancellationTokenSource request = new();

        IPrinterEviction eviction = Substitute.For<IPrinterEviction>();
        ITelemetryEviction telemetry = Substitute.For<ITelemetryEviction>();
        telemetry.BeginEvictionAsync(printer.Id, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            // The browser goes away while the writer is purging.
            await request.CancelAsync();

            return eviction;
        });

        // Act
        await NewService(context, telemetry: telemetry).RemovePrinterAsync(printer.Uuid,
                                                                           TestCallers.Scoped(1, Capability.ManagePrinter),
                                                                           request.Token);

        // Assert
        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().BeEmpty();

        await eviction.Received(1).CompleteAsync(Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
    }

    /// <summary>A live connection is shut down, so the printer stops writing to a row that is going.</summary>
    [Fact]
    public async Task RemovingAConnectedPrinterClosesItsConnection()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterConnectionRegistry registry = new(TimeProvider.System, _registryLogger);
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        registry.Register(printer.Id, actor, overPlaintext: false);

        await SetLiveStatusAsync(context, printer.Id, PrinterStatus.Idle);

        // Act
        await NewService(context, registry).RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                               CancellationToken.None);

        // Assert
        actor.Received(1).Complete();
    }

    /// <summary>A connected printer that is mid-something refuses, and names the state.</summary>
    [Fact]
    public async Task AConnectedPrinterThatIsPrintingRefuses()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterConnectionRegistry registry = new(TimeProvider.System, _registryLogger);
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        registry.Register(printer.Id, actor, overPlaintext: false);

        await SetLiveStatusAsync(context, printer.Id, PrinterStatus.Printing);

        // Act
        Func<Task> removing = () => NewService(context, registry)
            .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), CancellationToken.None);

        // Assert
        (await removing.Should().ThrowAsync<PrinterBusyException>()).Which.Status.Should().Be(PrinterStatus.Printing);

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    /// <summary>
    /// A connected printer that has not reported since connecting refuses, as unknown: what it said
    /// before is not what it is doing now.
    /// </summary>
    [Fact]
    public async Task AConnectedPrinterNotYetHeardFromRefusesAsUnknown()
    {
        // Arrange - it said Idle, and then connected again
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        await SetLiveStatusAsync(context, printer.Id, PrinterStatus.Idle);

        PrinterConnectionRegistry registry = new(new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1)), _registryLogger);
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        registry.Register(printer.Id, actor, overPlaintext: false);

        // Act
        Func<Task> removing = () => NewService(context, registry)
            .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), CancellationToken.None);

        // Assert
        (await removing.Should().ThrowAsync<PrinterBusyException>()).Which.Status.Should().Be(PrinterStatus.Unknown);
        actor.DidNotReceive().Complete();
    }

    /// <summary>
    /// <b>The same stale <c>Printing</c>, but on a printer nobody can reach, is removed.</b>
    /// </summary>
    /// <remarks>
    /// This is the case the feature is mostly for - a printer that was unplugged, sold or died - and
    /// it is only a separate test because the naive guard gets it exactly backwards. Nothing ever
    /// writes <see cref="PrinterStatus.Offline"/> into <see cref="PrinterLiveState"/>, so a printer
    /// pulled from the wall mid-print reports <c>Printing</c> for ever. Guarding on that value alone
    /// would leave the machine in a skip as the one printer that could never be removed.
    /// </remarks>
    [Fact]
    public async Task ADisconnectedPrinterIsRemovedEvenThoughItsLastKnownStateWasPrinting()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        await SetLiveStatusAsync(context, printer.Id, PrinterStatus.Printing);

        // Act - nothing registered, so nothing is connected.
        await NewService(context).RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                     CancellationToken.None);

        // Assert
        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().BeEmpty();
    }

    /// <summary>A printer that has never reported at all deletes - it has no live state to consult.</summary>
    [Fact]
    public async Task APrinterThatNeverConnectedIsRemoved()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        // Act
        await NewService(context).RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                     CancellationToken.None);

        // Assert
        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().BeEmpty();
    }

    /// <summary>
    /// <b>A removed printer's offers are withdrawn, the one it is reading included.</b> The anonymous
    /// encrypted route asks the offer and never the database, so an offer left standing would go on
    /// serving a printer that no longer exists.
    /// </summary>
    [Fact]
    public async Task RemovingAPrinterWithdrawsItsOffersEvenOneBeingRead()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);
        Printer other = await AddPrinterAsync(context, membership.TeamId);

        await File.WriteAllBytesAsync(_offeredPath, new byte[64], TestContext.Current.CancellationToken);
        TransferOfferStore offers = new(TimeProvider.System, TestOptions.Monitor(new PrusaConnectOptions()),
                                        NullLogger<TransferOfferStore>.Instance);
        offers.Offer("idle", _offeredPath, printer.Id).Should().NotBeNull();
        offers.Offer("reading", _offeredPath, printer.Id).Should().NotBeNull();
        offers.Offer("other", _offeredPath, other.Id).Should().NotBeNull();
        offers.TryOpen("reading", printer.Id, out ITransferContent? reading).Should().BeTrue();

        // Act
        await NewService(context, offers: offers).RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter),
                                                                     CancellationToken.None);

        // Assert
        offers.TryOpen("idle", printer.Id, out _).Should().BeFalse();
        offers.TryOpen("reading", printer.Id, out _).Should().BeFalse("its next request is refused");
        offers.HasStandingOffer(printer.Id).Should().BeFalse();
        reading!.Dispose();

        offers.TryOpen("other", other.Id, out ITransferContent? untouched).Should().BeTrue("another printer's transfer goes on");
        untouched!.Dispose();
    }

    /// <summary>
    /// <b>A printer having firmware installed refuses, connected or not</b> - it is disconnected while
    /// it restarts into the new image, which is when removing it would leave the install running
    /// against nothing. Refused before anything is touched.
    /// </summary>
    [Fact]
    public async Task APrinterHavingFirmwareInstalledRefusesEvenWhileDisconnected()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Workshop");

        IFirmwareInstallations installations = Substitute.For<IFirmwareInstallations>();
        installations.IsInstalling(printer.Id).Returns(true);
        ITelemetryEviction telemetry = Substitute.For<ITelemetryEviction>();
        ITransferOffers offers = Substitute.For<ITransferOffers>();

        // Act - nothing registered, so nothing is connected.
        Func<Task> removing = () => NewService(context, telemetry: telemetry, offers: offers, installations: installations)
            .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), CancellationToken.None);

        // Assert
        (await removing.Should().ThrowAsync<PrinterInstallingFirmwareException>()).Which.PrinterName.Should().Be("Workshop");

        await telemetry.DidNotReceive().BeginEvictionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        offers.DidNotReceive().RevokeAll(Arg.Any<int>());

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    /// <summary>
    /// The same refusal, ahead of the connection's: a connected printer mid-install refuses
    /// for the install, and its connection is left open.
    /// </summary>
    [Fact]
    public async Task AConnectedPrinterHavingFirmwareInstalledKeepsItsConnection()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterConnectionRegistry registry = new(TimeProvider.System, _registryLogger);
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        registry.Register(printer.Id, actor, overPlaintext: false);

        await SetLiveStatusAsync(context, printer.Id, PrinterStatus.Idle);

        IFirmwareInstallations installations = Substitute.For<IFirmwareInstallations>();
        installations.IsInstalling(printer.Id).Returns(true);

        // Act
        Func<Task> removing = () => NewService(context, registry, installations: installations)
            .RemovePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), CancellationToken.None);

        // Assert
        await removing.Should().ThrowAsync<PrinterInstallingFirmwareException>();
        actor.DidNotReceive().Complete();
    }

    /// <summary>
    /// A caller who can see the printer but not manage it is refused by name, having already been
    /// shown that it exists.
    /// </summary>
    [Fact]
    public async Task ACallerWithoutManagePrinterIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Operator);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        // Act
        Func<Task> removing = () => NewService(context)
            .RemovePrinterAsync(printer.Uuid, Caller.Unscoped(1), CancellationToken.None);

        // Assert
        await removing.Should().ThrowAsync<TeamAccessDeniedException>();

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    /// <summary>
    /// A caller who cannot see the printer gets <c>null</c>, not a refusal - naming one would confirm
    /// the UUID belongs to something.
    /// </summary>
    [Fact]
    public async Task ACallerOnAnotherTeamIsToldNothing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember owner = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, owner.TeamId);

        await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);

        // Act
        string? name = await NewService(context)
            .RemovePrinterAsync(printer.Uuid, Caller.Unscoped(2), CancellationToken.None);

        // Assert
        name.Should().BeNull();

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    /// <summary>
    /// <b>A scoped credential that never named <c>ManagePrinter</c> cannot delete</b>, whatever its
    /// owner's membership says - the case a personal access token sitting in a script is.
    /// </summary>
    [Fact]
    public async Task AScopedCredentialThatCannotManageIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        Caller scoped = TestCallers.Scoped(1, Capability.ViewPrinter);

        // Act
        Func<Task> removing = () => NewService(context).RemovePrinterAsync(printer.Uuid, scoped, CancellationToken.None);

        // Assert
        await removing.Should().ThrowAsync<CredentialScopeDeniedException>();

        await using HomespoolDbContext verification = NewContext();
        verification.Printers.Should().ContainSingle();
    }

    private HomespoolDbContext NewContext(params IInterceptor[] interceptors)
    {
        DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                       .UseSqlite($"Data Source={_databasePath}")
                                                       .AddInterceptors(interceptors)
                                                       .Options;

        return new HomespoolDbContext(options);
    }

    private async Task<HomespoolDbContext> MigratedContextAsync()
    {
        HomespoolDbContext context = NewContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        return context;
    }

    private PrinterRemovalService NewService(HomespoolDbContext context,
                                              PrinterConnectionRegistry? registry = null,
                                              ITelemetryEviction? telemetry = null,
                                              ITransferOffers? offers = null,
                                              IFirmwareInstallations? installations = null)
    {
        registry ??= new PrinterConnectionRegistry(TimeProvider.System, _registryLogger);

        return new PrinterRemovalService(
            context,
            new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
            new QueueSnapshotReader(context, TestTelemetryContext.For(context), registry, TimeProvider.System,
                                    new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                    Substitute.For<ITransferOffers>(), installations ?? Substitute.For<IFirmwareInstallations>()),
            registry,
            telemetry ?? Substitute.For<ITelemetryEviction>(),
            offers ?? Substitute.For<ITransferOffers>(),
            NullLogger<PrinterRemovalService>.Instance);
    }

    private static async Task<TeamMember> AddTeamAsync(HomespoolDbContext context, long userId, IReadOnlyList<Capability> capabilities)
    {
        TestAccounts.Add(context, userId);

        Team team = new()
        {
            CreatedBy = userId,
            CreatedAt = DateTimeOffset.UtcNow,
            Members =
            {
                new TeamMember
                {
                    UserId = userId,
                    Capabilities = TestMemberships.Literal(capabilities),
                    IsDefault = true,
                },
            },
        };

        context.Teams.Add(team);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return team.Members.Single();
    }

    private static async Task<Printer> AddPrinterAsync(HomespoolDbContext context, int teamId, string? name = null)
    {
        Printer printer = new()
        {
            Uuid = Guid.NewGuid(),
            Type = PrinterType.PrusaConnect,
            TeamId = teamId,
            Name = name,
            Status = PrinterStatus.Unknown,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return printer;
    }

    /// <summary>
    /// Writes the printer's <em>live</em> status, which is the only one that means anything -
    /// <c>Printer.Status</c> is written once as <c>Unknown</c> and never updated. Received now, so it
    /// counts for a connection registered before this call and not for one registered after.
    /// </summary>
    private static async Task SetLiveStatusAsync(HomespoolDbContext context, int printerId, PrinterStatus status)
    {
        context.PrinterLiveStates.Add(new PrinterLiveState { PrinterId = printerId, Status = status, LastSeenAt = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Fails every save, as a busy or failing database would.</summary>
    private sealed class RefusingSaves : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
                                                                              InterceptionResult<int> result,
                                                                              CancellationToken cancellationToken = default)
        {
            throw new DbUpdateException("Refused by the test.");
        }
    }
}
