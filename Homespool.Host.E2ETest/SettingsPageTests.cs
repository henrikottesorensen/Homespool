using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Configuration;
using Homespool.Host.Mail;
using Homespool.Host.Middleware;
using Homespool.Model.Entities;

namespace Homespool.Host.E2ETest;

/// <summary>
/// The settings page against a real host: who may reach it, that a save reaches the options a
/// consumer reads, and that the secret survives an unrelated edit.
/// </summary>
/// <remarks>
/// <para>
/// <b>The point of doing this end to end</b> is the chain no unit test spans: a form post reaches the
/// store, the store writes a file and reloads configuration, and an <c>IOptionsMonitor</c> resolved
/// afterwards sees the new value. Every link of that is somebody else's code, and the whole grading
/// scheme rests on it holding.
/// </para>
/// <para>
/// <b>Mail settings are read back as saved, not from the options</b>: every one is restart-grade, so
/// the running process keeps what it started with. Which setting reaches the options when is
/// <c>SettingGradeTests</c>' subject.
/// </para>
/// </remarks>
public sealed class SettingsPageTests : IAsyncLifetime
{
    private readonly ScratchDirectory _scratch = ScratchDirectory.Create("settings");
    private HomespoolFactory _factory = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new HomespoolFactory(_scratch);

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

    [Fact]
    public async Task AnOrdinaryAccountCannotReachIt()
    {
        (HSUser _, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "ordinary-settings@example.com");

        using HttpResponseMessage response = await client.GetAsync("/Admin/Settings", TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.OK);

        client.Dispose();
    }

    /// <summary>
    /// Two requests share one store, because the store's lock is what keeps their saves from
    /// overlapping - a store per request would give each its own.
    /// </summary>
    [Fact]
    public void EveryRequestSavesThroughTheSameStore()
    {
        using IServiceScope first = _factory.Services.CreateScope();
        using IServiceScope second = _factory.Services.CreateScope();

        first.ServiceProvider.GetRequiredService<SettingsStore>()
             .Should()
             .BeSameAs(second.ServiceProvider.GetRequiredService<SettingsStore>());
    }

    /// <summary>
    /// A page that saves and changes nothing is worse than no page, so when a change lands is always
    /// on the page - stated once for the ordinary case, and marked on the exceptions.
    /// </summary>
    /// <remarks>
    /// <b>The ordinary case is deliberately not repeated per field.</b> Saying "applies immediately"
    /// on two dozen rows buried the two that do not, which is the opposite of what the badge was for.
    /// </remarks>
    [Fact]
    public async Task WhenAChangeLandsIsAlwaysOnThePage()
    {
        HttpClient admin = await AdminAsync("settings-grades@example.com");

        string page = await admin.GetStringAsync("/Admin/Settings", TestContext.Current.CancellationToken);

        page.Should().Contain("apply immediately unless a field says otherwise",
                              "the ordinary case is stated once rather than on every row");
        page.Should().Contain("Applies after a restart");
        page.Should().Contain("Applies on the next sweep, within an hour");
        page.Should().NotContain("Applies immediately",
                                 "repeating it per row is what buried the exceptions");

        admin.Dispose();
    }

    /// <summary>
    /// The STUN settings apply at once, and applying them restarts the camera stream server - which
    /// somebody watching live would notice, so it is said before the save rather than discovered.
    /// </summary>
    [Fact]
    public async Task BothStunSettingsWarnThatSavingRestartsTheStreamServer()
    {
        HttpClient admin = await AdminAsync("settings-stun-warning@example.com");

        string page = await admin.GetStringAsync("/Admin/Settings", TestContext.Current.CancellationToken);

        Regex.Matches(page, Regex.Escape("Saving a change restarts the camera stream server"))
             .Should()
             .HaveCount(2, "one beside each STUN field");

        admin.Dispose();
    }

