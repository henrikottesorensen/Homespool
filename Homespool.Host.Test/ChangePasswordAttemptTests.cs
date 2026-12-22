using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Localisation;
using Homespool.Host.Pages.Account.Manage;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// The current password on the change page is a step-up: a wrong one is counted against the account's
/// step-up backoff, a backed-off account is refused before anything is compared, and the account
/// lockout is never touched.
/// </summary>
/// <remarks>
/// <b>The page asks for no recent proof because the current password is the proof</b>, so an
/// uncounted comparison would let whoever holds the session guess at it at request rate. The backed-off
/// case posts the <i>right</i> password, because a refusal that only ever met wrong ones would pass
/// just as well if the page compared first and refused second. A recent passkey proof stands in for
/// the current password, and the tests of it are mostly of what does not: another kind of proof, and a
/// wrong password typed beside a right one.
/// </remarks>
public sealed class ChangePasswordAttemptTests : IDisposable
{
    private const string NewPassword = "Different horse battery staple 2"; // betterleaks:allow

    private readonly CapturingEmailSender _mail = new();
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-pwattempt-{Guid.NewGuid():N}.db");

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
    public async Task AWrongCurrentPasswordIsCountedAgainstTheStepUpAndNotTheLockout()
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel model = await PageAsync(rig, user, "not the password");

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>();
        model.ModelState[string.Empty]!.Errors.Should().ContainSingle(e => e.ErrorMessage == "That is not your password.");
        (await StepUpFailuresAsync(model, user)).Should().Be(1);
        (await rig.Users.GetAccessFailedCountAsync(user))
            .Should().Be(0, "a session holder guessing here must not be able to lock the owner out of signing in");
    }

    [Fact]
    public async Task ABackedOffAccountIsRefusedEvenTheRightPassword()
    {
        // Arrange - the allowance and one past it, since the backoff starts on the failure that
        // exceeds it.
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");

        for (int attempt = 0; attempt <= new AttemptLimitOptions().MaxFailedAttempts; attempt += 1)
        {
            await (await PageAsync(rig, user, "not the password")).OnPostAsync();
        }

        ChangePasswordModel model = await PageAsync(rig, user, LocalSchemeRig.Password);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>();
        model.ModelState[string.Empty]!.Errors
             .Should().ContainSingle(e => e.ErrorMessage.StartsWith("Too many wrong passwords.", StringComparison.Ordinal));
        (await rig.Users.CheckPasswordAsync(user, LocalSchemeRig.Password))
            .Should().BeTrue("a refused change leaves the password as it was");
        (await rig.Users.IsLockedOutAsync(user))
            .Should().BeFalse("the backoff is the step-up's own, so the owner can still sign in");
    }

    [Fact]
    public async Task TheRightCurrentPasswordChangesItAndClearsTheCount()
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        await (await PageAsync(rig, user, "not the password")).OnPostAsync();

        ChangePasswordModel model = await PageAsync(rig, user, LocalSchemeRig.Password);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.Users.CheckPasswordAsync(user, NewPassword)).Should().BeTrue();
        (await StepUpFailuresAsync(model, user)).Should().Be(0, "a right step-up clears the step-up backoff");
    }

    /// <summary>The way back for somebody signed in by passkey who no longer knows the password.</summary>
    [Fact]
    public async Task APasskeyProofStandsInForTheCurrentPassword()
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel model = await PageAsync(rig, user, string.Empty, PasskeyAuthenticationHandler.AuthenticationMethod);
        AsUnfilled(model);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.Users.CheckPasswordAsync(user, NewPassword)).Should().BeTrue();
    }

    /// <summary>
    /// Only a passkey stands in. A password proof is live for minutes after somebody types it on
    /// another page, and taking that one would leave this page asking for nothing meanwhile.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(UserPasswordAuthenticationHandler.AuthenticationMethod)]
    [InlineData(RecentProof.ProviderMethod)]
    public async Task NoOtherProofStandsInForTheCurrentPassword(string? provedBy)
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel model = await PageAsync(rig, user, string.Empty, provedBy);
        AsUnfilled(model);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>();
        model.ProvedByPasskey.Should().BeFalse("the page is rendered again asking for the current password");
        (await rig.Users.CheckPasswordAsync(user, LocalSchemeRig.Password)).Should().BeTrue("the password must not have changed");
    }

    /// <summary>A form opened before the proof still posts the current password, and a wrong one is not waved through.</summary>
    [Fact]
    public async Task AWrongCurrentPasswordIsRefusedWhateverTheSessionHasProved()
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel model = await PageAsync(rig, user, "not the password", PasskeyAuthenticationHandler.AuthenticationMethod);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>();
        (await StepUpFailuresAsync(model, user)).Should().Be(1);
        (await rig.Users.CheckPasswordAsync(user, LocalSchemeRig.Password)).Should().BeTrue();
    }

    /// <summary>Whoever changed it may not be the owner, whichever of the two they proved it with.</summary>
    [Theory]
    [InlineData(LocalSchemeRig.Password, null)]
    [InlineData("", PasskeyAuthenticationHandler.AuthenticationMethod)]
    public async Task TheOwnerIsToldThatThePasswordChanged(string currentPassword, string? provedBy)
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel model = await PageAsync(rig, user, currentPassword, provedBy);

        // Act
        await model.OnPostAsync();

        // Assert
        (string email, string subject, string body) sent = _mail.SentEmails.Should().ContainSingle().Subject;
        sent.email.Should().Be("owner@homespool.example.net");
        sent.subject.Should().Be("The password for your Homespool account was changed");
    }

    /// <summary>A passkey proof outlives its use, so without the wait a loop would mail the owner at request rate.</summary>
    [Fact]
    public async Task ASecondChangeInsideTheCooldownIsRefusedAndNotMailed()
    {
        // Arrange
        const string SecondPassword = "Yet another horse battery staple 3"; // betterleaks:allow
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        await (await PageAsync(rig, user, LocalSchemeRig.Password)).OnPostAsync();
        ChangePasswordModel model = await PageAsync(rig, user, NewPassword, newPassword: SecondPassword);

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>();
        model.ModelState[string.Empty]!.Errors.Should().ContainSingle(e => e.ErrorMessage.StartsWith("You recently changed how you sign in.", StringComparison.Ordinal));
        (await rig.Users.CheckPasswordAsync(user, NewPassword)).Should().BeTrue("the refused change must not have landed");
        _mail.SentEmails.Should().ContainSingle("only the change that happened is told of");
    }

    /// <summary>A new password the rules turn down changed nothing, so it is neither told of nor waited for.</summary>
    [Fact]
    public async Task ARefusedNewPasswordTellsNobodyAndCostsNoWait()
    {
        // Arrange
        await using LocalSchemeRig rig = await LocalSchemeRig.CreateAsync(_databasePath);
        HSUser user = await rig.AddUserAsync("owner@homespool.example.net");
        ChangePasswordModel weak = await PageAsync(rig, user, LocalSchemeRig.Password, newPassword: "a");

        // Act
        IActionResult refused = await weak.OnPostAsync();
        int toldOfTheRefusal = _mail.SentEmails.Count;
        IActionResult corrected = await (await PageAsync(rig, user, LocalSchemeRig.Password)).OnPostAsync();

        // Assert
        refused.Should().BeOfType<PageResult>();
        toldOfTheRefusal.Should().Be(0);
        corrected.Should().BeOfType<RedirectToPageResult>();
    }

    /// <summary>What binding records when the current password was not posted, which a page built by hand has not been through.</summary>
    private static void AsUnfilled(ChangePasswordModel model)
    {
        model.ModelState.AddModelError("Input.OldPassword", "required");
    }

    /// <summary>
    /// The page over a request of its own, signed in as <paramref name="user"/> and posting
    /// <paramref name="currentPassword"/>, in a session proved by <paramref name="provedBy"/> when one is
    /// given: a scope per request, since a handler instance remembers the request it first authenticated.
    /// </summary>
    private async Task<ChangePasswordModel> PageAsync(LocalSchemeRig rig, HSUser user, string currentPassword, string? provedBy = null, string newPassword = NewPassword)
    {
        string session = await rig.SessionCookieAsync(user);
        DefaultHttpContext request = await SignedInAsync(rig, session);

        if (provedBy is not null)
        {
            request.RequestServices.GetRequiredService<RecentProof>().Grant(request, user.Id, provedBy);
            string proof = request.Response.Headers.SetCookie.Single(value => value!.StartsWith("Homespool.RecentProof=", StringComparison.Ordinal))!;
            request = await SignedInAsync(rig, session, proof[..proof.IndexOf(';', StringComparison.Ordinal)]);
        }

        IServiceProvider services = request.RequestServices;

        return new ChangePasswordModel(services.GetRequiredService<UserManager<HSUser>>(),
                                       services.GetRequiredService<LocalSignIn>(),
                                       services.GetRequiredService<StepUpGate>(),
                                       new StepUpText(TestLocaliser.Shared()),
                                       services.GetRequiredService<RecentProof>(),
                                       _mail.Notices(),
                                       CapturingEmailSender.Limit(services),
                                       services.GetRequiredService<IOptionsMonitor<PasskeyAuthenticationOptions>>(),
                                       TestLocaliser.Shared(),
                                       NullLogger<ChangePasswordModel>.Instance)
        {
            PageContext = IdentityTestHarness.NewPageContext(request),
            Input = new ChangePasswordModel.InputModel
            {
                OldPassword = currentPassword,
                NewPassword = newPassword,
                ConfirmPassword = newPassword,
            },
        };
    }

    /// <summary>A request carrying <paramref name="cookies"/>, with the session's own principal on it as the pipeline would leave it.</summary>
    private static async Task<DefaultHttpContext> SignedInAsync(LocalSchemeRig rig, params string[] cookies)
    {
        DefaultHttpContext request = rig.NewRequest(cookies);
        request.User = (await request.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Principal!;

        return request;
    }

    /// <summary>The step-up failures counted against <paramref name="user"/>, read from the database; zero when there is no row.</summary>
    private static async Task<int> StepUpFailuresAsync(PageModel model, HSUser user)
    {
        HomespoolDbContext context = model.HttpContext.RequestServices.GetRequiredService<HomespoolDbContext>();

        return await context.UserActionAttempts
                            .AsNoTracking()
                            .Where(attempt => attempt.UserId == user.Id && attempt.Action == LimitedAction.StepUp)
                            .Select(attempt => attempt.FailedCount)
                            .SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }
}
