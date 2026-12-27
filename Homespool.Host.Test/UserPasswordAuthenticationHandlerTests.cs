using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

using AwesomeAssertions;

using Duende.IdentityModel;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// The password scheme: what it makes of a presented credential, which it refuses and why, and what it counts
/// toward the lockout - the framework's own rules, now in a handler a page can ask for by name.
/// </summary>
/// <remarks>
/// <b>The refusals are the tests that matter.</b> Each was checked by mutation: skipping the
/// pre-sign-in check, not counting a wrong password, or resetting the count regardless of an owed
/// second factor each turns its own tests red and nothing else.
/// </remarks>
public sealed class UserPasswordAuthenticationHandlerTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-userpw-{Guid.NewGuid():N}.db");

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

    private static UserPasswordCredential Credential(string? login, string? password)
    {
        return new UserPasswordCredential(login, password);
    }

    /// <summary>
    /// An account named <c>scope</c> that the user validators now refuse, through no change of its
    /// own: another account was renamed past the manager to the same word in Cyrillic, and the
    /// lookalike check refuses both.
    /// </summary>
    /// <remarks>
    /// Shown by running the validators themselves. A save no longer runs them unless the name or the
    /// address changed, so an ordinary update of this account succeeds - which is what lets the counter
    /// tests below count and reset through the framework's own methods.
    /// </remarks>
    private static async Task<HSUser> RefusedByTheUserValidatorsAsync(LocalSchemeRig rig)
    {
        HSUser user = await rig.AddUserAsync("scope@example.com");
        HSUser other = await rig.AddUserAsync("other@example.com");

        other.UserName = "ѕсоре";
        other.NormalizedUserName = other.UserName.ToUpperInvariant();
        await rig.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        IdentityResult[] validated = await Task.WhenAll(rig.Users.UserValidators.Select(validator => validator.ValidateAsync(rig.Users, user)));
        validated.SelectMany(result => result.Errors).Should().Contain(error => error.Code == "UserNameLooksLikeAnother",
                                                                       "the account must be one the validators refuse");

        return user;
    }

    /// <summary>
    /// The failed count and lockout end as stored. The rig's context is shared and tracks the account,
    /// so asking the manager would answer with whatever was set in memory, saved or not.
    /// </summary>
    private static async Task<(int count, DateTimeOffset? lockoutEnd)> StoredLockoutAsync(LocalSchemeRig rig, HSUser user)
    {
        var stored = await rig.Context.Users.AsNoTracking()
                              .Where(u => u.Id == user.Id)
                              .Select(u => new { u.AccessFailedCount, u.LockoutEnd })
                              .SingleAsync(TestContext.Current.CancellationToken);

        return (stored.AccessFailedCount, stored.LockoutEnd);
    }

    [Fact]
    public async Task ARequestWithNothingPresentedYieldsNoResult()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword);

        result.None.Should().BeTrue("no credential was presented, so the scheme has nothing to say");
    }

    [Fact]
    public async Task HalfACredentialIsRefusedRatherThanIgnored()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", null));

        result.Succeeded.Should().BeFalse();
        result.None.Should().BeFalse("a credential was presented, so this is a refusal");
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("owner@example.com")]
    [InlineData("OWNER@EXAMPLE.COM")]
    public async Task AGoodPasswordAuthenticatesByUsernameOrAddress(string login)
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential(login, LocalSchemeRig.Password));

        result.Succeeded.Should().BeTrue(result.Failure?.Message);
        result.Ticket!.AuthenticationScheme.Should().Be(Schemes.UserPassword);
        ClaimsPrincipal principal = result.Principal!;
        principal.FindFirstValue(JwtClaimTypes.Subject).Should().Be(user.Id.ToString());
        principal.FindFirstValue(JwtClaimTypes.AuthenticationMethod).Should().Be(UserPasswordAuthenticationHandler.AuthenticationMethod);
    }

    [Fact]
    public async Task AnUnknownLoginIsRefusedLikeAWrongPassword()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        await rig.AddUserAsync("owner@example.com");

        AuthenticateResult unknown = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("nobody", LocalSchemeRig.Password));
        AuthenticateResult wrong = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow

        unknown.Succeeded.Should().BeFalse();
        wrong.Succeeded.Should().BeFalse();
        unknown.Refusal().Should().Be(SignInRefusal.Invalid);
        wrong.Refusal().Should().Be(SignInRefusal.Invalid);
        unknown.Failure!.Message.Should().Be(wrong.Failure!.Message, "the form must not say which identifiers exist");
    }

    /// <summary>
    /// Longer than any username or address an account can hold, and not ASCII: the framework's
    /// normalizer refuses to normalise that since 10.0.16 and throws, which would have been a 500.
    /// </summary>
    [Fact]
    public async Task AnOverlongLoginIsRefusedLikeAnUnknownOne()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        await rig.AddUserAsync("owner@example.com");

        AuthenticateResult overlong = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential(new string('é', 300), LocalSchemeRig.Password));
        AuthenticateResult unknown = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("nobody", LocalSchemeRig.Password));

        overlong.Succeeded.Should().BeFalse();
        overlong.Refusal().Should().Be(SignInRefusal.Invalid);
        overlong.Failure!.Message.Should().Be(unknown.Failure!.Message);
    }

    [Fact]
    public async Task AWrongPasswordCountsTowardTheLockoutAndEnoughOfThemLockOut()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        int allowed = rig.Users.Options.Lockout.MaxFailedAccessAttempts;

        AuthenticateResult last = AuthenticateResult.NoResult();

        for (int i = 0; i < allowed; i += 1)
        {
            last = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow
        }

        AuthenticateResult right = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        (await rig.Users.IsLockedOutAsync(user)).Should().BeTrue();
        (await rig.Users.GetAccessFailedCountAsync(user)).Should().Be(0, "the store resets the count when it starts a lockout");
        last.Refusal().Should().Be(SignInRefusal.LockedOut, "the attempt that reached the limit reports the lockout it caused");
        right.Succeeded.Should().BeFalse("a locked-out account is refused before its password is even compared");
        right.Refusal().Should().Be(SignInRefusal.LockedOut);
    }

    /// <summary>
    /// A lockout is imposed and checked on the injected clock, and ends when that clock passes its
    /// end. The clock starts years behind the real one, so a lockout reckoned or checked against the
    /// wall clock would either never start or never end.
    /// </summary>
    [Fact]
    public async Task ALockoutRunsOnTheInjectedClock()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath, services => services.AddSingleton<TimeProvider>(clock));
        HSUser user = await rig.AddUserAsync("owner@example.com");
        int allowed = rig.Users.Options.Lockout.MaxFailedAccessAttempts;

        for (int i = 0; i < allowed; i += 1)
        {
            await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow
        }

        AuthenticateResult whileLocked = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        (await rig.Users.IsLockedOutAsync(user)).Should().BeTrue("the lockout has only just been imposed");
        whileLocked.Refusal().Should().Be(SignInRefusal.LockedOut);

        clock.Advance(rig.Users.Options.Lockout.DefaultLockoutTimeSpan + TimeSpan.FromSeconds(1));

        AuthenticateResult afterwards = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        (await rig.Users.IsLockedOutAsync(user)).Should().BeFalse("the injected clock has passed the lockout's end");
        afterwards.Succeeded.Should().BeTrue();
    }

    /// <summary>
    /// <see cref="UserManager{TUser}.AccessFailedAsync"/> reckons the lockout it imposes from the same
    /// injected clock <see cref="UserManager{TUser}.IsLockedOutAsync"/> checks it against.
    /// </summary>
    [Fact]
    public async Task AccessFailedAsyncImposesItsLockoutOnTheInjectedClock()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath, services => services.AddSingleton<TimeProvider>(clock));
        HSUser user = await rig.AddUserAsync("owner@example.com");

        for (int i = 0; i < rig.Users.Options.Lockout.MaxFailedAccessAttempts; i += 1)
        {
            (await rig.Users.AccessFailedAsync(user)).Succeeded.Should().BeTrue();
        }

        (await rig.Users.GetLockoutEndDateAsync(user)).Should().Be(clock.GetUtcNow() + rig.Users.Options.Lockout.DefaultLockoutTimeSpan);
        (await rig.Users.IsLockedOutAsync(user)).Should().BeTrue();
    }

    [Fact]
    public async Task ARightPasswordResetsTheFailedCountWhenNoSecondFactorIsOwed()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");

        await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow
        await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        (await rig.Users.GetAccessFailedCountAsync(user)).Should().Be(0);
    }

    /// <summary>
    /// The framework's quirk, kept on purpose: while the account still owes a code, a right password
    /// leaves the count standing, or an attacker holding the password would have it reset before
    /// every run at the code. A remembered machine owes no code, so it resets.
    /// </summary>
    [Fact]
    public async Task ARightPasswordLeavesTheFailedCountStandingWhileACodeIsStillOwed()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        await rig.EnableAuthenticatorAsync(user);

        await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow
        AuthenticateResult owing = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));
        int standing = await rig.Users.GetAccessFailedCountAsync(user);

        string remembered = await rig.RememberedMachineCookieAsync(user);
        AuthenticateResult rememberedResult = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(remembered), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        owing.Succeeded.Should().BeTrue();
        standing.Should().Be(1, "the code's own scheme resets it when the code is right");
        rememberedResult.Succeeded.Should().BeTrue();
        (await rig.Users.GetAccessFailedCountAsync(user)).Should().Be(0, "a remembered machine owes no code");
    }

    /// <summary>
    /// Two-factor switched on with nothing to answer it with owes no code: the login page signs the
    /// account straight in, so no code's scheme will ever clear the count and the password has to.
    /// </summary>
    /// <remarks>
    /// Confirmation is not required here because a confirmed address is itself a provider, so an account
    /// without one is refused before its password is compared wherever confirmation is required.
    /// </remarks>
    [Fact]
    public async Task ARightPasswordResetsTheFailedCountWhenNoProviderCanAnswerForACode()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(
            _databasePath,
            services => services.Configure<IdentityOptions>(options => options.SignIn.RequireConfirmedAccount = false));
        HSUser user = await rig.AddUserAsync("owner@example.com", confirmed: false);
        (await rig.Users.SetTwoFactorEnabledAsync(user, true)).Succeeded.Should().BeTrue();

        await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", "not it")); // betterleaks:allow
        int counted = await rig.Users.GetAccessFailedCountAsync(user);
        AuthenticateResult right = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        (await rig.Users.GetValidTwoFactorProvidersAsync(user)).Should().BeEmpty();
        counted.Should().Be(1);
        right.Succeeded.Should().BeTrue(right.Failure?.Message);
        (await rig.Users.GetAccessFailedCountAsync(user)).Should().Be(0);
    }

    [Fact]
    public async Task AnUnconfirmedAccountIsNotAllowedEvenWithTheRightPassword()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        await rig.AddUserAsync("owner@example.com", confirmed: false);

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        result.Succeeded.Should().BeFalse();
        result.Refusal().Should().Be(SignInRefusal.NotAllowed);
    }

    [Fact]
    public async Task AChallengeAnswers401WithoutRedirecting()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        DefaultHttpContext request = rig.NewRequest();

        await request.ChallengeAsync(Schemes.UserPassword);

        request.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        request.Response.Headers.Location.ToString().Should().BeEmpty("the login page is where a password is asked for, and nothing routes there through this scheme");
    }

    // ---------- an account the user validators refuse ----------
    [Fact]
    public async Task AnAccountTheUserValidatorsRefuseStillLocksOut()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await RefusedByTheUserValidatorsAsync(rig);
        int allowed = rig.Users.Options.Lockout.MaxFailedAccessAttempts;

        AuthenticateResult last = AuthenticateResult.NoResult();

        for (int i = 0; i < allowed; i += 1)
        {
            last = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("scope", "not it")); // betterleaks:allow
        }

        (int _, DateTimeOffset? lockoutEnd) = await StoredLockoutAsync(rig, user);

        lockoutEnd.Should().NotBeNull("the lockout has to reach the database, where the next request reads it")
                  .And.BeAfter(DateTimeOffset.UtcNow);
        last.Refusal().Should().Be(SignInRefusal.LockedOut, "the attempt that reached the limit reports the lockout it caused");
    }

    /// <summary>
    /// The other half: once a wrong password is counted, the right one has a count to reset, and a
    /// reset that ran the validators would refuse the owner their own password.
    /// </summary>
    [Fact]
    public async Task AnAccountTheUserValidatorsRefuseStillSignsInAfterAWrongPassword()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await RefusedByTheUserValidatorsAsync(rig);

        await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("scope", "not it")); // betterleaks:allow
        (int counted, DateTimeOffset? _) = await StoredLockoutAsync(rig, user);

        AuthenticateResult right = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("scope", LocalSchemeRig.Password));
        (int reset, DateTimeOffset? _) = await StoredLockoutAsync(rig, user);

        counted.Should().Be(1);
        right.Succeeded.Should().BeTrue();
        reset.Should().Be(0);
    }

    // ---------- the step-up ----------
    [Fact]
    public async Task AStepUpChecksThePasswordAgainstTheSignedInAccount()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        string session = await rig.SessionCookieAsync(user);

        AuthenticateResult right = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(session), Schemes.UserPassword, new PasswordCredential(LocalSchemeRig.Password));
        AuthenticateResult wrong = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(session), Schemes.UserPassword, new PasswordCredential("not it")); // betterleaks:allow

        right.Succeeded.Should().BeTrue(right.Failure?.Message);
        right.Principal!.FindFirstValue(JwtClaimTypes.Subject).Should().Be(user.Id.ToString());
        wrong.Succeeded.Should().BeFalse();
        wrong.Refusal().Should().Be(SignInRefusal.Invalid);
        (await rig.Users.GetAccessFailedCountAsync(user)).Should().Be(0, "a wrong step-up backs off the step-up, never the account");
    }

    [Fact]
    public async Task AStepUpWithNobodySignedInIsRefusedUnread()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        await rig.AddUserAsync("owner@example.com");

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, new PasswordCredential(LocalSchemeRig.Password));

        result.Succeeded.Should().BeFalse("a password alone names nobody, and no session does either");
        result.None.Should().BeFalse();
    }

    [Fact]
    public async Task ALoginAndAStepUpTogetherAreRefused()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        HSUser other = await rig.AddUserAsync("other@example.com");

        AuthenticateResult result = await LocalSchemeRig.AuthenticateAsync(
            rig.NewRequest(await rig.SessionCookieAsync(user)),
            Schemes.UserPassword,
            Credential(other.UserName, LocalSchemeRig.Password),
            new PasswordCredential(LocalSchemeRig.Password));

        result.Succeeded.Should().BeFalse("one call, one account: another account's login has no place in a step-up");
    }

    /// <summary>
    /// The step-up's counter is its own: enough wrong passwords back the step-up off, with the wait
    /// on the refusal, while the account is not locked out and signs in as before. A session holder
    /// guessing at a step-up cannot lock the owner out.
    /// </summary>
    [Fact]
    public async Task EnoughWrongStepUpsBackOffTheStepUpAndNothingElse()
    {
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        string session = await rig.SessionCookieAsync(user);
        int allowed = new AttemptLimitOptions().MaxFailedAttempts;

        // The allowance, and one past it: the backoff starts on the failure that exceeds it.
        for (int i = 0; i <= allowed; i += 1)
        {
            await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(session), Schemes.UserPassword, new PasswordCredential("not it")); // betterleaks:allow
        }

        AuthenticateResult backedOff = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(session), Schemes.UserPassword, new PasswordCredential(LocalSchemeRig.Password));
        AuthenticateResult login = await LocalSchemeRig.AuthenticateAsync(rig.NewRequest(), Schemes.UserPassword, Credential("owner", LocalSchemeRig.Password));

        backedOff.Succeeded.Should().BeFalse("the step-up is backed off before the password is compared");
        backedOff.Refusal().Should().Be(SignInRefusal.LockedOut);
        backedOff.RetryAfter().Should().NotBeNull().And.BeGreaterThan(TimeSpan.Zero, "the page says how long");
        (await rig.Users.IsLockedOutAsync(user)).Should().BeFalse("the account itself is untouched");
        login.Succeeded.Should().BeTrue("signing in still works, which is how the owner takes a session back");
    }
}
