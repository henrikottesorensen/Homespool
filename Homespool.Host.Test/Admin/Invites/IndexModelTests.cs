using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Pages.Admin.Invites;
using Homespool.Host.PrusaConnect;
using Homespool.Model;
using Homespool.Model.Entities;

using StatusKind = Homespool.Host.Pages.StatusKind;

namespace Homespool.Host.Test;

/// <summary>
/// The admin invitation list: status/target display and the revoke action.
/// </summary>
public sealed class IndexModelTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"ps-invite-index-{Guid.NewGuid():N}.db");

    /// <summary>
    /// Years behind the real clock, so a status read from the wall clock instead would call every
    /// invite in these tests expired.
    /// </summary>
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static InvitationService NewInvitationService(HomespoolDbContext context)
    {
        return new(context, new TokenService(), TestOptions.Snapshot(new InvitationOptions()), TimeProvider.System);
    }

    private IndexModel NewModel(HomespoolDbContext context)
    {
        return new(NewInvitationService(context), new TeamService(context), _clock, TestLocaliser.Shared());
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

    // ---------- StatusOf ----------

    /// <summary>Used, expired and outstanding are each derived from the invite's own timestamps.</summary>
    [Fact]
    public void StatusOfReportsUsedWhenUsedAtIsSet()
    {
        // Arrange
        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = _clock.GetUtcNow(),
            ExpiresAt = _clock.GetUtcNow().AddHours(1),
            UsedAt = _clock.GetUtcNow(),
        };

        using HomespoolDbContext context = NewContext();

        // Assert
        NewModel(context).StatusOf(invitation).Should().Be("Used");
    }

    [Fact]
    public void StatusOfReportsExpiredWhenPastExpiryAndUnused()
    {
        // Arrange
        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = _clock.GetUtcNow().AddHours(-2),
            ExpiresAt = _clock.GetUtcNow().AddHours(-1),
        };

        using HomespoolDbContext context = NewContext();

        // Assert
        NewModel(context).StatusOf(invitation).Should().Be("Expired");
    }

    [Fact]
    public void StatusOfReportsOutstandingWhenUnusedAndNotYetExpired()
    {
        // Arrange
        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = _clock.GetUtcNow(),
            ExpiresAt = _clock.GetUtcNow().AddHours(1),
        };

        using HomespoolDbContext context = NewContext();

        // Assert
        NewModel(context).StatusOf(invitation).Should().Be("Outstanding");
    }

    // ---------- TargetOf ----------

    /// <summary>A new-account invite (no team) reads as "New account".</summary>
    [Fact]
    public async Task TargetOfReportsNewAccountWhenNoTeamIsBound()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        IndexModel model = NewModel(context);
        await model.OnGetAsync(CancellationToken.None);

        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            TeamId = null,
        };

        // Assert
        model.TargetOf(invitation).Should().Be("New account");
    }

    /// <summary>A team-bound invite resolves to that team's name, once OnGetAsync has loaded team names.</summary>
    [Fact]
    public async Task TargetOfReportsTheBoundTeamsName()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();

        Team team = new() { Name = "Print Squad", CreatedBy = 1, CreatedAt = DateTimeOffset.UtcNow };
        context.Teams.Add(team);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        IndexModel model = NewModel(context);
        await model.OnGetAsync(CancellationToken.None);

        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            TeamId = team.Id,
        };

        // Assert
        model.TargetOf(invitation).Should().Be("Print Squad");
    }

    /// <summary>A team id that no longer resolves falls back to a numbered placeholder rather than throwing.</summary>
    [Fact]
    public async Task TargetOfFallsBackToANumberedPlaceholderForAnUnknownTeam()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        IndexModel model = NewModel(context);
        await model.OnGetAsync(CancellationToken.None);

        Invitation invitation = new()
        {
            HashedToken = "irrelevant",
            Type = InvitationType.Signup,
            Email = "invitee@example.com",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            TeamId = 999,
        };

        // Assert
        model.TargetOf(invitation).Should().Be("Team #999");
    }

    // ---------- OnGetAsync ----------

    /// <summary>The list loads every invitation, newest first, matching the service.</summary>
    [Fact]
    public async Task OnGetAsyncPopulatesInvitationsNewestFirst()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        InvitationService invitationService = NewInvitationService(context);

        (Invitation first, _) = await invitationService.CreateAsync("first@example.com", null, 1, null, CancellationToken.None);
        first.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        (Invitation second, _) = await invitationService.CreateAsync("second@example.com", null, 1, null, CancellationToken.None);

        IndexModel model = new(invitationService, new TeamService(context), TimeProvider.System, TestLocaliser.Shared());

        // Act
        await model.OnGetAsync(CancellationToken.None);

        // Assert
        model.Invitations.Select(i => i.Id).Should().ContainInOrder(second.Id, first.Id);
    }

    // ---------- OnPostRevokeAsync ----------

    /// <summary>Revoking sets the status message and redirects back to the list.</summary>
    [Fact]
    public async Task OnPostRevokeAsyncRevokesAndRedirectsWithAStatusMessage()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        InvitationService invitationService = NewInvitationService(context);

        (Invitation invitation, string plaintext) = await invitationService.CreateAsync(
            "invitee@example.com", null, 1, null, CancellationToken.None);

        IndexModel model = new(invitationService, new TeamService(context), TimeProvider.System, TestLocaliser.Shared());

        // Act
        IActionResult result = await model.OnPostRevokeAsync(invitation.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        model.StatusMessage.Should().Be("Invitation revoked.");
        model.StatusMessageKind.Should().Be(StatusKind.Success);

        (await invitationService.ValidateAsync(invitation.Uuid, plaintext, [InvitationType.Signup], CancellationToken.None)).Should()
            .BeNull("revoking soft-expires the invite");
    }

    /// <summary>
    /// An administrator who pressed revoke on an invite that had just been accepted is told so, rather
    /// than that it was revoked: there is an account they may now want to look at.
    /// </summary>
    [Fact]
    public async Task OnPostRevokeAsyncSaysSoWhenTheInviteHadAlreadyBeenUsed()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        InvitationService invitationService = NewInvitationService(context);

        (Invitation invitation, string plaintext) = await invitationService.CreateAsync(
            "invitee@example.com", null, 1, null, CancellationToken.None);
        Invitation accepted = (await invitationService.ValidateAsync(invitation.Uuid, plaintext, [InvitationType.Signup], CancellationToken.None))!;
        (await invitationService.TryMarkUsedAsync(accepted, CancellationToken.None)).Should().BeTrue();

        IndexModel model = new(invitationService, new TeamService(context), TimeProvider.System, TestLocaliser.Shared());

        // Act
        IActionResult result = await model.OnPostRevokeAsync(invitation.Uuid, CancellationToken.None);

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        model.StatusMessage.Should().Be("Nothing was revoked: the invitation has already been used or has expired.");
        model.StatusMessageKind.Should().Be(StatusKind.Warning);
    }
}
