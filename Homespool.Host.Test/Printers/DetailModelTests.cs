using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Authorisation;
using Homespool.Host.Cameras;
using Homespool.Host.Firmware;
using Homespool.Host.Localisation;
using Homespool.Host.Pages.Printers;
using Homespool.Host.PrintFiles;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.PrusaConnect.Transfers;
using Homespool.Host.Queue;
using Homespool.Host.Services;
using Homespool.Host.Telemetry;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test.Printers;

/// <summary>
/// The printer detail page: the same "doesn't exist or can't read it" 404 rule
/// <see cref="PrinterQueryService.GetPrinterForUserAsync"/> follows, and that it correctly
/// surfaces live connection state.
/// </summary>
[SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
                 Justification = "TestTelemetryContext.For builds a second context over the same SQLite file the " +
                                 "test already owns and deletes in Dispose. EF opens and closes the connection per " +
                                 "query, so nothing is held between them, and a per-call context is what keeps each " +
                                 "read free of another one's change tracking.")]
public sealed class DetailModelTests : IDisposable
{
    /// <summary>Shared and never poked here - the page only needs the service to construct.</summary>
    private static readonly QueueSignal QueueSignal = new();

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"ps-printers-detail-{Guid.NewGuid():N}.db");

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
    /// Connects the printer before the test writes what it reports, so that report counts as said to
    /// this connection - a status from before the connection is not one the page may act on.
    /// </summary>
    private static IPrinterConnectionActor ConnectOpen(PrinterConnectionRegistry registry, int printerId, PrinterDialect? dialect = null)
    {
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        actor.Dialect.Returns(dialect);
        registry.Register(printerId, actor, overPlaintext: false);

        return actor;
    }

    /// <summary>
    /// As <see cref="NewModelWithUsersAsync"/>, without the user manager - which most cases here do
    /// not need.
    /// </summary>
    private static async Task<(DetailModel model, HSUser user, Team team, PrinterConnectionRegistry connectionRegistry)>
        NewModelAsync(HomespoolDbContext context, IFirmwareInstallations? installations = null)
    {
        (DetailModel model, HSUser user, Team team, PrinterConnectionRegistry registry, _) =
            await NewModelWithUsersAsync(context, installations);

        return (model, user, team, registry);
    }

    /// <summary>
    /// The page under test, plus the user manager - which the two-factor cases need in order to turn
    /// an authenticator on for the account the page is signed in as.
    /// </summary>
    private static async Task<(DetailModel model, HSUser user, Team team,
                               PrinterConnectionRegistry connectionRegistry, UserManager<HSUser> users)>
        NewModelWithUsersAsync(HomespoolDbContext context, IFirmwareInstallations? installations = null)
    {
        (UserManager<HSUser> users, _, DefaultHttpContext httpContext, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);

        HSUser user = new("owner") { Email = "owner@example.com", EmailConfirmed = true };
        IdentityResult createResult = await users.CreateAsync(user, "Sup3rSecret!23");
        createResult.Succeeded.Should().BeTrue();

        Team team = context.AddDefaultTeam(user.Id, DateTimeOffset.UtcNow);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        IdentityTestHarness.SignInAsPrincipal(httpContext, user);

        PrinterConnectionRegistry connectionRegistry = new(TimeProvider.System, NullLogger<PrinterConnectionRegistry>.Instance);

        // The page reads its printer's queue, so it needs the real service - and that needs a file
        // store. Rooted in a temp directory that no test here ever writes to: these cases are about
        // the 404 rule and connection state, and an empty queue is the right backdrop for both.
        string storeRoot = Path.Combine(Path.GetTempPath(), "homespool-detail-" + Guid.NewGuid().ToString("N"));
        UserFileStore store = new(TestOptions.Monitor(new PrintFileStorageOptions { Directory = storeRoot }),
                                  new HostEnvironmentAccessor(storeRoot),
                                  TimeProvider.System,
                                  NullLogger<UserFileStore>.Instance);

        PrinterAccessService access = new(context, NullLogger<PrinterAccessService>.Instance);
        QueueSnapshotReader snapshots = new(context, TestTelemetryContext.For(context), connectionRegistry, TimeProvider.System, access,
                                            Substitute.For<ITransferOffers>(), installations ?? Substitute.For<IFirmwareInstallations>());
        PrintHistoryService history = new(context, access, snapshots, new UserNameLookup(context));

        PrintQueueService queueService = new(context, access,
                                             new PrintFileCatalog(store, context, NullLogger<PrintFileCatalog>.Instance),
                                             TimeProvider.System,
                                             QueueSignal,
                                             history,
                                             new TeamCapabilityLookup(context));

        // One localiser, shared by the page and by the three text services it now holds, so a word
        // inside a sentence reads in the same language as the sentence.
        IStringLocalizer<SharedResource> localiser = TestLocaliser.Shared();

        DetailModel model = new(new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System),
                                new PrinterRemovalService(context, access, snapshots, connectionRegistry,
                                                          Substitute.For<ITelemetryEviction>(),
                                                          Substitute.For<ITransferOffers>(),
                                                          NullLogger<PrinterRemovalService>.Instance),
                                new DefaultPrinterService(access, users),
                                provider.GetRequiredService<RecentProof>(),
                                queueService,

                                // Constructed rather than substituted: these tests are about the page, and a real one
                                // that never gets a connected printer simply refuses, which is the honest default here.
                                new PrinterPreheatService(commands: null!, access, snapshots, new ToolTargetReader(context, TestTelemetryContext.For(context))),

                                // Same reasoning as the preheat service above: real, with a null
                                // command service, so a guard that stops firing fails at the send
                                // rather than quietly pulling filament out of something.
                                new PrinterFilamentService(commands: null!, access, snapshots, new ToolTargetReader(context, TestTelemetryContext.For(context))),

                                // And again: a lighting change refused for the printer it is aimed at
                                // never reaches the send, so one that does fails loudly here.
                                new PrinterLightingService(commands: null!, access, TestTelemetryContext.For(context)),
                                new ToolTargetReader(context, TestTelemetryContext.For(context)),
                                history,
                                new UserNameLookup(context),
                                snapshots,
                                access,
                                new CameraAccessService(context, new TeamCapabilityLookup(context)),
                                new CameraDisplayNames(
                                    new LocalCameraDevices(
                                        NullLogger<LocalCameraDevices>.Instance,
                                        new UsbDeviceNames(NullLogger<UsbDeviceNames>.Instance),
                                        TestOptions.Monitor(new CameraOptions()))),
                                connectionRegistry,

                                // Null for the same reason the preheat service above takes one: these
                                // cases never press Set ready, and a page that would refuse anyway is
                                // the honest backdrop. The stop service is null on the same grounds -
                                // it would need a connected printer to do anything.
                                commands: null!,
                                stops: null!,

                                // Null likewise: no printer here reports objects that can be cancelled,
                                // so the page never reaches for the plate or a cancel.
                                objects: null!,
                                plates: null!,

                                // Real, over the same empty store: a print here names a file nobody
                                // uploaded, so the page renders without a preview, which is its default.
                                new PrintThumbnails(store,
                                                    provider.GetRequiredService<IServiceScopeFactory>(),
                                                    NullLogger<PrintThumbnails>.Instance),
                                new PrinterStatusText(localiser),
                                new PrinterIntentText(localiser),
                                new RelativeTimeText(localiser),
                                TimeProvider.System,
                                localiser,
                                TestLocaliser.Errors(),
                                users)
        {
            PageContext = IdentityTestHarness.NewPageContext(httpContext),

            // What a handler answering with a partial builds its view data from.
            MetadataProvider = new EmptyModelMetadataProvider(),
        };

        model.PageContext.ViewData = new ViewDataDictionary(model.MetadataProvider, model.ModelState);

        return (model, user, team, connectionRegistry, users);
    }

    /// <summary>
    /// The refusal a person meets on the page matches the one the service raises.
    /// </summary>
    /// <remarks>
    /// Cooling is refused mid-print as well as heating, which reads as arbitrary unless the page says
    /// so - the button looks like a safety control and is not one. This asserts the refusal itself;
    /// the page's own wording is markup, and the two would drift apart silently if only the markup
    /// said it.
    /// </remarks>
    [Fact]
    public async Task CooldownIsRefusedWhileThePrinterIsPrinting()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Printing,
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostCooldownAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse("cooling a nozzle mid-print ruins the print without ending it");
        model.StatusMessage.Should().Contain("not busy");
    }

    /// <summary>
    /// Preheating is refused while the printer is printing, and says so on the page.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This guard is the only one there is.</b> Firmware understands a "forced" gcode frame meant
    /// to be the one accepted mid-print, with plain gcode refused, and does not implement the
    /// distinction (<c>connect.cpp</c>, with a TODO). It will retarget the nozzle in the middle of a
    /// print and ruin it without reporting anything wrong.
    /// </para>
    /// <para>
    /// The preheat service here is built with a null command service on purpose: if the guard ever
    /// stops firing, this fails loudly at the send rather than quietly heating something. The
    /// assertion is on the message, so an accidental pass cannot look like success.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task PreheatIsRefusedWhileThePrinterIsPrinting()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Printing,
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostPreheatAsync(printer.Uuid, "PETG", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Contain("Printing", "the answer names the state that refused it");
    }

    /// <summary>
    /// Preheating is refused while the printer's state is one it reported before its current connection.
    /// </summary>
    /// <remarks>
    /// The <c>Idle</c> it last said may be hours old - the printer could be printing from its own panel
    /// now, and a preheat would retarget the nozzle mid-print. The page says the state is not known yet,
    /// which is true for the seconds before the printer reports again.
    /// </remarks>
    [Fact]
    public async Task PreheatIsRefusedOnAStatusFromBeforeTheConnection()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id);

        // Said two hours ago - before the connection registered just now.
        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            LastSeenAt = DateTimeOffset.UtcNow.AddHours(-2),
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostPreheatAsync(printer.Uuid, "PETG", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Contain("known yet");
    }

    /// <summary>
    /// Unloading is refused mid-print, and the page says which state refused it.
    /// </summary>
    /// <remarks>
    /// The material is set, so a pass here cannot come from the printer having nothing loaded - it
    /// has to be the state guard. The filament service is built with a null command service on the
    /// same reasoning as the preheat one above: a guard that stopped firing would fail at the send
    /// rather than quietly pulling filament out of a running print.
    /// </remarks>
    [Fact]
    public async Task UnloadIsRefusedWhileThePrinterIsPrinting()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Printing,
            Material = "PLA",
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostUnloadAsync(printer.Uuid, tool: null, filament: null, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse("retracting filament mid-print ruins the print");
        model.StatusMessage.Should().Contain("Printing", "the answer names the state that refused it");
    }

    /// <summary>
    /// <b>A member who may not control the printer is refused before its state is read.</b> The
    /// printer is printing with filament loaded, so each of these would otherwise be answered with
    /// the busy sentence naming that state - a description of the printer given in place of "not
    /// allowed".
    /// </summary>
    [Theory]
    [InlineData("preheat")]
    [InlineData("cooldown")]
    [InlineData("unload")]
    public async Task APhysicalChangeWithoutControlPrinterIsForbiddenBeforeTheStateIsRead(string handler)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _, _) = await NewModelWithUsersAsync(context);
        await SetCapabilitiesAsync(context, user.Id, CapabilityPresets.Contributor);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Printing,
            Material = "PLA",
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = handler switch
        {
            "preheat" => await model.OnPostPreheatAsync(printer.Uuid, "PETG", CancellationToken.None),
            "cooldown" => await model.OnPostCooldownAsync(printer.Uuid, CancellationToken.None),
            _ => await model.OnPostUnloadAsync(printer.Uuid, tool: null, filament: null, CancellationToken.None),
        };

        // Assert
        result.Should().BeOfType<ForbidResult>();
        model.StatusMessage.Should().BeNull("nothing about the printer is said to a caller who may not act on it");
    }

    /// <summary>
    /// A lighting change is refused for a printer with no lighting - an MK3.5 that has never reported
    /// a brightness - and says so, rather than sending what firmware would answer "Missing or broken
    /// parameters".
    /// </summary>
    /// <remarks>
    /// The lighting service here has a null command service, so a guard that stopped firing fails at
    /// the send rather than passing.
    /// </remarks>
    [Fact]
    public async Task LightingIsRefusedForAPrinterWithout()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        printer.Model = "1.3.5";
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostLightingAsync(printer.Uuid, 40, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Contain("no light");
    }

    /// <summary>
    /// A brightness past 100 is refused on the page, for a printer that does have lighting: firmware
    /// would take 101 and store it as nearly off.
    /// </summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task ABrightnessOutsideThePercentageIsRefused(int intensity)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        printer.Model = "7.1.0";
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostLightingAsync(printer.Uuid, intensity, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Contain("between 0 and 100");
    }

    /// <summary>
    /// A member who may not control the printer is refused the light before anything about the
    /// printer is read - not told whether it has one.
    /// </summary>
    [Fact]
    public async Task LightingWithoutControlPrinterIsForbiddenBeforeThePrinterIsRead()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _, _) = await NewModelWithUsersAsync(context);
        await SetCapabilitiesAsync(context, user.Id, CapabilityPresets.Contributor);

        Printer printer = NewPrinter(team.Id);
        printer.Model = "1.3.5";
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnPostLightingAsync(printer.Uuid, 40, CancellationToken.None);

        // Assert
        result.Should().BeOfType<ForbidResult>();
        model.StatusMessage.Should().BeNull("whether the printer has a light is not said to a caller who may not set it");
    }

    /// <summary>
    /// The Unload control is offered only when the printer has named its filament.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The <c>"---"</c> row is the one worth having.</b> It is what a printer with nothing loaded
    /// actually reports - the field is sent, carrying a sentinel - so a null check alone renders a
    /// button offering to unload a material called <c>---</c>, on a machine with nothing in it.
    /// </para>
    /// <para>
    /// Asserted on the page model rather than the markup, because what the view does with it is one
    /// <c>@if</c> and what decides it is this.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("PLA", true)]
    [InlineData("PETG", true)]
    [InlineData("---", false)]
    [InlineData(null, false)]
    public async Task TheUnloadControlFollowsWhetherThePrinterNamesItsFilament(string? material, bool offered)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            Material = material,
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert. The printer is not connected in this fixture, so UnloadShown is false throughout -
        // LoadedMaterial is the half this decides, and the half the label reads from.
        model.LoadedMaterial.Should().Be(offered ? material : null);
    }

    /// <summary>
    /// A printer that cannot name its filament is offered the unload anyway, with the filament to
    /// choose; one that can, and has not, is not.
    /// </summary>
    /// <remarks>
    /// PrusaLink never reports a material, so hiding the unload until one arrives would hide it for
    /// ever on every SDK printer.
    /// </remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AnSdkPrinterIsOfferedTheUnloadWithTheFilamentToChoose(bool sdk, bool offered)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id, sdk ? PrinterDialect.ConnectSdk : PrinterDialect.BuddyHttp);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            Material = null,
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.UnloadShown.Should().Be(offered);
        model.UnloadAsksForFilament.Should().Be(sdk);
        model.UnloadNeedsPicker.Should().BeFalse("the filament list is the choice, and an SDK printer has one tool");
    }

    /// <summary>
    /// A filament the printer's model has no preset for is refused by name, and nothing is sent.
    /// </summary>
    [Fact]
    public async Task AnUnloadNamingAnUnknownFilamentIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        IPrinterConnectionActor actor = ConnectOpen(registry, printer.Id, PrinterDialect.ConnectSdk);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            LastSeenAt = DateTimeOffset.UtcNow,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostUnloadAsync(printer.Uuid, tool: null, filament: "Unobtainium", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Contain("Unobtainium");
        await actor.DidNotReceiveWithAnyArgs().SendCommandAsync(default!, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Preheat and cool down are refused on a toolchanger with nothing picked, and this is the pair
    /// whose failure would be <em>partial</em>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><c>M140</c> is the bed and has no tool, so it lands regardless; <c>M104</c> declines.</b>
    /// Sending the pair would heat the bed and not the nozzle - or, cooling, leave the nozzle hot
    /// while the page reported both heaters off - with the printer answering the frame
    /// <c>Accepted</c> either way.
    /// </para>
    /// <para>
    /// <c>PreheatPartiallyAppliedException</c> was written for that shape and cannot reach it: it
    /// guards a second <em>command</em> failing after the first was acted on, and here the two lines
    /// are one frame.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task HeaterControlsAreRefusedWhenNoToolIsPicked()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        ConnectOpen(registry, printer.Id);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            Material = "PLA",
            ActiveSlot = 0,
            LastSeenAt = DateTimeOffset.UtcNow,
        });

        for (int tool = 1; tool <= 5; tool++)
        {
            context.PrinterTools.Add(new PrinterTool { PrinterId = printer.Id, ToolNumber = tool });
        }

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostPreheatAsync(printer.Uuid, "PETG", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse("the bed would heat and the nozzle would not");
        model.StatusMessage.Should().Contain("No tool is picked");

        // Act - cooling has the same shape and the worse consequence
        await model.OnPostCooldownAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse("cooling would leave the nozzle hot and say otherwise");
    }

    /// <summary>
    /// The material tile keys on the fact, not on the hardware.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The row that decides the rule is the third one</b>: a toolchanger with PLA in two heads and
    /// nothing in the other two genuinely <em>is</em> a PLA printer, so the tile says something true.
    /// A rule keyed on tool count would have suppressed a fact for a reason unrelated to it.
    /// </para>
    /// <para>
    /// <b>Empty tools are excluded before the count rather than treated as disagreement</b> - without
    /// that, every toolchanger with one spare head would lose the tile.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(new[] { "PLA" }, "PLA")]
    [InlineData(new[] { "PLA", "PLA" }, "PLA")]
    [InlineData(new[] { "PLA", null, "PLA", null }, "PLA")]
    [InlineData(new[] { "PLA", "PETG" }, null)]
    [InlineData(new[] { "PLA", "PETG", "ABS", "PA" }, null)]
    [InlineData(new[] { (string?)null, null }, null)]
    public async Task TheMaterialTileShowsOnlyWhatEveryLoadedToolAgreesOn(string?[] materials, string? expected)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrinterLiveState live = new()
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            Material = materials[0],
            LastSeenAt = DateTimeOffset.UtcNow,
        };
        context.PrinterLiveStates.Add(live);

        // A slot block only exists above one tool, which is what firmware sends - so a single-material
        // case with one entry has to reach the same answer through the synthesised path instead.
        if (materials.Length > 1)
        {
            for (int slot = 1; slot <= materials.Length; slot++)
            {
                context.PrinterLiveSlotStates.Add(new PrinterLiveSlotState
                {
                    PrinterId = printer.Id,
                    SlotNumber = slot,
                    Material = materials[slot - 1],
                });
            }
        }

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.SharedMaterial.Should().Be(expected);
        model.ToolTableShown.Should().Be(materials.Length > 1,
                                         "one tool is not a table - the tiles already say everything about it");
    }

    private static Printer NewPrinter(int teamId, string? name = null)
    {
        return new()
        {
            Uuid = Guid.NewGuid(),
            Type = PrinterType.PrusaConnect,
            TeamId = teamId,
            Name = name,
            Status = PrinterStatus.Unknown,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Stop is offered on the rule <see cref="PrintStopService"/> enforces: your own print with
    /// <see cref="Capability.Print"/>, anybody's with <see cref="Capability.ControlPrinter"/> - and a
    /// print with no open row, which is nobody's to withdraw, only with the latter.
    /// </summary>
    [Theory]
    [InlineData(false, "mine", true)]
    [InlineData(false, "theirs", false)]
    [InlineData(false, "none", false)]
    [InlineData(true, "theirs", true)]
    [InlineData(true, "none", true)]
    public async Task StopIsOfferedOnTheRuleTheStopServiceEnforces(bool controlPrinter, string running, bool offered)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _, UserManager<HSUser> users) = await NewModelWithUsersAsync(context);
        HSUser other = await AddUserAsync(users, "other");

        await SetCapabilitiesAsync(context, user.Id,
                                   controlPrinter ? CapabilityPresets.Operator : CapabilityPresets.Contributor);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        if (running != "none")
        {
            context.PrintJobs.Add(new PrintJob
            {
                PrinterId = printer.Id,
                FileName = "running.bgcode",
                QueuedByUserId = running == "mine" ? user.Id : other.Id,
                StartedAt = DateTimeOffset.UtcNow,
                State = PrintState.Printing,
            });
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.CanControlPrinter.Should().Be(controlPrinter);
        model.CanStop.Should().Be(offered);
    }

    /// <summary>
    /// A queue entry's Remove button follows the rule the queue enforces: your own with
    /// <see cref="Capability.Print"/>, anybody's with <see cref="Capability.ControlPrinter"/>.
    /// </summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    public async Task RemoveIsOfferedOnTheRuleTheQueueEnforces(bool controlPrinter, bool mine, bool offered)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _, UserManager<HSUser> users) = await NewModelWithUsersAsync(context);
        HSUser other = await AddUserAsync(users, "other");

        await SetCapabilitiesAsync(context, user.Id,
                                   controlPrinter ? CapabilityPresets.Operator : CapabilityPresets.Contributor);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        QueuedPrint entry = new()
        {
            PrinterId = printer.Id,
            QueuedByUserId = mine ? user.Id : other.Id,
            QueuedByScope = string.Empty,
        };

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.CanWithdraw(entry).Should().Be(offered);
    }

    /// <summary>
    /// A queue stopped behind a closed account's print says so, loudly, and offers no Set ready - a
    /// ready printer would only let the loop be refused again.
    /// </summary>
    [Fact]
    public async Task AQueueStoppedBehindAClosedAccountSaysWhyAndOffersNoSetReady()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry registry, UserManager<HSUser> users) =
            await NewModelWithUsersAsync(context);
        HSUser other = await AddUserAsync(users, "other");

        Printer printer = NewPrinter(team.Id);
        printer.RemoteReadyAllowed = true;
        context.Printers.Add(printer);
        context.TeamMembers.Add(TestMemberships.Operator(team.Id, other.Id));

        HSFile file = new()
        {
            Type = FileType.GCode,
            UserId = other.Id,
            Name = "theirs.bgcode",
            Size = 1024,
            UploadedAt = DateTimeOffset.UtcNow,
        };
        context.Files.Add(file);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.QueuedPrints.Add(new QueuedPrint
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            PrintUuid = Guid.NewGuid(),
            QueuedByUserId = other.Id,
            QueuedByScope = CapabilitySet.Format(CapabilitySet.Everything),
            QueuedAt = DateTimeOffset.UtcNow,
        });

        // Idle rather than Ready: the one state where the page would otherwise offer Set ready.
        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            LastSeenAt = DateTimeOffset.UtcNow,
        });

        other.DeactivatedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        registry.Register(printer.Id, actor, overPlaintext: false);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.CanPrint.Should().BeTrue("the reader could press Set ready, so its absence is the rule and not the permission");
        model.WaitingReason.Should().Be(QueueWaitReason.QueuerLostAccess);
        model.WaitingOn.Should().Contain("theirs.bgcode");
        model.WaitingOnAPerson.Should().BeTrue();
        model.WaitingOnMakingReady.Should().BeFalse();
        model.QueueStatusOf(0).Should().Be(QueueEntryStatus.Held);
    }

    /// <summary>
    /// The queue and the prints are read only for a reader who may see them: without
    /// <see cref="Capability.ViewQueue"/> nothing about the queue - its entries, what it waits on, the
    /// head's file name - and without <see cref="Capability.ViewHistory"/> no print, and the page
    /// renders either way rather than failing on a service's refusal.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ThePageShowsTheQueueAndPrintsOnlyToThoseWhoMaySeeThem(bool viewQueue, bool viewHistory)
    {
        // Arrange - a queue waiting on a closed account's file, which the page would name, and a
        // finished print
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, PrinterConnectionRegistry registry, UserManager<HSUser> users) =
            await NewModelWithUsersAsync(context);
        HSUser other = await AddUserAsync(users, "other");

        List<Capability> capabilities = [Capability.ViewPrinter];

        if (viewQueue)
        {
            capabilities.Add(Capability.ViewQueue);
        }

        if (viewHistory)
        {
            capabilities.Add(Capability.ViewHistory);
        }

        await SetCapabilitiesAsync(context, user.Id, capabilities);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        context.TeamMembers.Add(TestMemberships.Operator(team.Id, other.Id));

        HSFile file = new()
        {
            Type = FileType.GCode,
            UserId = other.Id,
            Name = "theirs.bgcode",
            Size = 1024,
            UploadedAt = DateTimeOffset.UtcNow,
        };
        context.Files.Add(file);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.QueuedPrints.Add(new QueuedPrint
        {
            PrinterId = printer.Id,
            FileId = file.Id,
            PrintUuid = Guid.NewGuid(),
            QueuedByUserId = other.Id,
            QueuedByScope = CapabilitySet.Format(CapabilitySet.Everything),
            QueuedAt = DateTimeOffset.UtcNow,
        });
        context.PrintJobs.Add(new PrintJob
        {
            PrinterId = printer.Id,
            FileName = "finished.bgcode",
            QueuedByUserId = other.Id,
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            State = PrintState.Finished,
        });
        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            Status = PrinterStatus.Idle,
            LastSeenAt = DateTimeOffset.UtcNow,
        });

        other.DeactivatedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        ConnectOpen(registry, printer.Id);

        // Act
        IActionResult result = await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<PageResult>();
        model.CanViewQueue.Should().Be(viewQueue);
        model.CanViewHistory.Should().Be(viewHistory);

        if (viewQueue)
        {
            model.Queue.Should().ContainSingle();
            model.WaitingOn.Should().Contain("theirs.bgcode");
        }
        else
        {
            model.Queue.Should().BeEmpty();
            model.WaitingOn.Should().BeNull("the head's file name is the queue's to tell");
            model.WaitingReason.Should().BeNull();
        }

        if (viewHistory)
        {
            model.History.Should().ContainSingle();
        }
        else
        {
            model.History.Should().BeEmpty();
        }
    }

    /// <summary>
    /// The queue's own poll refuses a reader who may see the printer but not its queue, rather than
    /// failing on the queue service's refusal.
    /// </summary>
    [Fact]
    public async Task TheQueuePollRefusesAReaderWhoMayNotSeeTheQueue()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _) = await NewModelAsync(context);

        await SetCapabilitiesAsync(context, user.Id, [Capability.ViewPrinter, Capability.ViewHistory]);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnGetQueueAsync(printer.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<ForbidResult>();
    }

    /// <summary>
    /// A stopped print in the history says who stopped it, in each of the three ways there are.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The third row is why this is not a boolean.</b> An id with no account behind it is still a
    /// stop somebody made here, and rendering it as "at the printer" would swap one account of what
    /// happened for another. Accounts are deactivated rather than deleted, so no path in the product
    /// makes that id today; it is written as one no account holds.
    /// </para>
    /// <para>
    /// Driven through <see cref="DetailModel.OnGetAsync"/>, because the names are looked up once for
    /// the history the page loaded, and a job the page never listed has no name to find.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("panel", "at the printer")]
    [InlineData("person", "by owner")]
    [InlineData("unnamed", "from here")]
    public async Task AStoppedPrintSaysWhoStoppedIt(string stopper, string expected)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.PrintJobs.Add(new PrintJob
        {
            PrinterId = printer.Id,
            FileName = "stopped.bgcode",
            QueuedByUserId = user.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            EndedAt = DateTimeOffset.UtcNow,
            State = PrintState.Stopped,
            StoppedByUserId = stopper switch
            {
                "panel" => null,
                "person" => user.Id,
                _ => 999_999,
            },
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.StoppedByDescription(model.History.Should().ContainSingle().Subject).Should().Be(expected);
    }

    private static async Task<HSUser> AddUserAsync(UserManager<HSUser> users, string name)
    {
        HSUser user = new(name) { Email = $"{name}@example.com", EmailConfirmed = true };
        (await users.CreateAsync(user, "Sup3rSecret!23")).Succeeded.Should().BeTrue();

        return user;
    }

    /// <summary>Replaces the signed-in owner's own capabilities on their default team.</summary>
    private static async Task SetCapabilitiesAsync(HomespoolDbContext context,
                                                   long userId,
                                                   IReadOnlyList<Capability> capabilities)
    {
        TeamMember membership = await context.TeamMembers.SingleAsync(member => member.UserId == userId,
                                                                      TestContext.Current.CancellationToken);

        membership.Capabilities = CapabilitySet.Format(capabilities);

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OnGetAsyncReturnsNotFoundForAnUnknownUuid()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, _, _) = await NewModelAsync(context);

        // Act
        IActionResult result = await model.OnGetAsync(Guid.NewGuid(), CancellationToken.None);

        // Assert
        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task OnGetAsyncReturnsNotFoundForAPrinterOnATeamTheCallerIsNotOn()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, _, _) = await NewModelAsync(context);

        Team someoneElsesTeam = context.AddDefaultTeam(2, DateTimeOffset.UtcNow);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        Printer printer = NewPrinter(someoneElsesTeam.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task OnGetAsyncPopulatesStatisticsForAnAccessiblePrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id, name: "MK3.5");
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<PageResult>();
        model.Statistics.Printer.Id.Should().Be(printer.Id);
        model.Statistics.LiveState.Should().BeNull();
        model.RecentEvents.Should().BeEmpty();
    }

    /// <summary>The page lists what the printer last reported, and a poll does not read it.</summary>
    [Fact]
    public async Task TheRecentEventsAreReadForThePageAndForNoPoll()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.PrinterEvents.Add(new PrinterEvent
        {
            PrinterId = printer.Id,
            Timestamp = DateTimeOffset.UtcNow,
            EventType = PrinterEventType.Finished,
            Status = PrinterStatus.Finished,
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act and assert
        await model.OnGetStatusAsync(printer.Uuid, CancellationToken.None);
        model.RecentEvents.Should().BeEmpty();

        await model.OnGetAsync(printer.Uuid, CancellationToken.None);
        model.RecentEvents.Should().ContainSingle().Which.EventType.Should().Be(PrinterEventType.Finished);
    }

    /// <summary>
    /// A poll reads neither the telemetry nor the events a printer has stored, and reads the queue and
    /// what is known of its head once - with the queue's own region reading the list it shows besides.
    /// </summary>
    /// <remarks>
    /// The three regions each poll every few seconds for as long as the page is open, so what one of
    /// them reads is paid for all day. None of it changes what is rendered, so nothing else here would
    /// notice it coming back.
    /// </remarks>
    [Theory]
    [InlineData("Status", 1)]
    [InlineData("Plate", 1)]
    [InlineData("Queue", 2)]
    public async Task APollReadsNoHistoryAndTheQueueOnce(string region, int queueReads)
    {
        // Arrange
        using SeenCommands commands = SeenCommands.On(_databasePath);
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, HSUser user, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        HSFile file = new() { Type = FileType.GCode, UserId = user.Id, Name = "benchy.gcode", Size = 1024 };
        context.Printers.Add(printer);
        context.Files.Add(file);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.QueuedPrints.Add(new QueuedPrint
        {
            PrintUuid = Guid.NewGuid(),
            PrinterId = printer.Id,
            FileId = file.Id,
            QueuedByUserId = user.Id,
            Position = 1,
            QueuedByScope = CapabilitySet.Format(CapabilitySet.Everything),
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        int before = commands.All.Count;

        // Act
        IActionResult result = region switch
        {
            "Status" => await model.OnGetStatusAsync(printer.Uuid, CancellationToken.None),
            "Plate" => await model.OnGetPlateAsync(printer.Uuid, CancellationToken.None),
            _ => await model.OnGetQueueAsync(printer.Uuid, CancellationToken.None),
        };

        // Assert
        result.Should().BeOfType<PartialViewResult>();

        List<SeenCommand> polled = [.. commands.All.Skip(before)];
        polled.Should().Contain(command => command.Text.Contains("\"PrinterLiveStates\""),
                                "the telemetry database has to have been heard for its silence to mean anything");
        polled.Should().NotContain(command => command.Text.Contains("\"TelemetrySamples\"") ||
                                               command.Text.Contains("\"PrinterEvents\""));
        polled.Where(command => command.Text.Contains("FROM \"QueuedPrints\"")).Should().HaveCount(queueReads);
        polled.Should().ContainSingle(command => command.Text.Contains("FROM \"FilesOnPrinters\""),
                                      "nothing holds the queue, so there is no hold to read the details of");
    }

    [Fact]
    public async Task OnGetAsyncReflectsWhetherThePrinterIsCurrentlyConnected()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry connectionRegistry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act - not connected
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.Connected.Should().BeFalse();

        // Act - now connected
        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        connectionRegistry.Register(printer.Id, actor, overPlaintext: false);

        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.Connected.Should().BeTrue();
    }

    /// <summary>
    /// The plaintext warning needs BOTH halves, and each half alone must stay silent.
    /// </summary>
    /// <remarks>
    /// A printer on the plaintext listener whose firmware genuinely cannot do TLS is doing the only
    /// thing open to it, so warning would be nagging about a decision already taken. A capable
    /// printer on the TLS listener is simply correct. Only the pair means somebody is paying for an
    /// escape hatch they have stopped needing.
    /// </remarks>
    [Theory]
    [InlineData(true, "6.5.7", true)]
    [InlineData(true, "6.2.6", false)]
    [InlineData(false, "6.5.7", false)]
    [InlineData(true, null, false)]
    public async Task TheWarningNeedsBothAPlaintextConnectionAndCapableFirmware(bool overPlaintext,
                                                                               string? firmware,
                                                                               bool expected)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, PrinterConnectionRegistry connectionRegistry) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        printer.Firmware = firmware;
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        IPrinterConnectionActor actor = Substitute.For<IPrinterConnectionActor>();
        actor.IsOpen.Returns(true);
        connectionRegistry.Register(printer.Id, actor, overPlaintext);

        // Act
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.OnPlaintextAndCouldUseTls.Should().Be(expected);
    }

    /// <summary>
    /// <b>A disconnected printer says nothing either way.</b> Which listener it uses lives in the ini
    /// on its own USB stick, so silence here is ignorance rather than reassurance - and the warning
    /// must not appear for a printer we cannot currently see.
    /// </summary>
    [Fact]
    public async Task ADisconnectedPrinterRaisesNoPlaintextWarning()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        printer.Firmware = "6.5.7";
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act - never registered, so never connected
        await model.OnGetAsync(printer.Uuid, CancellationToken.None);

        // Assert
        model.OnPlaintextAndCouldUseTls.Should().BeFalse();
    }

    // ---------- OnPostRemoveAsync ----------

    /// <summary>
    /// <b>The typed name is checked on the server.</b> A wrong one deletes nothing and says so.
    /// </summary>
    /// <remarks>
    /// The confirmation is the only thing standing between a stray click and a printer's entire
    /// history, so it cannot live in the browser: a confirmation the server never sees is a
    /// decoration. Asserting the printer survives, not just that the message is unhappy - a refusal
    /// that reported failure while deleting anyway would pass a message-only assertion.
    /// </remarks>
    [Fact]
    public async Task RemoveRefusesWhenTheTypedNameDoesNotMatch()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id, name: "Workshop");
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(printer.Uuid, "workshp", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        result.Should().BeOfType<RedirectToPageResult>().Which.PageName.Should().BeNull("a refusal stays on this page");

        context.ChangeTracker.Clear();
        (await context.Printers.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>An empty box is a mismatch too, rather than a match against a printer with no name.</summary>
    [Fact]
    public async Task RemoveRefusesAnEmptyConfirmation()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id, name: "Workshop");
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostRemoveAsync(printer.Uuid, confirmation: null, CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();

        context.ChangeTracker.Clear();
        (await context.Printers.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>
    /// The right name deletes the printer and goes to the listing, since the page it was on is now
    /// about nothing.
    /// </summary>
    /// <remarks>
    /// The comparison ignores case deliberately - the point is to make somebody read the name, not to
    /// test their shift key - which is why this types it in lower case.
    /// </remarks>
    [Fact]
    public async Task RemoveWithTheRightNameRemovesThePrinterAndReturnsToTheListing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id, name: "Workshop");
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(printer.Uuid, " workshop ", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeTrue();
        result.Should().BeOfType<RedirectToPageResult>().Which.PageName.Should().Be("Index");

        context.ChangeTracker.Clear();
        (await context.Printers.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// <b>A printer having firmware installed is not removed, and the page says why in removal's own
    /// words</b> - not the install's general refusal, which tells the person to send files later.
    /// </summary>
    [Fact]
    public async Task RemoveRefusesWhileFirmwareIsInstallingAndSaysSo()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        IFirmwareInstallations installations = Substitute.For<IFirmwareInstallations>();
        installations.IsInstalling(Arg.Any<int>()).Returns(true);
        (DetailModel model, _, Team team, _) = await NewModelAsync(context, installations);

        Printer printer = NewPrinter(team.Id, name: "Workshop");
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(printer.Uuid, "Workshop", CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeFalse();
        model.StatusMessage.Should().Be("Nothing was removed: firmware is being installed on Workshop. Remove it once the install has finished.");
        result.Should().BeOfType<RedirectToPageResult>().Which.PageName.Should().BeNull("a refusal stays on this page");

        context.ChangeTracker.Clear();
        (await context.Printers.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    /// <summary>
    /// A printer nobody ever named is confirmed by what the page calls it, which is its UUID - the
    /// same string the heading shows.
    /// </summary>
    [Fact]
    public async Task AnUnnamedPrinterIsConfirmedByTheNameThePageShows()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, Team team, _) = await NewModelAsync(context);

        Printer printer = NewPrinter(team.Id);
        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        await model.OnPostRemoveAsync(printer.Uuid, printer.Uuid.ToString(), CancellationToken.None);

        // Assert
        model.StatusSuccess.Should().BeTrue();

        context.ChangeTracker.Clear();
        (await context.Printers.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>A uuid the caller cannot read is a 404 here as much as on the GET.</summary>
    [Fact]
    public async Task RemoveReturnsNotFoundForAnUnknownUuid()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (DetailModel model, _, _, _) = await NewModelAsync(context);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(Guid.NewGuid(), "anything", CancellationToken.None);

        // Assert
        result.Should().BeOfType<NotFoundResult>();
    }
}
