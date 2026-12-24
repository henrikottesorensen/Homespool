using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.PrusaConnect;
using Homespool.Host.Services;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// What an administrator may do to an account, and the two things they may not.
/// </summary>
/// <remarks>
/// <b>The refusals are what this file is for.</b> A service that acted on everything would pass any
/// test asserting that deactivation deactivates, so the guards - an asker who is not an open
/// administrator, and your own account - carry their own tests, and each was checked by removing the
/// guard and watching its tests fail. Between them they are also what keeps one administrator open,
/// which the concurrent-closure test holds them to.
/// </remarks>
public sealed class UserAdministrationTests : IDisposable
{
    private const string Password = "Correct horse battery staple 1"; // betterleaks:allow

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-useradmin-{Guid.NewGuid():N}.db");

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

    [Fact]
    public async Task DeactivatingClosesTheAccountAndTakesItsTokensAndSessionsWithIt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        ApiTokenService tokens = new(context, TimeProvider.System);
        await tokens.CreateAsync(subject.Id, "laptop", [Capability.Print], CancellationToken.None);
        await tokens.CreateAsync(subject.Id, "pi", [Capability.Print], CancellationToken.None);
        UserSessionService sessions = provider.GetRequiredService<UserSessionService>();
        DateTimeOffset tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        await sessions.StartAsync(subject.Id, subject.SecurityStamp!, passkeyCredentialId: null, tomorrow, CancellationToken.None);
        await sessions.StartAsync(admin.Id, admin.SecurityStamp!, passkeyCredentialId: null, tomorrow, CancellationToken.None);
        string stampBefore = subject.SecurityStamp!;

