using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using Homespool.Data;
using Homespool.Host.Authorisation;
using Homespool.Host.Exceptions;
using Homespool.Host.Services;
using Homespool.Host.Telemetry;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// <see cref="PrinterQueryService"/> - team-permission-checked reads and edits of a printer for the
/// app-facing <c>GET/PATCH /api/v1/printers</c> surface.
/// </summary>
/// <remarks>
/// Run against real SQLite rather than the in-memory provider, matching the other phase-1.5 service
/// tests in this project.
/// </remarks>
[SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
                 Justification = "TestTelemetryContext.For builds a second context over the same SQLite file the " +
                                 "test already owns and deletes in Dispose. EF opens and closes the connection per " +
                                 "query, so nothing is held between them, and a per-call context is what keeps each " +
                                 "read free of another one's change tracking.")]
public sealed class PrinterQueryServiceTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"ps-printerquery-{Guid.NewGuid():N}.db");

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

    private static async Task<TeamMember> AddTeamAsync(HomespoolDbContext context,
                                                       long userId,
                                                       IReadOnlyList<Capability> capabilities)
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

    private static async Task<Printer> AddPrinterAsync(HomespoolDbContext context,
                                                       int teamId,
                                                       string? name = null,
                                                       string? location = null)
    {
        Printer printer = new()
        {
            Uuid = Guid.NewGuid(),
            Type = PrinterType.PrusaConnect,
            TeamId = teamId,
            Name = name,
            Location = location,
            Status = PrinterStatus.Unknown,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        context.Printers.Add(printer);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return printer;
    }

    // ---------- ListPrintersForUserAsync ----------

    /// <summary>
    /// <b>A listing obeys the credential as well as the membership.</b> Listing cannot go through
    /// <c>PrinterAccessService</c> - it answers about one printer at a time - so the scope has to be
    /// applied by <c>TeamCapabilityLookup</c>, and a scoped token that cannot view a printer must not
    /// be handed one in a list.
    /// </summary>
    [Fact]
    public async Task ListPrintersForUserAsyncReturnsNothingToACredentialThatCannotView()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        await AddPrinterAsync(context, membership.TeamId);

        // The membership sees everything; the credential named only the queue.
        Caller scoped = TestCallers.Scoped(1, Capability.ViewQueue);

        // Act
        IReadOnlyList<Printer> printers =
            await new PrinterQueryService(context, TestTelemetryContext.For(context),
                                          new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                          new TeamCapabilityLookup(context),
                                          TimeProvider.System)
                .ListPrintersForUserAsync(scoped, CancellationToken.None);

        // Assert
        printers.Should().BeEmpty("a scope that never named ViewPrinter cannot be shown printers");
    }

    /// <summary>
    /// A listing refuses a closed account as the single-printer check does. It goes through
    /// <c>TeamCapabilityLookup</c> rather than <c>PrinterAccessService</c>, so it needs the rule of
    /// its own.
    /// </summary>
    [Fact]
    public async Task ListPrintersForUserAsyncReturnsNothingToAClosedAccount()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        await AddPrinterAsync(context, membership.TeamId);

        HSUser account = await context.Users.SingleAsync(user => user.Id == 1, TestContext.Current.CancellationToken);
        account.DeactivatedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IReadOnlyList<Printer> printers =
            await new PrinterQueryService(context, TestTelemetryContext.For(context),
                                          new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                          new TeamCapabilityLookup(context),
                                          TimeProvider.System)
                .ListPrintersForUserAsync(Caller.Unscoped(1), CancellationToken.None);

        // Assert
        printers.Should().BeEmpty("the membership is still listed, and grants nothing");
    }

    [Fact]
    public async Task ListPrintersForUserAsyncReturnsOnlyPrintersOnReadableTeams()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember readable = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer visible = await AddPrinterAsync(context, readable.TeamId);

        TeamMember unreadable = await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);
        await AddPrinterAsync(context, unreadable.TeamId);

        // Act
        IReadOnlyList<Printer> printers =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System).ListPrintersForUserAsync(
                TestCallers.Scoped(1, Capability.ViewPrinter), CancellationToken.None);

        // Assert
        printers.Select(p => p.Id).Should().ContainSingle().Which.Should().Be(visible.Id);
    }

    /// <summary>A membership without <c>ViewPrinter</c> doesn't surface that team's printers.</summary>
    [Fact]
    public async Task ListPrintersForUserAsyncExcludesTeamsWithoutViewPrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember noRead = await AddTeamAsync(context, userId: 1, [Capability.Print, Capability.ControlPrinter, Capability.ManagePrinter, Capability.ManageCamera]);
        await AddPrinterAsync(context, noRead.TeamId);

        // Act
        IReadOnlyList<Printer> printers =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System).ListPrintersForUserAsync(
                Caller.Unscoped(1), CancellationToken.None);

        // Assert
        printers.Should().BeEmpty();
    }

    // ---------- GetPrinterForUserAsync ----------

    /// <summary>A printer on a readable team is returned by its uuid.</summary>
    [Fact]
    public async Task GetPrinterForUserAsyncReturnsThePrinterWhenTheCallerCanReadItsTeam()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "MK4");

        // Act
        Printer? found =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System).GetPrinterForUserAsync(
                printer.Uuid, TestCallers.Scoped(1, Capability.ViewPrinter), CancellationToken.None);

        // Assert
        found.Should().NotBeNull();
        found!.Name.Should().Be("MK4");
    }

    /// <summary>
    /// A printer on a team the caller isn't a member of comes back null - identical to an unknown
    /// uuid, so a 404 never confirms the printer exists on someone else's team.
    /// </summary>
    [Fact]
    public async Task GetPrinterForUserAsyncReturnsNullWhenTheCallerIsNotOnItsTeam()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember someoneElses = await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, someoneElses.TeamId);

        // Act
        Printer? found =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System).GetPrinterForUserAsync(
                printer.Uuid, Caller.Unscoped(1), CancellationToken.None);

        // Assert
        found.Should().BeNull();
    }

    /// <summary>An unknown uuid returns null rather than throwing.</summary>
    [Fact]
    public async Task GetPrinterForUserAsyncReturnsNullForAnUnknownUuid()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        // Act
        Printer? found =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System).GetPrinterForUserAsync(
                Guid.NewGuid(), TestCallers.Scoped(1, Capability.ViewPrinter), CancellationToken.None);

        // Assert
        found.Should().BeNull();
    }

    // ---------- The credential's refusal on single-printer reads ----------

    /// <summary>
    /// <b>A scope without <c>ViewPrinter</c> is refused out loud, not hidden.</b> These reads filter
    /// on the teams the caller may view, which for such a scope is none - so without the check ahead
    /// of the query the refusal came back as <see langword="null"/>, a 404 for a token its holder
    /// could simply replace. A UUID naming nothing is refused the same way, so it confirms nothing.
    /// </summary>
    [Fact]
    public async Task GetPrinterWithStateForUserAsyncRefusesACredentialThatCannotView()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterQueryService service = NewService(context);
        Caller scoped = TestCallers.Scoped(1, Capability.ViewQueue);

        // Act & Assert
        await FluentActions
              .Awaiting(() => service.GetPrinterWithStateForUserAsync(printer.Uuid, scoped, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>("the membership sees it; the credential never named ViewPrinter");

        await FluentActions
              .Awaiting(() => service.GetPrinterWithStateForUserAsync(Guid.NewGuid(), scoped, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>("and a UUID naming nothing answers the same way");
    }

    /// <summary>As <see cref="GetPrinterWithStateForUserAsyncRefusesACredentialThatCannotView"/>, for the detail page.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncRefusesACredentialThatCannotView()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterQueryService service = NewService(context);
        Caller scoped = TestCallers.Scoped(1, Capability.ViewQueue);

        // Act & Assert
        await FluentActions
              .Awaiting(() => service.GetPrinterStatisticsForUserAsync(printer.Uuid, scoped, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>();

        await FluentActions
              .Awaiting(() => service.GetPrinterStatisticsForUserAsync(Guid.NewGuid(), scoped, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>();
    }

    /// <summary>As <see cref="GetPrinterWithStateForUserAsyncRefusesACredentialThatCannotView"/>, for the temperature graph.</summary>
    [Fact]
    public async Task GetTemperatureSeriesAsyncRefusesACredentialThatCannotView()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        PrinterQueryService service = NewService(context);
        Caller scoped = TestCallers.Scoped(1, Capability.ViewQueue);
        DateTimeOffset to = DateTimeOffset.UtcNow;
        DateTimeOffset from = to.AddHours(-1);

        // Act & Assert
        await FluentActions
              .Awaiting(() => service.GetTemperatureSeriesAsync(printer.Uuid, scoped, from, to, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>();

        await FluentActions
              .Awaiting(() => service.GetTemperatureSeriesAsync(Guid.NewGuid(), scoped, from, to, CancellationToken.None))
              .Should()
              .ThrowAsync<CredentialScopeDeniedException>();
    }

    private static PrinterQueryService NewService(HomespoolDbContext context)
    {
        return new PrinterQueryService(context, TestTelemetryContext.For(context),
                                       new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance),
                                       new TeamCapabilityLookup(context),
                                       TimeProvider.System);
    }

    // ---------- UpdatePrinterAsync ----------

    /// <summary>A caller with <c>ManagePrinter</c> can rename and relocate a printer on their team.</summary>
    [Fact]
    public async Task UpdatePrinterAsyncAppliesNameAndLocationWhenTheCallerMayManageThePrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Old name", location: "Old location");

        // Act
        PrinterWithState? updated = await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), "New name", "New location",
                                CancellationToken.None);

        // Assert
        updated.Should().NotBeNull();
        updated!.Printer.Name.Should().Be("New name");
        updated.Printer.Location.Should().Be("New location");

        Printer stored = await context.Printers.SingleAsync(p => p.Id == printer.Id, TestContext.Current.CancellationToken);
        stored.Name.Should().Be("New name");
        stored.Location.Should().Be("New location");
    }

    /// <summary>
    /// A caller who can read but not manage the team is rejected with the access-denied exception,
    /// not treated as if the printer didn't exist - reaching this branch already proves they can see it.
    /// </summary>
    [Fact]
    public async Task UpdatePrinterAsyncThrowsWhenTheCallerCanReadButNotManage()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Operator);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        // Act
        Func<Task> update = () => new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, Caller.Unscoped(1), "New name", null, CancellationToken.None);

        // Assert
        await update.Should().ThrowAsync<TeamAccessDeniedException>();
    }

    /// <summary>
    /// A caller with no membership on the printer's team at all gets null, not the access-denied
    /// exception - the same "doesn't leak existence" rule
    /// <see cref="PrinterQueryService.GetPrinterForUserAsync"/> follows.
    /// </summary>
    [Fact]
    public async Task UpdatePrinterAsyncReturnsNullWhenTheCallerIsNotOnItsTeam()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember someoneElses = await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, someoneElses.TeamId);

        // Act
        PrinterWithState? updated = await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, Caller.Unscoped(1), "New name", null, CancellationToken.None);

        // Assert
        updated.Should().BeNull();
    }

    /// <summary>An unknown uuid returns null rather than throwing.</summary>
    [Fact]
    public async Task UpdatePrinterAsyncReturnsNullForAnUnknownUuid()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        // Act
        PrinterWithState? updated = await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(Guid.NewGuid(), TestCallers.Scoped(1, Capability.ManagePrinter), "New name", null,
                                CancellationToken.None);

        // Assert
        updated.Should().BeNull();
    }

    /// <summary>A change stamps UpdatedAt.</summary>
    [Fact]
    public async Task UpdatePrinterAsyncRefreshesUpdatedAt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Old name");
        printer.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        DateTimeOffset before = DateTimeOffset.UtcNow;

        // Act
        PrinterWithState? updated = await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), "New name", Field<string?>.Absent,
                                CancellationToken.None);

        // Assert
        updated!.Printer.UpdatedAt.Should().BeOnOrAfter(before.AddSeconds(-1));
    }

    /// <summary>
    /// A field the patch leaves out keeps its value - renaming a printer does not wipe its location.
    /// </summary>
    [Fact]
    public async Task UpdatePrinterAsyncLeavesAnAbsentFieldAlone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Old name", location: "Old location");

        // Act
        await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), Field<string?>.Absent, "New location",
                                CancellationToken.None);

        // Assert
        Printer stored = await context.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id, TestContext.Current.CancellationToken);
        stored.Name.Should().Be("Old name");
        stored.Location.Should().Be("New location");
    }

    /// <summary>A present null clears the field, and only that field.</summary>
    [Fact]
    public async Task UpdatePrinterAsyncClearsAPresentNull()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Old name", location: "Old location");

        // Act
        await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
            .UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), Field<string?>.Absent, Field<string?>.Null,
                                CancellationToken.None);

        // Assert
        Printer stored = await context.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id, TestContext.Current.CancellationToken);
        stored.Name.Should().Be("Old name");
        stored.Location.Should().BeNull();
    }

    /// <summary>A patch that changes nothing - empty, or restating the stored values - leaves UpdatedAt alone.</summary>
    [Fact]
    public async Task UpdatePrinterAsyncDoesNotStampUpdatedAtWhenNothingChanges()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId, name: "Same name", location: "Same location");
        DateTimeOffset stamped = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        printer.UpdatedAt = stamped;
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrinterQueryService service = new(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System);

        // Act
        await service.UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), Field<string?>.Absent, Field<string?>.Absent,
                                         CancellationToken.None);
        await service.UpdatePrinterAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ManagePrinter), "Same name", "Same location",
                                         CancellationToken.None);

        // Assert
        Printer stored = await context.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id, TestContext.Current.CancellationToken);
        stored.UpdatedAt.Should().Be(stamped);
    }

    // ---------- GetPrinterStatisticsForUserAsync ----------

    /// <summary>Unknown uuid returns null, same as GetPrinterForUserAsync.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncReturnsNullForAnUnknownUuid()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        // Act
        PrinterStatistics? statistics =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
                .GetPrinterStatisticsForUserAsync(Guid.NewGuid(), TestCallers.Scoped(1, Capability.ViewPrinter),
                                                  CancellationToken.None);

        // Assert
        statistics.Should().BeNull();
    }

    /// <summary>A printer on a team the caller isn't a member of returns null - the same
    /// "doesn't leak existence" rule GetPrinterForUserAsync follows.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncReturnsNullWhenTheCallerIsNotOnItsTeam()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember someoneElses = await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, someoneElses.TeamId);

        // Act
        PrinterStatistics? statistics =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
                .GetPrinterStatisticsForUserAsync(printer.Uuid, Caller.Unscoped(1), CancellationToken.None);

        // Assert
        statistics.Should().BeNull();
    }

    /// <summary>A membership without <c>ViewPrinter</c> is treated the same as no membership at all.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncReturnsNullWithoutViewPrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember noRead = await AddTeamAsync(context, userId: 1, [Capability.Print, Capability.ControlPrinter, Capability.ManagePrinter, Capability.ManageCamera]);
        Printer printer = await AddPrinterAsync(context, noRead.TeamId);

        // Act
        PrinterStatistics? statistics =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
                .GetPrinterStatisticsForUserAsync(printer.Uuid, Caller.Unscoped(1), CancellationToken.None);

        // Assert
        statistics.Should().BeNull();
    }

    /// <summary>A printer with no telemetry yet returns a null live state, not an exception.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncReturnsNoLiveStateForAPrinterWithNoTelemetryYet()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        // Act
        PrinterStatistics? statistics =
            await new PrinterQueryService(context, TestTelemetryContext.For(context), new PrinterAccessService(context, NullLogger<PrinterAccessService>.Instance), new TeamCapabilityLookup(context), TimeProvider.System)
                .GetPrinterStatisticsForUserAsync(printer.Uuid, TestCallers.Scoped(1, Capability.ViewPrinter),
                                                  CancellationToken.None);

        // Assert
        statistics.Should().NotBeNull();
        statistics!.LiveState.Should().BeNull();
    }

    /// <summary>The live state comes with the printer.</summary>
    [Fact]
    public async Task GetPrinterStatisticsForUserAsyncReturnsTheLiveState()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);

        context.PrinterLiveStates.Add(new PrinterLiveState
        {
            PrinterId = printer.Id,
            LastSeenAt = DateTimeOffset.UtcNow,
            Status = PrinterStatus.Printing,
            Progress = 42,
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        PrinterStatistics? statistics =
            await NewService(context).GetPrinterStatisticsForUserAsync(printer.Uuid,
                                                                      TestCallers.Scoped(1, Capability.ViewPrinter),
                                                                      CancellationToken.None);

        // Assert
        statistics.Should().NotBeNull();
        statistics!.Printer.Id.Should().Be(printer.Id);
        statistics.LiveState!.Progress.Should().Be(42);
    }

    // ---------- GetRecentEventsForUserAsync ----------

    /// <summary>Newest first, of this printer alone, and no more than the page lists.</summary>
    [Fact]
    public async Task GetRecentEventsForUserAsyncReturnsTheNewestTwentyOfThisPrinterFirst()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember membership = await AddTeamAsync(context, userId: 1, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, membership.TeamId);
        Printer another = await AddPrinterAsync(context, membership.TeamId);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        for (int i = 0; i < 25; i++)
        {
            context.PrinterEvents.Add(NewEvent(printer.Id, now.AddSeconds(-i), $"{i} seconds ago"));
        }

        context.PrinterEvents.Add(NewEvent(another.Id, now.AddMinutes(1), "another printer's"));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        IReadOnlyList<PrinterEvent>? events =
            await NewService(context).GetRecentEventsForUserAsync(printer.Uuid,
                                                                 TestCallers.Scoped(1, Capability.ViewPrinter),
                                                                 CancellationToken.None);

        // Assert
        events.Should().NotBeNull();
        events!.Select(printerEvent => printerEvent.Reason)
               .Should().Equal(Enumerable.Range(0, 20).Select(i => $"{i} seconds ago"));
    }

    /// <summary>
    /// A printer the caller may not read answers as one that does not exist, and a credential that
    /// cannot view printers is refused before anything is looked up.
    /// </summary>
    [Fact]
    public async Task GetRecentEventsForUserAsyncTellsNothingToACallerWhoCannotSeeThePrinter()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        TeamMember someoneElses = await AddTeamAsync(context, userId: 2, CapabilityPresets.Manager);
        Printer printer = await AddPrinterAsync(context, someoneElses.TeamId);

        context.PrinterEvents.Add(NewEvent(printer.Id, DateTimeOffset.UtcNow, "theirs"));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        PrinterQueryService service = NewService(context);
        Caller viewing = TestCallers.Scoped(1, Capability.ViewPrinter);

        // Act and assert
        (await service.GetRecentEventsForUserAsync(printer.Uuid, viewing, CancellationToken.None)).Should().BeNull();
        (await service.GetRecentEventsForUserAsync(Guid.NewGuid(), viewing, CancellationToken.None)).Should().BeNull();

        await service.Awaiting(it => it.GetRecentEventsForUserAsync(printer.Uuid,
                                                                    TestCallers.Scoped(2, Capability.ViewQueue),
                                                                    CancellationToken.None))
                     .Should().ThrowAsync<CredentialScopeDeniedException>();
    }

    private static PrinterEvent NewEvent(int printerId, DateTimeOffset at, string reason)
    {
        return new PrinterEvent
        {
            PrinterId = printerId,
            Timestamp = at,
            EventType = PrinterEventType.Info,
            Status = PrinterStatus.Idle,
            Reason = reason,
        };
    }
}
