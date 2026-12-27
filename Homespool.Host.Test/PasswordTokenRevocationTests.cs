using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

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
using Homespool.Host.Pages.Account;
using Homespool.Host.Pages.Account.Manage;
using Homespool.Host.Services;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// Which password path takes an account's personal access tokens and notification destinations with
/// it: the emailed reset link does, and the signed-in change page deliberately does not.
/// </summary>
/// <remarks>
/// <para>
/// <b>The asymmetry is the subject of this file.</b> Reaching the change page takes the current
/// password inside a live session, so it is somebody rotating a credential they hold, and breaking
/// every script they run is a poor answer to routine hygiene. The reset link is where somebody
/// locked out of a compromised account arrives, and there a token the attacker minted, or a browser
/// they subscribed, is exactly what has to go.
/// </para>
/// <para>
/// <b>The failure cases carry the weight on the reset path.</b> An implementation that revoked
/// before verifying the code would pass a happy-path test while letting anyone who can reach the
/// form - which is anyone - destroy the tokens of any address they can guess. The transaction is
/// what makes that impossible rather than merely unlikely.
/// </para>
/// </remarks>
public sealed class PasswordTokenRevocationTests : IDisposable
{
    private const string OldPassword = "Correct-Horse-Battery-Staple-1!";
    private const string NewPassword = "Different-Horse-Battery-Staple-2!";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-pwrevoke-{Guid.NewGuid():N}.db");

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

    private static async Task<HSUser> AddUserWithPasswordAsync(UserManager<HSUser> users, string email)
    {
        HSUser user = new(IdentityTestHarness.UsernameFor(email))
        {
            Email = email,
            EmailConfirmed = true,
        };

        IdentityResult created = await users.CreateAsync(user, OldPassword);
        created.Succeeded.Should().BeTrue("account creation is setup for these tests, not what they verify");

        return user;
    }

    // ---------- the signed-in change page ----------

