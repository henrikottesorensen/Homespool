using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Pages.Account;
using Homespool.Host.Pages.Account.Manage;
using Homespool.Host.Test;
using Homespool.Model.Entities;

namespace Homespool.Host.E2ETest;

/// <summary>
/// The passkey screens over HTTP: adding a passkey on the Manage page and then signing in with it,
/// and an administrator seeing and revoking it.
/// </summary>
/// <remarks>
/// The client half of each ceremony is <see cref="FakeAuthenticator"/>; everything server-side is the
/// real pipeline. The relying-party id is <c>localhost</c>, which the test client arrives as.
/// </remarks>
public sealed class PasskeyManageTests : IAsyncLifetime
{
    private const string RelyingPartyId = "localhost";
    private const string Origin = "http://localhost";
    private const string ManagePath = "/Account/Manage/Passkeys";
    private const string AdminPath = "/Admin/Users";

    private readonly ScratchDirectory _scratch = ScratchDirectory.Create("passkey-manage");
    private HomespoolFactory _factory = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new HomespoolFactory(_scratch);
        _factory.ConfigurationOverrides["Security:PasskeyServerDomain"] = RelyingPartyId;
        _ = _factory.Server;

        using IServiceScope scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SetupState>().MarkComplete();

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();

        _scratch.Dispose();
    }

    /// <summary>
    /// The add form is offered to a proved session, and the way to prove to one that has not: a
    /// passkey is a durable sign-in, and the script that starts the ceremony cannot follow a redirect.
    /// </summary>
    [Fact]
    public async Task TheManagePageOffersToAddAPasskeyOnceProved()
    {
        (_, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");

        using (client)
        {
            HttpResponseMessage before = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
            string unproved = await before.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            await EnrolmentFlowHelper.ReauthenticateAsync(client);

            HttpResponseMessage page = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
            string html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            before.StatusCode.Should().Be(HttpStatusCode.OK, "the page itself is readable; only the add is gated");
            unproved.Should().NotContain("id=\"passkey-register-form\"").And.Contain("/Account/Reauthenticate");
            page.StatusCode.Should().Be(HttpStatusCode.OK);
            html.Should().Contain("id=\"passkey-register-form\"");
            html.Should().Contain("You have no passkeys yet.");
        }
    }

    [Fact]
    public async Task TheManagePageSaysWhichAddressToComeBackByOnAnUncoveredHost()
    {
        (_, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");

        using (client)
        {
            client.DefaultRequestHeaders.Host = "homespool.lan";

            HttpResponseMessage page = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
            string html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            page.StatusCode.Should().Be(HttpStatusCode.OK);
            html.Should().NotContain("id=\"passkey-register-form\"");
            html.Should().Contain("Passkeys are bound to localhost");
        }
    }

    /// <summary>The whole arc: add a passkey on the Manage page, sign out, sign in with it.</summary>
    [Fact]
    public async Task APasskeyAddedOnTheManagePageSignsIn()
    {
        // Arrange
        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");
        using FakeAuthenticator authenticator = new() { Origin = Origin };

        using (client)
        {
            client.DefaultRequestHeaders.Add(HeaderNames.Origin, Origin);

            // Proved first: the add form, and the antiforgery token in it, are offered only then.
            await EnrolmentFlowHelper.ReauthenticateAsync(client);

            HttpResponseMessage page = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
            string token = AntiforgeryTestHelper.ExtractToken(await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            using FormUrlEncodedContent beginBody = new(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
            });
            HttpResponseMessage begin = await client.PostAsync($"{ManagePath}?handler={PasskeysModel.BeginRegistrationHandler}", beginBody, TestContext.Current.CancellationToken);
            begin.StatusCode.Should().Be(HttpStatusCode.OK, "a recent proof unlocks the ceremony");
            string creationOptions = await begin.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            using JsonDocument options = JsonDocument.Parse(creationOptions);
            options.RootElement.GetProperty("rp").GetProperty("id").GetString().Should().Be(RelyingPartyId);
            options.RootElement.GetProperty("user").GetProperty("name").GetString().Should().Be(user.UserName);

            using FormUrlEncodedContent registerBody = new(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["Input.Name"] = "MacBook",
                [PasskeyCredential.FormField] = authenticator.Attest(creationOptions),
            });

            // Act
            HttpResponseMessage registered = await client.PostAsync($"{ManagePath}?handler=Register", registerBody, TestContext.Current.CancellationToken);
            HttpResponseMessage listed = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
            string html = await listed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            // Assert
            registered.StatusCode.Should().Be(HttpStatusCode.Redirect);
            html.Should().Contain("MacBook");
            html.Should().Contain("Passkey added.");
        }

        // And now the arc's other end, on a fresh anonymous client.
        using HttpClient anonymous = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        anonymous.DefaultRequestHeaders.Add(HeaderNames.Origin, Origin);

        HttpResponseMessage login = await anonymous.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        string loginToken = AntiforgeryTestHelper.ExtractToken(await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using FormUrlEncodedContent challengeBody = new(new Dictionary<string, string> { ["__RequestVerificationToken"] = loginToken });
        HttpResponseMessage challenge = await anonymous.PostAsync($"/Account/Login?handler={LoginModel.PasskeyOptionsHandler}", challengeBody, TestContext.Current.CancellationToken);
        string requestOptions = await challenge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        using FormUrlEncodedContent assertionBody = new(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginToken,
            [PasskeyCredential.FormField] = authenticator.Assert(requestOptions, user.Id.ToString(CultureInfo.InvariantCulture)),
            ["rememberMe"] = "false",
        });

        HttpResponseMessage signedIn = await anonymous.PostAsync("/Account/Login?handler=Passkey", assertionBody, TestContext.Current.CancellationToken);

        signedIn.StatusCode.Should().Be(HttpStatusCode.Redirect, "the passkey just added is a complete sign-in");
        IdentityCookieTestHelper.SetTheApplicationCookie(_factory.Services, signedIn).Should().BeTrue();
    }

    /// <summary>
    /// A forgotten password is replaced by proving with a passkey: the form stops asking for the
    /// current one, and takes the new one without it. The session holds a password proof throughout,
    /// from adding the passkey, which opens none of this.
    /// </summary>
    [Fact]
    public async Task APasskeyReplacesAForgottenPassword()
    {
        // Arrange
        const string ChangePath = ReauthenticateModel.ChangePasswordPage;
        const string ProofPath = "/Account/Reauthenticate?returnUrl=%2FAccount%2FManage%2FChangePassword";
        const string NewPassword = "Different-Horse-Battery-Staple-2!"; // betterleaks:allow

        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");
        using FakeAuthenticator authenticator = new() { Origin = Origin };

        using (client)
        {
            client.DefaultRequestHeaders.Add(HeaderNames.Origin, Origin);
            await EnrolmentFlowHelper.ReauthenticateAsync(client);
            await AddPasskeyAsync(client, authenticator);

            // Act - before the passkey proof
            string asking = await client.GetStringAsync(ChangePath, TestContext.Current.CancellationToken);
            HttpResponseMessage refused = await PostNewPasswordAsync(client, asking, NewPassword);
            bool changedUnproved = await HasPasswordAsync(user, NewPassword);

            // Act - the passkey proof
            string proofPage = await client.GetStringAsync(ProofPath, TestContext.Current.CancellationToken);
            string token = AntiforgeryTestHelper.ExtractToken(proofPage);
            HttpResponseMessage challenge = await PostAsync(client, $"/Account/Reauthenticate?handler={LoginModel.PasskeyOptionsHandler}", token);
            string options = await challenge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            HttpResponseMessage proved = await PostAsync(client, $"{ProofPath}&handler=Passkey", token,
                (PasskeyCredential.FormField, authenticator.Assert(options, user.Id.ToString(CultureInfo.InvariantCulture))));

            // Act - the new password
            string proven = await client.GetStringAsync(ChangePath, TestContext.Current.CancellationToken);
            HttpResponseMessage changed = await PostNewPasswordAsync(client, proven, NewPassword);

            // Assert
            asking.Should().Contain("Input.OldPassword").And.Contain("id=\"forgot-current-password\"");
            refused.StatusCode.Should().Be(HttpStatusCode.OK, "the page is rendered again, asking for the current password");
            changedUnproved.Should().BeFalse("a password proof does not stand in for the current password");
            proofPage.Should().Contain("id=\"passkey-form\"").And.NotContain("id=\"password-form\"");
            proved.StatusCode.Should().Be(HttpStatusCode.Redirect);
            proved.Headers.Location!.OriginalString.Should().Be(ChangePath);
            proven.Should().Contain("id=\"passkey-proved\"").And.NotContain("Input.OldPassword");
            changed.StatusCode.Should().Be(HttpStatusCode.Redirect);
            (await HasPasswordAsync(user, NewPassword)).Should().BeTrue();
        }
    }

    /// <summary>
    /// Removing a passkey takes a recent proof: an unproved session is sent to prove and the passkey
    /// stays; the same post from a proved session removes it.
    /// </summary>
    [Fact]
    public async Task RemovingAPasskeyTakesARecentProof()
    {
        // Arrange
        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");
        UserPasskeyInfo passkey = await SeedPasskeyAsync(user, "laptop");

        using (client)
        {
            // Act - unproved
            HttpResponseMessage unproved = await PostRemoveAsync(client, passkey);

            // Assert
            unproved.StatusCode.Should().Be(HttpStatusCode.Redirect);
            unproved.Headers.Location!.OriginalString.Should().Contain("/Account/Reauthenticate", "the post is sent to prove first");
            (await PasskeysOfAsync(user)).Should().ContainSingle("a bare session removes nothing");

            // Act - proved
            await EnrolmentFlowHelper.ReauthenticateAsync(client);
            HttpResponseMessage proved = await PostRemoveAsync(client, passkey);

            // Assert
            proved.StatusCode.Should().Be(HttpStatusCode.Redirect);
            proved.Headers.Location!.OriginalString.Should().NotContain("/Account/Reauthenticate");
            (await PasskeysOfAsync(user)).Should().BeEmpty();
        }
    }

    /// <summary>
    /// The administrator's recovery path, end to end: the owner's passkey is listed on their detail
    /// page and revoked from it - on the administrator's own password, which the page asks for
    /// before it does anything.
    /// </summary>
    [Fact]
    public async Task AnAdministratorSeesAnAccountsPasskeyAndRevokesOne()
    {
        // Arrange
        (HSUser owner, HttpClient ownerClient) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");
        ownerClient.Dispose();
        UserPasskeyInfo passkey = await SeedPasskeyAsync(owner, "phone");

        (_, HttpClient admin) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "admin@example.com", AdminBootstrap.AdminRole);
        string detailPath = $"{AdminPath}/Detail/{owner.Uuid}";

        using (admin)
        {
            await EnrolmentFlowHelper.ReauthenticateAsync(admin);

            HttpResponseMessage roster = await admin.GetAsync($"{AdminPath}/Index", TestContext.Current.CancellationToken);
            string rosterHtml = await roster.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            HttpResponseMessage before = await admin.GetAsync(detailPath, TestContext.Current.CancellationToken);
            string beforeHtml = await before.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            string token = AntiforgeryTestHelper.ExtractToken(beforeHtml);

            using FormUrlEncodedContent revokeBody = new(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["credentialId"] = Convert.ToBase64String(passkey.CredentialId).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            });

            // Act
            // Posted to the URL the rendered button carries, not to a path composed here: a handler
            // name that resolves to nothing still renders a formaction, so a test that composes its
            // own URL cannot tell a working button from a dead one.
            HttpResponseMessage revoked = await admin.PostAsync(ButtonTarget(beforeHtml, "RevokePasskey"), revokeBody, TestContext.Current.CancellationToken);
            HttpResponseMessage after = await admin.GetAsync(detailPath, TestContext.Current.CancellationToken);
            string afterHtml = await after.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            // Assert
            roster.StatusCode.Should().Be(HttpStatusCode.OK);
            rosterHtml.Should().Contain(owner.UserName!);
            before.StatusCode.Should().Be(HttpStatusCode.OK);
            beforeHtml.Should().Contain(owner.UserName!).And.Contain("phone");
            revoked.StatusCode.Should().Be(HttpStatusCode.Redirect);
            afterHtml.Should().Contain("Passkey revoked.").And.Contain("No passkeys enrolled.");
        }
    }

    /// <summary>
    /// A live administrator session alone reaches nothing: without a recent proof the screens send the
    /// browser to prove itself, and a passkey posted at directly stays where it is.
    /// </summary>
    [Fact]
    public async Task AnAdministratorWhoHasNotConfirmedReachesNothing()
    {
        // Arrange
        (HSUser owner, HttpClient ownerClient) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");
        ownerClient.Dispose();
        UserPasskeyInfo passkey = await SeedPasskeyAsync(owner, "phone");

        (_, HttpClient admin) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "admin@example.com", AdminBootstrap.AdminRole);
        string detailPath = $"{AdminPath}/Detail/{owner.Uuid}";

        using (admin)
        {
            // Act
            HttpResponseMessage page = await admin.GetAsync(detailPath, TestContext.Current.CancellationToken);

            // The antiforgery token comes from the proof page it was sent to, so the post that follows
            // fails on the proof rather than on a missing token.
            HttpResponseMessage challenge = await admin.GetAsync("/Account/Reauthenticate", TestContext.Current.CancellationToken);
            string token = AntiforgeryTestHelper.ExtractToken(
                await challenge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            using FormUrlEncodedContent revokeBody = new(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["credentialId"] = Convert.ToBase64String(passkey.CredentialId).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            });

            HttpResponseMessage posted = await admin.PostAsync(
                $"{detailPath}?handler=RevokePasskey", revokeBody, TestContext.Current.CancellationToken);

            // Assert
            page.StatusCode.Should().Be(HttpStatusCode.Redirect, "an unproved administrator is asked to confirm");
            page.Headers.Location!.OriginalString.Should().Contain("/Account/Reauthenticate");
            posted.StatusCode.Should().Be(HttpStatusCode.Redirect);
            posted.Headers.Location!.OriginalString.Should().Contain("/Account/Reauthenticate");
        }

        (await PasskeysOfAsync(owner)).Should().ContainSingle("nothing was revoked");
    }

    [Fact]
    public async Task ANonAdministratorCannotReachTheAdminScreen()
    {
        (_, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(_factory, "owner@example.com");

        using (client)
        {
            HttpResponseMessage page = await client.GetAsync($"{AdminPath}/Index", TestContext.Current.CancellationToken);

            page.StatusCode.Should().NotBe(HttpStatusCode.OK, "the screen lists other people's credentials");
        }
    }

    /// <summary>
    /// Where the button whose handler is <paramref name="handler"/> actually posts, read off the
    /// rendered page.
    /// </summary>
    private static string ButtonTarget(string html, string handler)
    {
        Match match = Regex.Match(html, $"formaction=\"(?<url>[^\"]*handler={Regex.Escape(handler)})\"");

        match.Success.Should().BeTrue($"the page must render a button posting to the {handler} handler");

        return WebUtility.HtmlDecode(match.Groups["url"].Value);
    }

    /// <summary>Adds <paramref name="authenticator"/> as a passkey on the Manage page, in a session already proved.</summary>
    private static async Task AddPasskeyAsync(HttpClient client, FakeAuthenticator authenticator)
    {
        string token = AntiforgeryTestHelper.ExtractToken(await client.GetStringAsync(ManagePath, TestContext.Current.CancellationToken));
        HttpResponseMessage begin = await PostAsync(client, $"{ManagePath}?handler={PasskeysModel.BeginRegistrationHandler}", token);
        string options = await begin.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        HttpResponseMessage registered = await PostAsync(client, $"{ManagePath}?handler=Register", token,
            ("Input.Name", "MacBook"), (PasskeyCredential.FormField, authenticator.Attest(options)));

        registered.StatusCode.Should().Be(HttpStatusCode.Redirect, "the passkey is setup for the test, not what it verifies");
    }

    /// <summary>Posts the password form rendered in <paramref name="html"/> without a current password.</summary>
    private static Task<HttpResponseMessage> PostNewPasswordAsync(HttpClient client, string html, string password)
    {
        return PostAsync(client, ReauthenticateModel.ChangePasswordPage, AntiforgeryTestHelper.ExtractToken(html),
            ("Input.NewPassword", password), ("Input.ConfirmPassword", password));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string token, params (string name, string value)[] fields)
    {
        Dictionary<string, string> form = new() { ["__RequestVerificationToken"] = token };

        foreach ((string name, string value) in fields)
        {
            form[name] = value;
        }

        using FormUrlEncodedContent body = new(form);

        return await client.PostAsync(path, body, TestContext.Current.CancellationToken);
    }

    private async Task<bool> HasPasswordAsync(HSUser user, string password)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<HSUser> users = scope.ServiceProvider.GetRequiredService<UserManager<HSUser>>();
        HSUser stored = (await users.FindByIdAsync(user.Id.ToString(CultureInfo.InvariantCulture)))!;

        return await users.CheckPasswordAsync(stored, password);
    }

    /// <summary>Posts the Manage page's remove form for <paramref name="passkey"/>, with the page's own antiforgery token.</summary>
    private static async Task<HttpResponseMessage> PostRemoveAsync(HttpClient client, UserPasskeyInfo passkey)
    {
        HttpResponseMessage page = await client.GetAsync(ManagePath, TestContext.Current.CancellationToken);
        string token = AntiforgeryTestHelper.ExtractToken(await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using FormUrlEncodedContent body = new(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["id"] = PasskeysModel.IdOf(passkey),
        });

        return await client.PostAsync($"{ManagePath}?handler=Remove", body, TestContext.Current.CancellationToken);
    }

    /// <summary>The passkeys the store holds for <paramref name="user"/> right now.</summary>
    private async Task<IList<UserPasskeyInfo>> PasskeysOfAsync(HSUser user)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<HSUser> users = scope.ServiceProvider.GetRequiredService<UserManager<HSUser>>();
        HSUser tracked = (await users.FindByIdAsync(user.Id.ToString(CultureInfo.InvariantCulture)))!;

        return await users.GetPasskeysAsync(tracked);
    }

    private async Task<UserPasskeyInfo> SeedPasskeyAsync(HSUser user, string name)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<HSUser> users = scope.ServiceProvider.GetRequiredService<UserManager<HSUser>>();
        HSUser tracked = (await users.FindByIdAsync(user.Id.ToString(CultureInfo.InvariantCulture)))!;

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

        (await users.AddOrUpdatePasskeyAsync(tracked, passkey)).Succeeded.Should().BeTrue();

        return passkey;
    }
}