    /// <summary>
    /// The whole chain: a post becomes a file, a reload, and a value a consumer resolves afterwards.
    /// </summary>
    [Fact]
    public async Task ASavedValueReachesTheOptionsAConsumerReads()
    {
        HttpClient admin = await AdminAsync("settings-live@example.com");

        using HttpResponseMessage response = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Invitations:LifetimeHours]"] = "72",
        });

        response.IsSuccessStatusCode.Should().BeTrue();

        using IServiceScope scope = _factory.Services.CreateScope();

        scope.ServiceProvider
             .GetRequiredService<IOptionsMonitor<InvitationOptions>>()
             .CurrentValue
             .LifetimeHours
             .Should()
             .Be(72, "the save reloaded configuration, and the monitor is reading it");

        admin.Dispose();
    }

    [Fact]
    public async Task AValueOutsideItsRangeIsRefusedAndSaysSo()
    {
        HttpClient admin = await AdminAsync("settings-invalid@example.com");

        using HttpResponseMessage response = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Port]"] = "70000",
        });

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.Should().Contain("Nothing was saved");

        using IServiceScope scope = _factory.Services.CreateScope();

        scope.ServiceProvider
             .GetRequiredService<IOptionsMonitor<SmtpOptions>>()
             .CurrentValue
             .Port
             .Should()
             .Be(587, "a refused save changes nothing");

        admin.Dispose();
    }

    /// <summary>
    /// A value the binder cannot convert is a field error on the page, not an unhandled exception.
    /// </summary>
    [Fact]
    public async Task AValueThatWillNotConvertIsRefusedAndSaysSo()
    {
        HttpClient admin = await AdminAsync("settings-unreadable@example.com");

        using HttpResponseMessage response = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Storage:TelemetryRetentionDays]"] = "70000",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.Should().Contain("Nothing was saved").And.Contain("Enter a whole number from 0 to 65535.");

        using IServiceScope scope = _factory.Services.CreateScope();

        scope.ServiceProvider
             .GetRequiredService<IOptionsMonitor<StorageOptions>>()
             .CurrentValue
             .TelemetryRetentionDays
             .Should()
             .Be(14, "a refused save changes nothing");

        admin.Dispose();
    }

    /// <summary>
    /// The form posts back what it was shown, so the mask must not be able to destroy the password
    /// it stands for — the defect a camera credential already produced once.
    /// </summary>
    [Fact]
    public async Task EditingAnotherFieldDoesNotDestroyTheStoredPassword()
    {
        HttpClient admin = await AdminAsync("settings-secret@example.com");

        // Naming a mail server is asked about, so this agrees on the way past; what the test is
        // about is the password surviving the edit that follows.
        using (HttpResponseMessage first = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Host]"] = "mail.example.com",
            ["Values[Smtp:Password]"] = "hunter2",
            ["Confirmed"] = "Smtp:Host",
        }))
        {
            first.IsSuccessStatusCode.Should().BeTrue();
        }

        string page = await admin.GetStringAsync("/Admin/Settings", TestContext.Current.CancellationToken);

        page.Should().NotContain("hunter2", "a stored secret is never rendered back");

        using (HttpResponseMessage second = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Host]"] = "mail.example.com",
            ["Values[Smtp:FromName]"] = "Workshop",
            ["Values[Smtp:Password]"] = SettingsStore.SecretPlaceholder,
        }))
        {
            second.IsSuccessStatusCode.Should().BeTrue();
        }

        using IServiceScope scope = _factory.Services.CreateScope();

        SmtpOptions smtp = SavedSmtp(scope);

        smtp.FromName.Should().Be("Workshop", "the edited field changed");
        smtp.Password.Should().Be("hunter2", "and the password nobody was shown survived it");

        admin.Dispose();
    }

    /// <summary>
    /// The mask stands for the password on the server it was saved for. Naming another server behind
    /// it would, at the next restart, send the stored password there.
    /// </summary>
    [Fact]
    public async Task NamingAnotherServerBehindTheMaskIsRefused()
    {
        HttpClient admin = await AdminAsync("settings-rehost@example.com");

        using (HttpResponseMessage first = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Host]"] = "mail.example.com",
            ["Values[Smtp:Password]"] = "hunter2",
            ["Confirmed"] = "Smtp:Host",
        }))
        {
            first.IsSuccessStatusCode.Should().BeTrue();
        }

        using HttpResponseMessage second = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Host]"] = "attacker.example.net",
            ["Values[Smtp:Password]"] = SettingsStore.SecretPlaceholder,
        });

        string body = await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.Should().Contain(WebUtility.HtmlEncode("Type the password again."));

        using IServiceScope scope = _factory.Services.CreateScope();

        SmtpOptions smtp = SavedSmtp(scope);

        smtp.Host.Should().Be("mail.example.com", "nothing was saved");

        admin.Dispose();
    }

    /// <summary>
    /// Naming a mail server is asked about, and the question has to carry a password typed with it to
    /// the answer. It must do that without writing the password into the page.
    /// </summary>
    [Fact]
    public async Task APasswordTypedBeforeTheQuestionIsNotInThePageAndIsStillSaved()
    {
        HttpClient admin = await AdminAsync("settings-sealed@example.com");

        using HttpResponseMessage asked = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Smtp:Host]"] = "mail.example.com",
            ["Values[Smtp:Password]"] = "correct-horse-battery",
        });

        string question = await asked.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        question.Should().Contain("name=\"Confirmed\"", "this is the question, not a save");
        question.Should().NotContain("correct-horse-battery");

        Dictionary<string, string> answer = new(StringComparer.Ordinal);

        foreach (Match input in Regex.Matches(question, """<input type="hidden" name="([^"]+)" value="([^"]*)" />"""))
        {
            answer[WebUtility.HtmlDecode(input.Groups[1].Value)] = WebUtility.HtmlDecode(input.Groups[2].Value);
        }

        answer.Should().ContainKey("Sealed[Smtp:Password]");
        answer["__RequestVerificationToken"] = AntiforgeryTestHelper.ExtractToken(question);

        using FormUrlEncodedContent content = new(answer);
        using HttpResponseMessage agreed = await admin.PostAsync("/Admin/Settings", content, TestContext.Current.CancellationToken);

        agreed.IsSuccessStatusCode.Should().BeTrue();

        using IServiceScope scope = _factory.Services.CreateScope();

        SmtpOptions smtp = SavedSmtp(scope);

        smtp.Host.Should().Be("mail.example.com");
        smtp.Password.Should().Be("correct-horse-battery", "the answer saved what was typed before the question");

        admin.Dispose();
    }

    /// <summary>
    /// An administrator with no authenticator of their own cannot turn the requirement on: it applies
    /// to accounts rather than sessions, so doing it would send them to enrol and leave them unable to
    /// reach the page that would undo it.
    /// </summary>
    [Fact]
    public async Task EnablingTwoFactorWithoutOneOfYourOwnIsRefused()
    {
        HttpClient admin = await AdminAsync("settings-refuse@example.com");

        using HttpResponseMessage response = await PostAsync(admin, new Dictionary<string, string>
        {
            ["Values[Security:RequireTwoFactor]"] = "true",
        });

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.Should().Contain("Set up an authenticator app on your own account first");

        using IServiceScope scope = _factory.Services.CreateScope();

        scope.ServiceProvider
             .GetRequiredService<IOptionsMonitor<SecurityOptions>>()
             .CurrentValue
             .RequireTwoFactor
             .Should()
             .BeFalse();

        admin.Dispose();
    }

    /// <summary>
    /// An unchecked switch posts nothing, and a missing key leaves a setting as it was, so switching
    /// one off saves only because the page carries a false of its own.
    /// </summary>
    /// <remarks>
    /// The form is submitted as a browser would submit the rendered page, not written out by hand:
    /// the order of the switch and its hidden false is what decides the answer, and that order lives
    /// in the markup.
    /// </remarks>
    [Fact]
    public async Task SwitchingAFlagOffSavesItAsOff()
    {
        HttpClient admin = await AdminAsync("settings-switch-off@example.com");

        using HttpResponseMessage response = await SubmitSwitchAsync(admin, "Smtp:ProbeOnStartup", on: false);

        response.IsSuccessStatusCode.Should().BeTrue();

        ProbeOnStartup().Should().BeFalse("the switch was off when the form was saved");

        admin.Dispose();
    }

    [Fact]
    public async Task SwitchingAFlagBackOnSavesItAsOn()
    {
        HttpClient admin = await AdminAsync("settings-switch-on@example.com");

        using (HttpResponseMessage off = await SubmitSwitchAsync(admin, "Smtp:ProbeOnStartup", on: false))
        {
            off.IsSuccessStatusCode.Should().BeTrue();
        }

        ProbeOnStartup().Should().BeFalse();

        using HttpResponseMessage on = await SubmitSwitchAsync(admin, "Smtp:ProbeOnStartup", on: true);

        on.IsSuccessStatusCode.Should().BeTrue();

        ProbeOnStartup().Should().BeTrue("a checked switch posts its own value ahead of the hidden false");

        admin.Dispose();
    }

    // Being asked, agreeing, and turning it back off are covered in SettingsModelTests rather than
    // here. An administrator created by the enrolment helper has no authenticator, so this page can
    // only ever reach the refusal above - and once the requirement is on, the account that turned it
    // on is redirected to enrol before it can fetch any page at all.

    // Turning it back off is not asserted here, and cannot be: enabling the requirement locks the
    // enabling administrator out of every page until they enrol an authenticator, which is what
    // SecurityOptions describes as "the first administrator meets it immediately". The page cannot be
    // fetched afterwards, so the off direction is covered in SettingsModelTests instead.
    private async Task<HttpClient> AdminAsync(string email)
    {
        (HSUser _, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, email, AdminBootstrap.AdminRole);

        await EnrolmentFlowHelper.ReauthenticateAsync(client);

        return client;
    }

    private async Task<HttpResponseMessage> PostAsync(HttpClient client, Dictionary<string, string> values)
    {
        string page = await client.GetStringAsync("/Admin/Settings", TestContext.Current.CancellationToken);

        Dictionary<string, string> form = new(values, StringComparer.Ordinal)
        {
            ["__RequestVerificationToken"] = AntiforgeryTestHelper.ExtractToken(page),
        };

        using FormUrlEncodedContent content = new(form);

        return await client.PostAsync("/Admin/Settings", content, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Posts the page's own inputs for one switch, in document order, the way a browser would: the
    /// checkbox only when it is on, a hidden input always.
    /// </summary>
    private static async Task<HttpResponseMessage> SubmitSwitchAsync(HttpClient client, string path, bool on)
    {
        string page = await client.GetStringAsync("/Admin/Settings", TestContext.Current.CancellationToken);
        string name = $"name=\"Values[{path}]\"";

        List<KeyValuePair<string, string>> form = [];

        foreach (Match input in Regex.Matches(page, "<input\\b[^>]*>"))
        {
            string tag = input.Value;

            if (!tag.Contains(name, StringComparison.Ordinal))
            {
                continue;
            }

            if (tag.Contains("type=\"checkbox\"", StringComparison.Ordinal) && !on)
            {
                continue;
            }

            string value = Regex.Match(tag, "value=\"([^\"]*)\"").Groups[1].Value;

            form.Add(new KeyValuePair<string, string>($"Values[{path}]", value));
        }

        form.Should().NotBeEmpty("the page renders a switch for {0}", path);

        form.Add(new KeyValuePair<string, string>("__RequestVerificationToken", AntiforgeryTestHelper.ExtractToken(page)));

        using FormUrlEncodedContent content = new(form);

        return await client.PostAsync("/Admin/Settings", content, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The mail settings as saved, with the stored password revealed. The running options keep the
    /// values the process started with until it restarts, every mail setting being restart-grade.
    /// </summary>
    private static SmtpOptions SavedSmtp(IServiceScope scope)
    {
        return scope.ServiceProvider
                    .GetRequiredService<SettingsStore>()
                    .CandidateFor<SmtpOptions>(new Dictionary<string, string?> { ["Smtp:Password"] = SettingsStore.SecretPlaceholder })
                    .Value!;
    }

    private bool ProbeOnStartup()
    {
        using IServiceScope scope = _factory.Services.CreateScope();

        return SavedSmtp(scope).ProbeOnStartup;
    }
}