    /// <summary>
    /// A rotation from inside a session leaves the account's tokens working and its browsers
    /// subscribed, and says nothing about either - there is nothing to report, and a message about
    /// tokens would suggest otherwise.
    /// </summary>
    [Fact]
    public async Task ChangingAPasswordLeavesTheAccountsTokensAndBrowsersAlone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, LocalSignIn signIn, DefaultHttpContext httpContext, _) =
            IdentityTestHarness.BuildIdentityServices(context);

        HSUser user = await AddUserWithPasswordAsync(users, "changer@example.com");
        IdentityTestHarness.SignInAsPrincipal(httpContext, user);

        ApiTokenService tokens = new(context, TimeProvider.System);
        (_, string first) = await tokens.CreateAsync(user.Id, "laptop", CapabilitySet.Everything, CancellationToken.None);
        await tokens.CreateAsync(user.Id, "ci", CapabilitySet.Everything, CancellationToken.None);
        await TestNotificationDestinations.AddBrowserAsync(context, user.Id, "phone");

        ChangePasswordModel model = new(users, signIn,
                                        httpContext.RequestServices.GetRequiredService<StepUpGate>(),
                                        new StepUpText(TestLocaliser.Shared()),
                                        httpContext.RequestServices.GetRequiredService<RecentProof>(),
                                        new CapturingEmailSender().Notices(),
                                        CapturingEmailSender.Limit(httpContext.RequestServices),
                                        httpContext.RequestServices.GetRequiredService<IOptionsMonitor<PasskeyAuthenticationOptions>>(),
                                        TestLocaliser.Shared(),
                                        NullLogger<ChangePasswordModel>.Instance)
        {
            PageContext = IdentityTestHarness.NewPageContext(httpContext),
            Input = new ChangePasswordModel.InputModel
            {
                OldPassword = OldPassword,
                NewPassword = NewPassword,
                ConfirmPassword = NewPassword,
            },
        };

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await users.CheckPasswordAsync(user, NewPassword)).Should().BeTrue("the password did change");

        (await context.ApiTokens.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
        (await tokens.FindByCredentialAsync(first, CancellationToken.None)).Should().NotBeNull(
            "a token that no longer authenticates has been revoked, whatever the row count says");
        (await context.NotificationDestinations.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);

        model.StatusMessage.Should().Be("Your password has been changed.");
    }

    /// <summary>
    /// A wrong current password changes nothing - not the password, and not anything else on the
    /// account either.
    /// </summary>
    [Fact]
    public async Task AFailedPasswordChangeChangesNothing()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, LocalSignIn signIn, DefaultHttpContext httpContext, _) =
            IdentityTestHarness.BuildIdentityServices(context);

        HSUser user = await AddUserWithPasswordAsync(users, "wrongpass@example.com");
        IdentityTestHarness.SignInAsPrincipal(httpContext, user);

        ApiTokenService tokens = new(context, TimeProvider.System);
        (_, string plaintext) = await tokens.CreateAsync(user.Id, "laptop", CapabilitySet.Everything, CancellationToken.None);

        ChangePasswordModel model = new(users, signIn,
                                        httpContext.RequestServices.GetRequiredService<StepUpGate>(),
                                        new StepUpText(TestLocaliser.Shared()),
                                        httpContext.RequestServices.GetRequiredService<RecentProof>(),
                                        new CapturingEmailSender().Notices(),
                                        CapturingEmailSender.Limit(httpContext.RequestServices),
                                        httpContext.RequestServices.GetRequiredService<IOptionsMonitor<PasskeyAuthenticationOptions>>(),
                                        TestLocaliser.Shared(),
                                        NullLogger<ChangePasswordModel>.Instance)
        {
            PageContext = IdentityTestHarness.NewPageContext(httpContext),
            Input = new ChangePasswordModel.InputModel
            {
                OldPassword = "not-the-current-password",
                NewPassword = NewPassword,
                ConfirmPassword = NewPassword,
            },
        };

        // Act
        IActionResult result = await model.OnPostAsync();

        // Assert
        result.Should().BeOfType<PageResult>("the change was rejected");
        (await tokens.FindByCredentialAsync(plaintext, CancellationToken.None)).Should().NotBeNull();

        (await users.CheckPasswordAsync(user, OldPassword)).Should().BeTrue("the password must not have changed either");
    }

    // ---------- the emailed reset link ----------

    /// <summary>
    /// The path that matters most: recovering a compromised account by email link revokes whatever
    /// the attacker minted while they held it, and unsubscribes whatever browser they added - and
    /// nobody else's.
    /// </summary>
    [Fact]
    public async Task ResettingAPasswordRevokesTheAccountsTokensAndBrowsers()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, DefaultHttpContext httpContext, _) =
            IdentityTestHarness.BuildIdentityServices(context);

        HSUser user = await AddUserWithPasswordAsync(users, "resetter@example.com");

        ApiTokenService tokens = new(context, TimeProvider.System);
        (_, string plaintext) = await tokens.CreateAsync(user.Id, "attacker's", CapabilitySet.Everything, CancellationToken.None);
        await TestNotificationDestinations.AddBrowserAsync(context, user.Id, "attacker's");

        HSUser bystander = await AddUserWithPasswordAsync(users, "bystander@example.com");
        Guid bystanders = await TestNotificationDestinations.AddBrowserAsync(context, bystander.Id, "phone");

        ResetPasswordModel model = new(users, tokens, TestNotificationDestinations.Over(context), new UnitOfWork(context),
                                       TestLocaliser.Shared(),
                                       NullLogger<ResetPasswordModel>.Instance)
        {
            PageContext = IdentityTestHarness.NewPageContext(httpContext),
            Input = new ResetPasswordModel.InputModel
            {
                Email = "resetter@example.com",
                Password = NewPassword,
                ConfirmPassword = NewPassword,
                Code = await users.GeneratePasswordResetTokenAsync(user),
            },
        };

        // Act
        IActionResult result = await model.OnPostAsync(CancellationToken.None);

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await tokens.FindByCredentialAsync(plaintext, CancellationToken.None)).Should().BeNull();
        (await users.CheckPasswordAsync(user, NewPassword)).Should().BeTrue();

        (await context.NotificationDestinations.Select(destination => destination.Uuid).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal([bystanders], "only the reset account's browsers go");
    }

    /// <summary>
    /// <b>An invalid reset code must not revoke anything.</b> The reset form is reachable by anyone -
    /// that is the point of it - so revoking before the code is verified would let a stranger disable
    /// any account's tokens by guessing at an email address.
    /// </summary>
    [Fact]
    public async Task AFailedResetLeavesTheTokensAndBrowsersAlone()
    {
        // Arrange
        await using HomespoolDbContext context = await MigratedContextAsync();
        (UserManager<HSUser> users, _, DefaultHttpContext httpContext, _) =
            IdentityTestHarness.BuildIdentityServices(context);

        HSUser user = await AddUserWithPasswordAsync(users, "badcode@example.com");

        ApiTokenService tokens = new(context, TimeProvider.System);
        (_, string plaintext) = await tokens.CreateAsync(user.Id, "laptop", CapabilitySet.Everything, CancellationToken.None);
        await TestNotificationDestinations.AddBrowserAsync(context, user.Id, "phone");

        ResetPasswordModel model = new(users, tokens, TestNotificationDestinations.Over(context), new UnitOfWork(context),
                                       TestLocaliser.Shared(),
                                       NullLogger<ResetPasswordModel>.Instance)
        {
            PageContext = IdentityTestHarness.NewPageContext(httpContext),
            Input = new ResetPasswordModel.InputModel
            {
                Email = "badcode@example.com",
                Password = NewPassword,
                ConfirmPassword = NewPassword,
                Code = "not-a-real-reset-code",
            },
        };

        // Act
        IActionResult result = await model.OnPostAsync(CancellationToken.None);

        // Assert
        result.Should().BeOfType<PageResult>("the reset was rejected");
        (await tokens.FindByCredentialAsync(plaintext, CancellationToken.None)).Should().NotBeNull();
        (await context.NotificationDestinations.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        (await users.CheckPasswordAsync(user, OldPassword)).Should().BeTrue();
    }
}