        // Act
        UserAdminResult result = await Administration(context, provider)
            .DeactivateAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        result.Affected.Should().Be(2, "the count is what the page tells the administrator");
        subject.DeactivatedAt.Should().NotBeNull();
        subject.SecurityStamp.Should().NotBe(stampBefore, "the sessions the account already has must end");
        (await tokens.ListAsync(subject.Id, CancellationToken.None)).Should().BeEmpty();
        (await context.UserSessions.AsNoTracking().Select(session => session.UserId).ToListAsync(CancellationToken.None))
            .Should().Equal([admin.Id], "the account's sessions are deleted, not merely left stale, and nobody else's");
    }

    /// <summary>
    /// <b>Closing an account expires the invitations it issued that are still outstanding</b>, both
    /// kinds. Their links were shown to it, and redeeming one asks nothing about who issued it. A used
    /// or already-lapsed invite keeps what it records, and another administrator's are untouched.
    /// </summary>
    [Fact]
    public async Task DeactivatingExpiresTheOutstandingInvitationsTheAccountIssued()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, subject);
        HSUser bystander = await AddUserAsync(users, "bystander@example.com");

        InvitationService invitations = new(context,
                                            new TokenService(),
                                            TestOptions.Snapshot(new InvitationOptions { LifetimeHours = 48 }), TimeProvider.System);
        DateTimeOffset lapsedAt = DateTimeOffset.UtcNow.AddHours(-1);

        (Invitation signup, string signupToken) = await invitations.CreateAsync(
            "new@example.com", teamId: null, invitedBy: subject.Id, expiresAt: null, CancellationToken.None);
        (Invitation recovery, string recoveryToken) = await invitations.CreateRecoveryAsync(
            bystander.Id, bystander.Email!, clearsTwoFactor: false, invitedBy: subject.Id, expiresAt: null, CancellationToken.None);
        (Invitation used, _) = await invitations.CreateAsync(
            "used@example.com", teamId: null, invitedBy: subject.Id, expiresAt: null, CancellationToken.None);
        (await invitations.TryMarkUsedAsync(used, CancellationToken.None)).Should().BeTrue();
        (Invitation lapsed, _) = await invitations.CreateAsync(
            "lapsed@example.com", teamId: null, invitedBy: subject.Id, expiresAt: lapsedAt, CancellationToken.None);
        (Invitation others, string othersToken) = await invitations.CreateAsync(
            "other@example.com", teamId: null, invitedBy: admin.Id, expiresAt: null, CancellationToken.None);
        DateTimeOffset usedExpiry = await ExpiryAsync(context, used);
        DateTimeOffset lapsedExpiry = await ExpiryAsync(context, lapsed);

        // Act
        UserAdminResult result = await Administration(context, provider)
            .DeactivateAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        context.ChangeTracker.Clear();

        (await invitations.ValidateAsync(signup.Uuid, signupToken, [InvitationType.Signup], CancellationToken.None))
            .Should().BeNull("a signup link the closed administrator was shown");
        (await invitations.ValidateAsync(recovery.Uuid, recoveryToken, [InvitationType.Recovery], CancellationToken.None))
            .Should().BeNull("a recovery link for somebody else's account, which the closed administrator was shown");
        (await invitations.ValidateAsync(others.Uuid, othersToken, [InvitationType.Signup], CancellationToken.None))
            .Should().NotBeNull("another administrator's invitation is theirs to keep");

        (await ExpiryAsync(context, used)).Should().Be(usedExpiry, "a used invite has done its work, and its record stays as it was");
        (await ExpiryAsync(context, lapsed)).Should().Be(lapsedExpiry, "one that had already lapsed keeps the expiry it had");
    }

    /// <summary>
    /// <b>A recovery link aimed at a closed account does not come back to life when it reopens.</b>
    /// Redemption refuses it only while the account is closed, so closing expires it; a recovery for
    /// somebody else, from the same administrator, is not the closed account's and stays.
    /// </summary>
    [Fact]
    public async Task ARecoveryForTheClosedAccountStaysDeadWhenItReopens()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        HSUser bystander = await AddUserAsync(users, "bystander@example.com");

        InvitationService invitations = new(context,
                                            new TokenService(),
                                            TestOptions.Snapshot(new InvitationOptions { LifetimeHours = 48 }), TimeProvider.System);

        (Invitation forSubject, string forSubjectToken) = await invitations.CreateRecoveryAsync(
            subject.Id, subject.Email!, clearsTwoFactor: false, invitedBy: admin.Id, expiresAt: null, CancellationToken.None);
        (Invitation forBystander, string forBystanderToken) = await invitations.CreateRecoveryAsync(
            bystander.Id, bystander.Email!, clearsTwoFactor: false, invitedBy: admin.Id, expiresAt: null, CancellationToken.None);

        UserAdministration administration = Administration(context, provider);

        // Act
        (await administration.DeactivateAsync(admin.Id, subject.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        (await administration.ReactivateAsync(admin.Id, subject.Id, CancellationToken.None)).Succeeded.Should().BeTrue();

        // Assert
        context.ChangeTracker.Clear();

        (await invitations.ValidateAsync(forSubject.Uuid, forSubjectToken, [InvitationType.Recovery], CancellationToken.None))
            .Should().BeNull("a link minted before the closure must not hand the reopened account to its holder");
        (await invitations.ValidateAsync(forBystander.Uuid, forBystanderToken, [InvitationType.Recovery], CancellationToken.None))
            .Should().NotBeNull("a recovery for another account is not the closed account's");
    }

    /// <summary>
    /// The whole point of the column: one condition in <see cref="LocalSignInRules.CanSignInAsync"/>,
    /// which every credential scheme in the application asks before it believes anything.
    /// </summary>
    [Fact]
    public async Task ADeactivatedAccountMayNotSignIn()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        LocalSignInRules rules = provider.GetRequiredService<LocalSignInRules>();

        // Act
        SignInRefusal? before = await rules.PreSignInCheckAsync(subject);
        await Administration(context, provider).DeactivateAsync(admin.Id, subject.Id, CancellationToken.None);
        SignInRefusal? after = await rules.PreSignInCheckAsync(subject);

        // Assert
        before.Should().BeNull("the account was confirmed and unlocked");
        after.Should().Be(SignInRefusal.NotAllowed);
    }

    [Fact]
    public async Task AnAdministratorCannotDeactivateTheirOwnAccount()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser other = await AddUserAsync(users, "other@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, other);

        // Act
        UserAdminResult result = await Administration(context, provider)
            .DeactivateAsync(admin.Id, admin.Id, CancellationToken.None);

        // Assert
        result.Refusal.Should().Be(UserAdminRefusal.Self);
        admin.DeactivatedAt.Should().BeNull();
    }

    /// <summary>
    /// An account that does not hold the administrator role is refused every act, whatever it aims
    /// at: the service asks the row rather than trusting its caller to have checked.
    /// </summary>
    [Fact]
    public async Task AnAccountThatIsNotAnAdministratorIsRefusedEveryAct()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser clerk = await AddUserAsync(users, "clerk@example.com");
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        ApiTokenService tokens = new(context, TimeProvider.System);
        await tokens.CreateAsync(subject.Id, "laptop", [Capability.Print], CancellationToken.None);
        UserPasskeyInfo phone = await SeedPasskeyAsync(users, subject, "phone");
        UserAdministration administration = Administration(context, provider);

        // Act
        UserAdminResult[] results =
        [
            await administration.DeactivateAsync(clerk.Id, admin.Id, CancellationToken.None),
            await administration.DeactivateAsync(clerk.Id, subject.Id, CancellationToken.None),
            await administration.ReactivateAsync(clerk.Id, subject.Id, CancellationToken.None),
            await administration.RevokeTokensAsync(clerk.Id, subject.Id, CancellationToken.None),
            await administration.RevokePasskeyAsync(clerk.Id, subject.Id, phone.CredentialId, CancellationToken.None),
            await administration.ClearLockoutAsync(clerk.Id, subject.Id, CancellationToken.None),
        ];

        // Assert
        results.Select(r => r.Refusal).Should().AllBeEquivalentTo(UserAdminRefusal.NotAnAdministrator);
        admin.DeactivatedAt.Should().BeNull("an ordinary account cannot close the administrator");
        subject.DeactivatedAt.Should().BeNull();
        (await tokens.ListAsync(subject.Id, CancellationToken.None)).Should().ContainSingle();
        (await users.GetPasskeysAsync(subject)).Should().ContainSingle();
    }

    /// <summary>
    /// Two administrators closing each other in the same moment, each on its own connection. The
    /// last-administrator answer is true only of the instant it is read, so the act holds the write
    /// lock from that read: the second request reads the first's committed row, one closure lands,
    /// and one administrator is left open rather than none.
    /// </summary>
    [Fact]
    public async Task TwoAdministratorsClosingEachOtherAtOnceLeaveOneOpen()
    {
        // Arrange
        await using HomespoolDbContext seed = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(seed);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser deputy = await AddUserAsync(users, "deputy@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, deputy);

        await using HomespoolDbContext first = await MigratedContextAsync();
        await using HomespoolDbContext second = await MigratedContextAsync();
        (_, _, _, IServiceProvider firstProvider) = IdentityTestHarness.BuildIdentityServices(first);
        (_, _, _, IServiceProvider secondProvider) = IdentityTestHarness.BuildIdentityServices(second);
        using MeetingClock clock = new(parties: 2);
        UserAdministration adminSide = Administration(first, firstProvider, time: clock);
        UserAdministration deputySide = Administration(second, secondProvider, time: clock);

        // Act - on the pool, because this provider completes its awaits synchronously and two calls
        // awaited in turn would run one after the other, overlapping nothing.
        Task<UserAdminResult> adminClosesDeputy = Task.Run(() => adminSide.DeactivateAsync(admin.Id, deputy.Id, CancellationToken.None));
        Task<UserAdminResult> deputyClosesAdmin = Task.Run(() => deputySide.DeactivateAsync(deputy.Id, admin.Id, CancellationToken.None));
        UserAdminResult[] results = await Task.WhenAll(adminClosesDeputy, deputyClosesAdmin);

        // Assert
        results.Count(r => r.Succeeded).Should().Be(1, "whichever commits first closes its subject");
        results.Single(r => !r.Succeeded).Refusal.Should().BeOneOf(
            [UserAdminRefusal.NotAnAdministrator],
            "the other reads the committed closure: it is closed itself, so no longer an administrator");

        await using HomespoolDbContext check = await MigratedContextAsync();
        (await check.Users.CountAsync(u => u.DeactivatedAt == null, TestContext.Current.CancellationToken))
            .Should().Be(1, "one administrator must be left open, never none");
    }

    /// <summary>
    /// A closed administrator's session ends with the account, but the service does not rest on that:
    /// a caller's claims are what it was issued with. The service reads the row, so every act it
    /// offers refuses - reopening themselves, reopening anybody else, and the three that touch an
    /// open account - and the accounts aimed at are exactly as they were.
    /// </summary>
    [Fact]
    public async Task AClosedAdministratorIsRefusedEveryAct()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser deputy = await AddUserAsync(users, "deputy@example.com");
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        HSUser stranger = await AddUserAsync(users, "stranger@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, deputy);
        ApiTokenService tokens = new(context, TimeProvider.System);
        await tokens.CreateAsync(subject.Id, "laptop", [Capability.Print], CancellationToken.None);
        UserPasskeyInfo phone = await SeedPasskeyAsync(users, subject, "phone");
        CapturingEmailSender mail = new();
        UserAdministration administration = Administration(context, provider, mail: mail);

        for (int attempt = 0; attempt < 9; attempt++)
        {
            await users.AccessFailedAsync(subject);
        }

        (await administration.DeactivateAsync(admin.Id, stranger.Id, CancellationToken.None)).Succeeded.Should().BeTrue();
        (await administration.DeactivateAsync(admin.Id, deputy.Id, CancellationToken.None)).Succeeded.Should().BeTrue(
            "two administrators were active, so closing one leaves one");

        // Act
        UserAdminResult reopenSelf = await administration.ReactivateAsync(deputy.Id, deputy.Id, CancellationToken.None);
        UserAdminResult reopenOther = await administration.ReactivateAsync(deputy.Id, stranger.Id, CancellationToken.None);
        UserAdminResult deactivate = await administration.DeactivateAsync(deputy.Id, subject.Id, CancellationToken.None);
        UserAdminResult revoke = await administration.RevokeTokensAsync(deputy.Id, subject.Id, CancellationToken.None);
        UserAdminResult passkey = await administration.RevokePasskeyAsync(deputy.Id, subject.Id, phone.CredentialId, CancellationToken.None);
        UserAdminResult lockout = await administration.ClearLockoutAsync(deputy.Id, subject.Id, CancellationToken.None);

        // Assert
        reopenSelf.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        reopenOther.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        deactivate.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        revoke.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        passkey.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        lockout.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        deputy.DeactivatedAt.Should().NotBeNull("the closed administrator stays closed");
        stranger.DeactivatedAt.Should().NotBeNull();
        subject.DeactivatedAt.Should().BeNull();
        (await tokens.ListAsync(subject.Id, CancellationToken.None)).Should().ContainSingle();
        (await users.GetPasskeysAsync(subject)).Should().ContainSingle();
        (await users.IsLockedOutAsync(subject)).Should().BeTrue();
        mail.SentEmails.Should().BeEmpty();
    }

    /// <summary>
    /// An administrator id that names no row is refused the way a closed one is, rather than being
    /// taken on trust because nothing contradicts it.
    /// </summary>
    [Fact]
    public async Task AnAdministratorIdThatNamesNoAccountIsRefused()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser subject = await AddUserAsync(users, "subject@example.com");

        // Act
        UserAdminResult result = await Administration(context, provider)
            .DeactivateAsync(9999, subject.Id, CancellationToken.None);

        // Assert
        result.Refusal.Should().Be(UserAdminRefusal.NotAnAdministrator);
        subject.DeactivatedAt.Should().BeNull();
    }

    [Fact]
    public async Task ReactivatingReopensTheAccountAndDoesNotBringItsTokensBack()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        ApiTokenService tokens = new(context, TimeProvider.System);
        await tokens.CreateAsync(subject.Id, "laptop", [Capability.Print], CancellationToken.None);
        UserAdministration administration = Administration(context, provider);
        await administration.DeactivateAsync(admin.Id, subject.Id, CancellationToken.None);

        // Act
        UserAdminResult result = await administration.ReactivateAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        subject.DeactivatedAt.Should().BeNull();
        (await provider.GetRequiredService<LocalSignInRules>().PreSignInCheckAsync(subject)).Should().BeNull();
        (await tokens.ListAsync(subject.Id, CancellationToken.None))
            .Should().BeEmpty("a reopened account must not silently hand a compromise back its credentials");
    }

    [Fact]
    public async Task RevokingTokensTakesEveryOneOfThemAndLeavesOtherAccountsAlone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        HSUser bystander = await AddUserAsync(users, "bystander@example.com");
        ApiTokenService tokens = new(context, TimeProvider.System);
        await tokens.CreateAsync(subject.Id, "laptop", [Capability.Print], CancellationToken.None);
        await tokens.CreateAsync(bystander.Id, "theirs", [Capability.Print], CancellationToken.None);

        // Act
        UserAdminResult result = await Administration(context, provider)
            .RevokeTokensAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Affected.Should().Be(1);
        (await tokens.ListAsync(subject.Id, CancellationToken.None)).Should().BeEmpty();
        (await tokens.ListAsync(bystander.Id, CancellationToken.None)).Should().ContainSingle();
        subject.DeactivatedAt.Should().BeNull("revoking tokens is not closing the account");
    }

    [Fact]
    public async Task RevokingAPasskeyTakesThatOneLeavesTheRestAndSaysWhoDidIt()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        UserPasskeyInfo phone = await SeedPasskeyAsync(users, subject, "phone");
        UserPasskeyInfo laptop = await SeedPasskeyAsync(users, subject, "laptop");
        FakeLogger<UserAdministration> logger = new();

        // Act
        UserAdminResult result = await Administration(context, provider, logger)
            .RevokePasskeyAsync(admin.Id, subject.Id, phone.CredentialId, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        result.Affected.Should().Be(1, "the count is what tells the page it was revoked rather than already gone");
        (await users.GetPasskeysAsync(subject)).Should().ContainSingle().Which.CredentialId.Should().Equal(laptop.CredentialId);

        FakeLogRecord record = logger.Collector.GetSnapshot().Should().ContainSingle().Subject;
        record.Level.Should().Be(LogLevel.Warning);
        record.StructuredState.Should().Contain(property => property.Key == "AdministratorId" && property.Value == admin.Id.ToString(CultureInfo.InvariantCulture));
        record.StructuredState.Should().Contain(property => property.Key == "UserId" && property.Value == subject.Id.ToString(CultureInfo.InvariantCulture));
        record.StructuredState.Should().Contain(property => property.Key == "PasskeyName" && property.Value == "phone");
    }

    /// <summary>The owner is told, since the administrator is not the only person who can reach this screen with a session.</summary>
    [Fact]
    public async Task RevokingAPasskeyMailsItsOwner()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        UserPasskeyInfo phone = await SeedPasskeyAsync(users, subject, "phone");
        CapturingEmailSender mail = new();

        // Act
        await Administration(context, provider, mail: mail)
            .RevokePasskeyAsync(admin.Id, subject.Id, phone.CredentialId, CancellationToken.None);

        // Assert
        (string email, string subject, string body) sent = mail.SentEmails.Should().ContainSingle().Subject;
        sent.email.Should().Be("subject@example.com");
        sent.subject.Should().Be("An administrator removed a passkey from your Homespool account");
        sent.body.Should().NotContain("phone", "the name is the person's own, and the mail does not repeat it");
    }

    /// <summary>
    /// A credential id names one passkey anywhere, so the account in the request is what stops an
    /// administrator on one account's page revoking a passkey that belongs to another.
    /// </summary>
    [Fact]
    public async Task RevokingAnotherAccountsPasskeyThroughThisAccountRevokesNothing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        HSUser bystander = await AddUserAsync(users, "bystander@example.com");
        UserPasskeyInfo theirs = await SeedPasskeyAsync(users, bystander, "theirs");
        FakeLogger<UserAdministration> logger = new();
        CapturingEmailSender mail = new();

        // Act
        UserAdminResult result = await Administration(context, provider, logger, mail)
            .RevokePasskeyAsync(admin.Id, subject.Id, theirs.CredentialId, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue("already gone is not a refusal");
        result.Affected.Should().Be(0);
        (await users.GetPasskeysAsync(bystander)).Should().ContainSingle();
        logger.Collector.GetSnapshot().Should().BeEmpty("nothing was revoked");
        mail.SentEmails.Should().BeEmpty("and nobody's passkey changed");
    }

    [Fact]
    public async Task AnAdministratorCannotRevokeTheirOwnPasskey()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        UserPasskeyInfo phone = await SeedPasskeyAsync(users, admin, "phone");
        CapturingEmailSender mail = new();

        // Act
        UserAdminResult result = await Administration(context, provider, mail: mail)
            .RevokePasskeyAsync(admin.Id, admin.Id, phone.CredentialId, CancellationToken.None);

        // Assert
        result.Refusal.Should().Be(UserAdminRefusal.Self);
        (await users.GetPasskeysAsync(admin)).Should().ContainSingle();
        mail.SentEmails.Should().BeEmpty();
    }

    /// <summary>
    /// Both halves of being held out: the lockout a wrong password builds, and the backoffs a flood
    /// of reset mail builds - which the account's owner cannot clear by succeeding at anything.
    /// </summary>
    [Fact]
    public async Task ClearingTheLockoutLiftsTheLockoutAndEveryBackoff()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");
        AttemptLimiter limiter = provider.GetRequiredService<AttemptLimiter>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        for (int attempt = 0; attempt < 9; attempt++)
        {
            await limiter.RecordFailedAttemptAsync(subject.Id, LimitedAction.ClaimPrinter, now, CancellationToken.None);
            await users.AccessFailedAsync(subject);
        }

        (await users.IsLockedOutAsync(subject)).Should().BeTrue("the fixture has to reach the state being cleared");
        (await limiter.RemainingLockoutAsync(subject.Id, LimitedAction.ClaimPrinter, now, CancellationToken.None))
            .Should().NotBeNull();

        // Act
        UserAdminResult result = await Administration(context, provider)
            .ClearLockoutAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        result.Affected.Should().Be(1, "one backoff row was standing");
        (await users.IsLockedOutAsync(subject)).Should().BeFalse();
        subject.AccessFailedCount.Should().Be(0);
        (await limiter.RemainingLockoutAsync(subject.Id, LimitedAction.ClaimPrinter, now, CancellationToken.None))
            .Should().BeNull();
    }

    /// <summary>
    /// A wrong password counted after the administrator's copy of the account was loaded, which the
    /// clear must still clear. Saving that copy loses it one of two ways: a copy that already read
    /// zero has nothing to save and the clear reports success over a standing count; a copy that read
    /// a count is saved under a stamp the counted failure has moved, and is refused with an exception.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ClearingTheLockoutClearsAFailureCountedSinceTheAccountWasLoaded(int failuresTheCopyHasSeen)
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        HSUser subject = await AddUserAsync(users, "subject@example.com");

        for (int failure = 0; failure < failuresTheCopyHasSeen; failure++)
        {
            (await users.AccessFailedAsync(subject)).Succeeded.Should().BeTrue();
        }

        // Counted through another context, as a parallel request would, under this context's copy.
        await using HomespoolDbContext elsewhere = await MigratedContextAsync();
        (UserManager<HSUser> elsewhereUsers, _, _, _) = IdentityTestHarness.BuildIdentityServices(elsewhere);
        HSUser counted = await elsewhereUsers.FindByIdAsync(subject.Id.ToString(CultureInfo.InvariantCulture)) ??
                         throw new InvalidOperationException("added above");
        (await elsewhereUsers.AccessFailedAsync(counted)).Succeeded.Should().BeTrue();

        // Act
        UserAdminResult result = await Administration(context, provider)
            .ClearLockoutAsync(admin.Id, subject.Id, CancellationToken.None);

        // Assert
        result.Succeeded.Should().BeTrue();
        (await context.Users.AsNoTracking().Where(u => u.Id == subject.Id).Select(u => u.AccessFailedCount)
                      .SingleAsync(TestContext.Current.CancellationToken))
            .Should().Be(0);
        subject.AccessFailedCount.Should().Be(0, "the copy this context holds says what was stored");
    }

    [Fact]
    public async Task ActingOnAnAccountThatIsNotThereRefusesRatherThanThrows()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(context);
        HSUser admin = await AddUserAsync(users, "admin@example.com");
        await IdentityTestHarness.MakeAdministratorAsync(provider, users, admin);
        UserAdministration administration = Administration(context, provider);

        // Act
        UserAdminResult deactivate = await administration.DeactivateAsync(admin.Id, 9999, CancellationToken.None);
        UserAdminResult revoke = await administration.RevokeTokensAsync(admin.Id, 9999, CancellationToken.None);
        UserAdminResult lockout = await administration.ClearLockoutAsync(admin.Id, 9999, CancellationToken.None);
        UserAdminResult passkey = await administration.RevokePasskeyAsync(admin.Id, 9999, [1, 2, 3], CancellationToken.None);

        // Assert
        deactivate.Refusal.Should().Be(UserAdminRefusal.NoSuchAccount);
        revoke.Refusal.Should().Be(UserAdminRefusal.NoSuchAccount);
        lockout.Refusal.Should().Be(UserAdminRefusal.NoSuchAccount);
        passkey.Refusal.Should().Be(UserAdminRefusal.NoSuchAccount);
    }

    private static UserAdministration Administration(HomespoolDbContext context,
                                                     IServiceProvider provider,
                                                     ILogger<UserAdministration>? logger = null,
                                                     CapturingEmailSender? mail = null,
                                                     TimeProvider? time = null)
    {
        return new UserAdministration(context,
                                      new ApiTokenService(context, TimeProvider.System),
                                      provider.GetRequiredService<UserSessionService>(),
                                      TestNotificationDestinations.Over(context),
                                      provider.GetRequiredService<AttemptLimiter>(),
                                      new UnitOfWork(context),
                                      time ?? TimeProvider.System,
                                      (mail ?? new CapturingEmailSender()).Notices(),
                                      logger ?? NullLogger<UserAdministration>.Instance);
    }

    private static Task<DateTimeOffset> ExpiryAsync(HomespoolDbContext context, Invitation invitation)
    {
        return context.Invitations
                      .AsNoTracking()
                      .Where(stored => stored.Id == invitation.Id)
                      .Select(stored => stored.ExpiresAt)
                      .SingleAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<HSUser> AddUserAsync(UserManager<HSUser> users, string email)
    {
        HSUser user = new(IdentityTestHarness.UsernameFor(email))
        {
            Email = email,
            EmailConfirmed = true,
        };

        IdentityResult created = await users.CreateAsync(user, Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Description)));

        return user;
    }

    private static async Task<UserPasskeyInfo> SeedPasskeyAsync(UserManager<HSUser> users, HSUser user, string name)
    {
        UserPasskeyInfo passkey = new(
            credentialId: Guid.NewGuid().ToByteArray(),
            publicKey: [1, 2, 3],
            createdAt: DateTimeOffset.UtcNow,
            signCount: 0,
            transports: null,
            isUserVerified: true,
            isBackupEligible: false,
            isBackedUp: false,
            attestationObject: [],
            clientDataJson: [])
        {
            Name = name,
        };

        (await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded.Should().BeTrue();

        return passkey;
    }

    /// <summary>
    /// A clock that every request reads only after its checks have passed, which makes it the one
    /// place two requests can be held at the same point. Each read announces its arrival and waits
    /// a second for the other party. Held by the write lock, the other never arrives inside that
    /// second and the read times out - the transaction's own serialisation is what the wait shows.
    /// Reads that happen to overlap, as they can without the lock, both arrive, both proceed, and
    /// both close their subject.
    /// </summary>
    private sealed class MeetingClock : TimeProvider, IDisposable
    {
        private readonly CountdownEvent _arrivals;

        public MeetingClock(int parties)
        {
            _arrivals = new CountdownEvent(parties);
        }

        public override DateTimeOffset GetUtcNow()
        {
            _arrivals.Signal();
            _arrivals.Wait(TimeSpan.FromSeconds(1));

            return DateTimeOffset.UtcNow;
        }

        public void Dispose()
        {
            _arrivals.Dispose();
        }
    }

    private async Task<HomespoolDbContext> MigratedContextAsync()
    {
        DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                       .UseSqlite($"Data Source={_databasePath}")
                                                       .Options;

        HomespoolDbContext context = new(options);
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        return context;
    }
}
