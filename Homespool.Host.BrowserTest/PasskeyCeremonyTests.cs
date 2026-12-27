using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Playwright;

using Homespool.Host.E2ETest;

using static Microsoft.Playwright.Assertions;

namespace Homespool.Host.BrowserTest;

/// <summary>
/// One press of a passkey button runs one WebAuthn ceremony, from the challenge to the server's answer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Chromium's own virtual authenticator answers</b>, so the page's script, the browser's WebAuthn and
/// the server's verification are all the real ones. A stand-in for <c>navigator.credentials</c> that
/// refuses cannot tell one ceremony from two: both end in the same message.
/// </para>
/// <para>
/// <b>Two ceremonies are worse than one wasted</b>: the second challenge's cookie replaces the first's,
/// so an authenticator that answers the first is refused. The client-side validation is what can cause
/// it - it holds a form's submit back, validates, and sends a second one.
/// </para>
/// </remarks>
public sealed class PasskeyCeremonyTests(Browsers browsers)
{
    private const string BeginRegistration = "handler=BeginRegistration";
    private const string SignInChallenge = "handler=PasskeyOptions";

    [Fact]
    public async Task OnePressAddsAPasskeyThroughOneCeremony()
    {
        await using CameraHost host = await StartHostAsync("browser-passkey-one-ceremony");
        await using IBrowserContext context = await browsers.NewContextAsync(Browsers.Chromium, host.BaseAddress);
        IPage page = await OpenPasskeysPageAsync(host, context, "one-ceremony@example.com");
        await AddVirtualAuthenticatorAsync(context, page);
        ConcurrentQueue<string> begun = PostsTo(page, BeginRegistration);

        await page.FillAsync("#Input_Name", "Virtual key");
        await page.ClickAsync("#passkey-add");

        // Either ending, so that a failure is reported by the count and not by a timeout.
        await Expect(AddedPasskey(page).Or(page.Locator("#passkey-error:not([hidden]), .validation-summary-errors")).First)
            .ToBeVisibleAsync();

        begun.Should().ContainSingle("one press starts one ceremony");
        await Expect(AddedPasskey(page)).ToHaveValueAsync("Virtual key");
    }

    /// <summary>
    /// A second press that lands while the first is still being validated is not held back by the
    /// validation, so the page has to refuse it itself.
    /// </summary>
    [Fact]
    public async Task ASecondPressDuringTheFirstStartsNoSecondCeremony()
    {
        await using CameraHost host = await StartHostAsync("browser-passkey-double-press");
        await using IBrowserContext context = await browsers.NewContextAsync(Browsers.Chromium, host.BaseAddress);
        IPage page = await OpenPasskeysPageAsync(host, context, "double-press@example.com");
        await AddVirtualAuthenticatorAsync(context, page);
        ConcurrentQueue<string> begun = PostsTo(page, BeginRegistration);

        await page.FillAsync("#Input_Name", "Virtual key");
        await page.EvaluateAsync("""
            () => {
                const button = document.getElementById("passkey-add");
                button.click();
                button.click();
            }
            """);

        await Expect(AddedPasskey(page).Or(page.Locator("#passkey-error:not([hidden]), .validation-summary-errors")).First)
            .ToBeVisibleAsync();

        begun.Should().ContainSingle("the second press found a ceremony already running");
        await Expect(AddedPasskey(page)).ToHaveValueAsync("Virtual key");
    }

    /// <summary>
    /// A name the browser can already see is too long stops the press before any ceremony, and the
    /// corrected name goes through.
    /// </summary>
    /// <remarks>
    /// The field's <c>maxlength</c> is taken off first: it keeps a person from typing such a name, and
    /// would keep the test from it as well.
    /// </remarks>
    [Fact]
    public async Task ANameThatFailsValidationStartsNoCeremony()
    {
        await using CameraHost host = await StartHostAsync("browser-passkey-invalid-name");
        await using IBrowserContext context = await browsers.NewContextAsync(Browsers.Chromium, host.BaseAddress);
        IPage page = await OpenPasskeysPageAsync(host, context, "invalid-name@example.com");
        await AddVirtualAuthenticatorAsync(context, page);
        ConcurrentQueue<string> begun = PostsTo(page, BeginRegistration);

        await page.EvaluateAsync("() => document.getElementById('Input_Name').removeAttribute('maxlength')");
        await page.FillAsync("#Input_Name", new string('a', 65));

        await page.ClickAsync("#passkey-add");
        await Expect(page.Locator("[data-valmsg-for='Input.Name']")).Not.ToBeEmptyAsync();

        // The library shows its verdict and acts on it a moment later, and nothing on the page marks a
        // ceremony that did not start - so this gives one the time to.
        await page.WaitForTimeoutAsync(250);

        begun.Should().BeEmpty("a name that fails validation blocks the ceremony");
        await Expect(page.Locator("#passkey-add")).ToBeEnabledAsync();

        await page.FillAsync("#Input_Name", "Virtual key");
        await page.ClickAsync("#passkey-add");

        await Expect(AddedPasskey(page)).ToHaveValueAsync("Virtual key");
        begun.Should().ContainSingle("the corrected name starts the one ceremony");
    }

    /// <summary>
    /// The login page and the proof page share a script of their own, on a form with no validated field
    /// for the library to hold back.
    /// </summary>
    [Fact]
    public async Task OnePressSignsInOrProvesThroughOneCeremony()
    {
        await using CameraHost host = await StartHostAsync("browser-passkey-signin-ceremony");
        await using IBrowserContext context = await browsers.NewContextAsync(Browsers.Chromium, host.BaseAddress);
        IPage page = await OpenPasskeysPageAsync(host, context, "signin-ceremony@example.com");
        await AddVirtualAuthenticatorAsync(context, page);

        await page.FillAsync("#Input_Name", "Virtual key");
        await page.ClickAsync("#passkey-add");
        await Expect(AddedPasskey(page)).ToHaveValueAsync("Virtual key");

        ConcurrentQueue<string> challenged = PostsTo(page, SignInChallenge);

        // The login page first: this browser still holds the proof that adding a passkey took, and the
        // proof page sends anyone holding one straight on. A fresh sign-in carries none.
        await context.ClearCookiesAsync();

        await page.GotoAsync("/Account/Login");
        await page.ClickAsync("#passkey-signin");
        await page.WaitForURLAsync(url => !url.Contains("/Account/Login", StringComparison.Ordinal));
        challenged.Should().ContainSingle("one press on the login page starts one ceremony");

        challenged.Clear();

        await page.GotoAsync("/Account/Reauthenticate?returnUrl=%2FAccount%2FManage%2FPasskeys");
        await page.ClickAsync("#passkey-signin");
        await page.WaitForURLAsync(url => url.Contains("/Account/Manage/Passkeys", StringComparison.Ordinal));
        challenged.Should().ContainSingle("one press on the proof page starts one ceremony");
    }

    private static Task<CameraHost> StartHostAsync(string name)
    {
        return CameraHost.StartAsync(
            name,
            factory => factory.ConfigurationOverrides["Security:PasskeyServerDomain"] = "localhost");
    }

    /// <summary>Signs a new account in and proves it, since adding a passkey takes a recent proof.</summary>
    private static async Task<IPage> OpenPasskeysPageAsync(CameraHost host, IBrowserContext context, string email)
    {
        (_, System.Net.Http.HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(host.Factory, email);
        client.Dispose();

        IPage page = await CameraHost.SignInAsync(context, email);

        await page.GotoAsync("/Account/Reauthenticate?returnUrl=%2FAccount%2FManage%2FPasskeys");
        await page.FillAsync("#Input_Password", EnrolmentFlowHelper.AccountPassword);
        await page.ClickAsync("#password-form button[type=submit]");
        await page.WaitForURLAsync(url => url.Contains("/Account/Manage/Passkeys", StringComparison.Ordinal));

        return page;
    }

    /// <summary>A platform authenticator that verifies its user and answers at once.</summary>
    private static async Task AddVirtualAuthenticatorAsync(IBrowserContext context, IPage page)
    {
        ICDPSession devTools = await context.NewCDPSessionAsync(page);

        await devTools.SendAsync("WebAuthn.enable");
        await devTools.SendAsync("WebAuthn.addVirtualAuthenticator", new Dictionary<string, object>
        {
            ["options"] = new Dictionary<string, object>
            {
                ["protocol"] = "ctap2",
                ["transport"] = "internal",
                ["hasResidentKey"] = true,
                ["hasUserVerification"] = true,
                ["isUserVerified"] = true,
                ["automaticPresenceSimulation"] = true,
            },
        });
    }

    /// <summary>The posts the page makes to one handler from here on, as they leave.</summary>
    private static ConcurrentQueue<string> PostsTo(IPage page, string handler)
    {
        ConcurrentQueue<string> posts = new();

        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && request.Url.Contains(handler, StringComparison.Ordinal))
            {
                posts.Enqueue(request.Url);
            }
        };

        return posts;
    }

    /// <summary>The name of the account's passkey, in its row's rename field.</summary>
    private static ILocator AddedPasskey(IPage page)
    {
        return page.Locator("input.typed-name");
    }
}
