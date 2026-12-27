using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Pages;
using Homespool.Host.Pages.Account.Manage;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// The Manage page's three verbs - add, rename, remove - driven against a real Identity stack with
/// <see cref="FakeAuthenticator"/> as the browser's half of a registration.
/// </summary>
/// <remarks>
/// <b>A registration is two requests, like a sign-in</b>, so the page model is built twice: once to
/// begin, once to finish, with the ceremony cookie carried across by hand. The refusals were checked
/// by mutation: the name check, the ceremony-operation check and the account check each fail their
/// test when removed.
/// </remarks>
public sealed class PasskeysPageTests : IDisposable
{
    private const string RelyingPartyId = "homespool.test";
    private const string PagePath = "/Account/Manage/Passkeys";
    private const string Password = "Correct horse battery staple 1"; // betterleaks:allow

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-passkeypage-{Guid.NewGuid():N}.db");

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

    // ---------- adding ----------
    [Fact]
    public async Task RegisteringStoresThePasskeyUnderTheNameGiven()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new() { BackedUp = true };

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;

        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));
        register.Input.Name = "MacBook";

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));
        IList<UserPasskeyInfo> stored = await rig.Users.GetPasskeysAsync(user);

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        options.ContentType.Should().StartWith(MediaTypeNames.Application.Json);
        stored.Should().ContainSingle();
        stored[0].Name.Should().Be("MacBook");
        stored[0].CredentialId.Should().Equal(authenticator.CredentialId);
        stored[0].IsBackupEligible.Should().BeTrue("the flags the authenticator reported are what the page shows later");
        register.StatusMessage.Should().Be("Passkey added.");
    }

    /// <summary>
    /// Every algorithm on the allowed list is accepted on the key it is meant to have, and the log says
    /// which key it was: nothing else shows how many passkeys are on what.
    /// </summary>
    [Theory]
    [InlineData(-36, 521, "ES512 on P-521")]
    [InlineData(-35, 384, "ES384 on P-384")]
    [InlineData(-38, 2048, "PS384 with RSA 2048")]
    [InlineData(-258, 2048, "RS384 with RSA 2048")]
    [InlineData(-257, 2048, "RS256 with RSA 2048")]
    [InlineData(-7, 256, "ES256 on P-256")]
    public async Task RegisteringLogsTheKeyThePasskeyHas(int algorithm, int keyBits, string expected)
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new(algorithm, keyBits);
        FakeLogger<PasskeysModel> logger = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest), logger: logger);

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().ContainSingle();
        logger.Collector.GetSnapshot().Should().ContainSingle(record => record.Level == LogLevel.Information)
              .Which.StructuredState.Should().Contain(property => property.Key == "PasskeyKey" && property.Value == expected);
    }

    /// <summary>
    /// A key that is not what its algorithm promises - a curve that is not the algorithm's own, or RSA
    /// too short to be worth having - is refused, though the algorithm is on the list and the framework
    /// accepts it.
    /// </summary>
    [Theory]
    [InlineData(-36, 256, "ES512 on P-256 is not a key this algorithm may have")]
    [InlineData(-36, 384, "ES512 on P-384 is not a key this algorithm may have")]
    [InlineData(-35, 256, "ES384 on P-256 is not a key this algorithm may have")]
    [InlineData(-7, 384, "ES256 on P-384 is not a key this algorithm may have")]
    [InlineData(-38, 1024, "PS384 with RSA 1024 is shorter than 2048 bits")]
    [InlineData(-258, 1024, "RS384 with RSA 1024 is shorter than 2048 bits")]
    [InlineData(-257, 1024, "RS256 with RSA 1024 is shorter than 2048 bits")]
    public async Task AKeyThatIsNotWhatItsAlgorithmPromisesIsRefused(int algorithm, int keyBits, string reason)
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new(algorithm, keyBits);
        FakeLogger<PasskeysModel> logger = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest), logger: logger);

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty();
        rig.Mail.SentEmails.Should().BeEmpty();
        logger.Collector.GetSnapshot().Should().ContainSingle()
              .Which.StructuredState.Should().Contain(property => property.Key == "Reason" && property.Value == reason);
    }

    /// <summary>
    /// A ceremony answered from another account's session is the more serious of the two refusals, so it
    /// is the one logged when the key would have been refused as well.
    /// </summary>
    [Fact]
    public async Task ACeremonyForAnotherAccountIsWarnedAboutWhateverTheKeyIs()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser owner = await rig.AddUserAsync("owner@example.com");
        HSUser other = await rig.AddUserAsync("other@example.com");
        using FakeAuthenticator authenticator = new(-36, 256);
        FakeLogger<PasskeysModel> logger = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(owner);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(other, cookie: Rig.CookieOf(beginRequest), logger: logger);

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(other)).Should().BeEmpty();
        FakeLogRecord refusal = logger.Collector.GetSnapshot().Should().ContainSingle().Subject;
        refusal.Level.Should().Be(LogLevel.Warning);
        refusal.StructuredState.Should().Contain(property => property.Key == "CeremonyUserId" && property.Value == owner.Id.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task RegisteringMailsTheOwnerWithoutThePasskeysName()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;

        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));
        register.Input.Name = "Attacker's words";

        // Act
        await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        (string email, string subject, string body) sent = rig.Mail.SentEmails.Should().ContainSingle().Subject;
        sent.email.Should().Be("owner@example.com");
        sent.subject.Should().Be("A passkey was added to your Homespool account");
        sent.body.Should().NotContain("Attacker", "whoever adds the passkey chooses its name");
    }

    /// <summary>
    /// While a change's cooldown runs, the ceremony is refused before it starts - the browser is never asked
    /// to mint a credential that would not be kept - with the sentence the script shows.
    /// </summary>
    [Fact]
    public async Task BeginningARegistrationPastTheLimitIsRefusedWithTheSentenceToShow()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        (await rig.Limit.TryStartAsync(user.Id, CancellationToken.None)).Should().BeTrue();
        (PasskeysModel begin, _) = rig.NewModel(user);

        // Act
        IActionResult result = await begin.OnPostBeginRegistrationAsync(CancellationToken.None);

        // Assert
        JsonResult refused = result.Should().BeOfType<JsonResult>().Subject;
        refused.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        refused.Value.Should().BeEquivalentTo(new { message = "You recently changed how you sign in. Try again in a few minutes." });
    }

    /// <summary>The cooldown starts when a registration is stored, and one started between begin and answer refuses it.</summary>
    [Fact]
    public async Task ARegistrationPastTheLimitIsNotStoredOrMailed()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (await rig.Limit.TryStartAsync(user.Id, CancellationToken.None)).Should().BeTrue();
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty();
        rig.Mail.SentEmails.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEmptyNameGetsADatedDefault()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));
        register.Input.Name = "   ";

        // Act
        await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));
        IList<UserPasskeyInfo> stored = await rig.Users.GetPasskeysAsync(user);

        // Assert
        stored.Should().ContainSingle().Which.Name.Should().StartWith("Passkey added ");
    }

    /// <summary>
    /// A name the form refuses stops the registration before the ceremony is consumed, so the browser's
    /// answer is not spent on a request that was going to fail anyway.
    /// </summary>
    [Fact]
    public async Task AnInvalidNameIsRefusedBeforeTheCeremony()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));
        register.Input.Name = new string('x', PasskeysModel.NameMaxLength + 1);
        register.ModelState.AddModelError("Input.Name", "too long");

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task RegistrationIsWithheldOnAnUncoveredHost()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        (PasskeysModel model, _) = rig.NewModel(user, host: "homespool.lan");

        // Act
        IActionResult page = await model.OnGetAsync();
        IActionResult begin = await model.OnPostBeginRegistrationAsync(CancellationToken.None);

        // Assert
        page.Should().BeOfType<PageResult>();
        model.PasskeysAvailable.Should().BeFalse();
        model.ServerDomain.Should().Be(RelyingPartyId, "the page says which address to come back by");
        begin.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task ARefusalQuotingTheClaimedOriginIsLoggedCleaned()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");

        // Spelt as JSON spells it: the authenticator writes this into the client data as it stands.
        using FakeAuthenticator authenticator = new() { Origin = "https://evil.test/\\u001B[2J" + new string('x', 5000) };

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;

        FakeLogger<PasskeysModel> logger = new();
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest), logger: logger);

        // Act
        await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));

        // Assert
        string? reason = logger.Collector.GetSnapshot().Should()
                               .ContainSingle(record => record.Message.StartsWith("Passkey registration refused", StringComparison.Ordinal))
                               .Which.StructuredState!.Single(pair => pair.Key == "Reason").Value;

        reason.Should().Contain("https://evil.test/\uFFFD[2Jxxx");
        reason.Should().NotContain("\u001B");
        reason.Should().EndWith(" characters in all>");
    }

    [Fact]
    public async Task AnAttestationForAnotherCeremonyIsRefused()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel first, DefaultHttpContext firstRequest) = rig.NewModel(user);
        await first.OnPostBeginRegistrationAsync(CancellationToken.None);
        (PasskeysModel second, _) = rig.NewModel(user);
        ContentResult secondOptions = (await second.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;

        // The second ceremony's answer, with the first ceremony's cookie.
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(firstRequest));

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(secondOptions.Content!));

        // Assert
        result.Should().BeOfType<PageResult>();
        register.ModelState.IsValid.Should().BeFalse();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty();
    }

    /// <summary>
    /// The ceremony cookie carries which operation it was started for. A sign-in ceremony's state,
    /// even one valid for a registration in every other respect, is refused as a registration.
    /// </summary>
    [Fact]
    public async Task ASignInCeremonyCannotBeAnsweredAsARegistration()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        using FakeAuthenticator authenticator = new();

        // Real creation options from the engine, filed under the wrong operation.
        (_, DefaultHttpContext request) = rig.NewModel(user);
        PasskeyCreationOptionsResult creation = await rig.Engine.MakeCreationOptionsAsync(
            new PasskeyUserEntity { Id = user.Id.ToString(CultureInfo.InvariantCulture), Name = user.UserName!, DisplayName = user.UserName! },
            request);
        rig.Ceremonies.Begin(request, PasskeyCeremonies.Assertion, creation.AttestationState!);

        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(request));

        // Act
        IActionResult result = await register.OnPostRegisterAsync(authenticator.Attest(creation.CreationOptionsJson));

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty("a ceremony is spent for the operation it was started for");
    }

    // ---------- renaming and removing ----------
    [Fact]
    public async Task RenamingChangesTheName()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "old");
        (PasskeysModel model, _) = rig.NewModel(user);

        // Act
        IActionResult result = await model.OnPostRenameAsync(PasskeysModel.IdOf(passkey), "  new  ");

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.Users.GetPasskeyAsync(user, passkey.CredentialId))!.Name.Should().Be("new");
        rig.Mail.SentEmails.Should().BeEmpty("a rename changes no way into the account");
    }

    /// <summary>
    /// A name with a control character or an invisible mark is refused on both verbs, the rule the
    /// file store's directory name applies: the name is rendered in a table, and logged.
    /// </summary>
    [Theory]
    [InlineData("phone\u0000")]
    [InlineData("pho\nne")]
    [InlineData("phone\u202E")]
    [InlineData("\u200Bphone")]
    [InlineData("pho\u2028ne")]
    [InlineData("phone\u200E")]
    [InlineData("phone\U000E0041")]
    public async Task ANameWithAnInvisibleCharacterIsRefused(string name)
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "old");
        using FakeAuthenticator authenticator = new();

        (PasskeysModel begin, DefaultHttpContext beginRequest) = rig.NewModel(user);
        ContentResult options = (await begin.OnPostBeginRegistrationAsync(CancellationToken.None)).Should().BeOfType<ContentResult>().Subject;
        (PasskeysModel register, _) = rig.NewModel(user, cookie: Rig.CookieOf(beginRequest));
        register.Input.Name = name;
        (PasskeysModel rename, _) = rig.NewModel(user);

        // Act
        IActionResult registered = await register.OnPostRegisterAsync(authenticator.Attest(options.Content!));
        IActionResult renamed = await rename.OnPostRenameAsync(PasskeysModel.IdOf(passkey), name);

        // Assert
        registered.Should().BeOfType<PageResult>();
        renamed.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().ContainSingle().Which.Name.Should().Be("old");
    }

    [Fact]
    public async Task RenamingToNothingIsRefused()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "old");
        (PasskeysModel model, _) = rig.NewModel(user);

        // Act
        IActionResult result = await model.OnPostRenameAsync(PasskeysModel.IdOf(passkey), "   ");

        // Assert
        result.Should().BeOfType<PageResult>();
        (await rig.Users.GetPasskeyAsync(user, passkey.CredentialId))!.Name.Should().Be("old");
    }

    [Fact]
    public async Task RemovingDeletesIt()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "laptop");
        (PasskeysModel model, _) = rig.NewModel(user);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(PasskeysModel.IdOf(passkey));

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.Users.GetPasskeysAsync(user)).Should().BeEmpty();
        model.StatusMessage.Should().Be("Passkey removed.");
        model.StatusMessageKind.Should().Be(StatusKind.Success);
        rig.Mail.SentEmails.Should().ContainSingle().Which.subject.Should().Be("A passkey was removed from your Homespool account");
    }

    /// <summary>
    /// The delete is saved with the account row, in one transaction, so a refused row leaves the
    /// passkey where it was - the page says it was not removed, the owner is not told it went, and the
    /// refusal is logged by its codes rather than lost.
    /// </summary>
    /// <remarks>
    /// Refused the way it still can be: another write moved the account's concurrency stamp between the
    /// read and the save. A validator no longer can, since an unchanged account is not validated -
    /// <c>UpdateUserValidationTests</c>.
    /// </remarks>
    [Fact]
    public async Task ARemovalWhoseAccountRowIsRefusedKeepsThePasskeyAndSaysSo()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "laptop");
        FakeLogger<PasskeysModel> logger = new();
        (PasskeysModel model, _) = rig.NewModel(user, logger: logger);
        string name = user.UserName!;
        await rig.MoveConcurrencyStampBehindTheContextAsync(user);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(PasskeysModel.IdOf(passkey));

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.PasskeyRowsAsync()).Should().Be(1, "the delete rolled back with the account row");
        model.StatusMessage.Should().Be("The passkey could not be removed. Try again.");
        model.StatusMessageKind.Should().Be(StatusKind.Danger);
        rig.Mail.SentEmails.Should().BeEmpty("no passkey was removed");

        FakeLogRecord warning = logger.Collector.GetSnapshot().Should().ContainSingle(record => record.Level == LogLevel.Warning).Subject;
        warning.StructuredState.Should().Contain(property => property.Key == "UserId" && property.Value == user.Id.ToString(CultureInfo.InvariantCulture));
        warning.StructuredState.Should().Contain(property => property.Key == "IdentityErrorCodes" && property.Value == "ConcurrencyFailure");
        warning.Message.Should().NotContain(name, "the codes are logged, not the descriptions that carry the name");
    }

    /// <summary>The new name is saved with the account row too, so a refused row keeps the old one.</summary>
    [Fact]
    public async Task ARenameWhoseAccountRowIsRefusedKeepsTheOldNameAndSaysSo()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "laptop");
        (PasskeysModel model, _) = rig.NewModel(user);
        await rig.MoveConcurrencyStampBehindTheContextAsync(user);

        // Act
        IActionResult result = await model.OnPostRenameAsync(PasskeysModel.IdOf(passkey), "desktop");

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        (await rig.PasskeyNamesAsync()).Should().Equal("laptop");
        model.StatusMessage.Should().Be("The passkey could not be renamed. Try again.");
        model.StatusMessageKind.Should().Be(StatusKind.Danger);
    }

    [Fact]
    public async Task ARemovalPastTheLimitIsRefusedAndMailsNobody()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(user, "laptop");
        (await rig.Limit.TryStartAsync(user.Id, CancellationToken.None)).Should().BeTrue();
        (PasskeysModel model, _) = rig.NewModel(user);

        // Act
        await model.OnPostRemoveAsync(PasskeysModel.IdOf(passkey));

        // Assert
        (await rig.Users.GetPasskeysAsync(user)).Should().ContainSingle();
        rig.Mail.SentEmails.Should().BeEmpty();
        model.StatusMessage.Should().Be("You recently changed how you sign in. Try again in a few minutes.");
        model.StatusMessageKind.Should().Be(StatusKind.Warning);
    }

    /// <summary>
    /// Somebody else's credential id is "already gone" from this account's point of view, and stays
    /// where it is - the same answer as for a stale id, so the form reports nothing about other
    /// people's credentials.
    /// </summary>
    [Fact]
    public async Task RemovingAnotherAccountsPasskeyReportsGoneAndLeavesIt()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser owner = await rig.AddUserAsync("owner@example.com");
        HSUser other = await rig.AddUserAsync("other@example.com");
        UserPasskeyInfo passkey = await rig.SeedPasskeyAsync(owner, "laptop");
        (PasskeysModel model, _) = rig.NewModel(other);

        // Act
        IActionResult result = await model.OnPostRemoveAsync(PasskeysModel.IdOf(passkey));

        // Assert
        result.Should().BeOfType<RedirectToPageResult>();
        model.StatusMessage.Should().Be("That passkey was already gone.");
        model.StatusMessageKind.Should().Be(StatusKind.Info, "the passkey is gone either way, which is what was asked for");
        (await rig.Users.GetPasskeysAsync(owner)).Should().ContainSingle();
        rig.Mail.SentEmails.Should().BeEmpty("nobody's passkey changed");
    }

    [Fact]
    public async Task AMalformedIdIs404()
    {
        // Arrange
        await using Rig rig = await Rig.CreateAsync(this);
        HSUser user = await rig.AddUserAsync("owner@example.com");
        (PasskeysModel model, _) = rig.NewModel(user);

        // Act
        IActionResult removed = await model.OnPostRemoveAsync("not base64url!");
        IActionResult renamed = await model.OnPostRenameAsync(string.Empty, "x");

        // Assert
        removed.Should().BeOfType<NotFoundResult>();
        renamed.Should().BeOfType<NotFoundResult>();
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly HomespoolDbContext _context;
        private readonly IServiceProvider _provider;
        private readonly List<IServiceScope> _scopes = [];

        private Rig(HomespoolDbContext context, IServiceProvider provider)
        {
            _context = context;
            _provider = provider;
        }

        public UserManager<HSUser> Users => _provider.GetRequiredService<UserManager<HSUser>>();

        /// <summary>What every page this rig built mailed.</summary>
        public CapturingEmailSender Mail { get; } = new();

        /// <summary>A change limit over the rig's own attempt table, which every page it builds shares.</summary>
        public CredentialChangeLimit Limit => new(_provider.GetRequiredService<AttemptLimiter>(), TimeProvider.System, NullLogger<CredentialChangeLimit>.Instance);

        public IPasskeyHandler<HSUser> Engine => _provider.GetRequiredService<IPasskeyHandler<HSUser>>();

        public PasskeyCeremonies Ceremonies => _provider.GetRequiredService<PasskeyCeremonies>();

        public static async Task<Rig> CreateAsync(PasskeysPageTests owner)
        {
            DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                           .UseSqlite($"Data Source={owner._databasePath}")
                                                           .Options;

            HomespoolDbContext context = new(options);
            await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

            (_, _, _, IServiceProvider provider) = IdentityTestHarness.BuildIdentityServices(
                context,
                services => services.Configure<Middleware.SecurityOptions>(security => security.PasskeyServerDomain = RelyingPartyId));

            return new Rig(context, provider);
        }

        /// <summary>
        /// The passkey rows as the database holds them, read on a connection of its own: the rig's
        /// context still tracks whatever a refused save left behind.
        /// </summary>
        public async Task<int> PasskeyRowsAsync()
        {
            return (await PasskeyNamesAsync()).Count;
        }

        /// <inheritdoc cref="PasskeyRowsAsync"/>
        public async Task<List<string?>> PasskeyNamesAsync()
        {
            DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                           .UseSqlite(_context.Database.GetConnectionString())
                                                           .Options;

            await using HomespoolDbContext fresh = new(options);

            return await fresh.Set<IdentityUserPasskey<long>>()
                              .AsNoTracking()
                              .Select(p => p.Data.Name)
                              .ToListAsync(TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// Moves <paramref name="user"/>'s concurrency stamp in the database without the context
        /// knowing, as another request's write would, so the next save of the account fails.
        /// </summary>
        public async Task MoveConcurrencyStampBehindTheContextAsync(HSUser user)
        {
            await _context.Users.Where(u => u.Id == user.Id)
                          .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()),
                                              TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// The page model over a request from <paramref name="user"/>, signed in, on <paramref name="host"/>.
        /// The recent proof the add handler wants is the filter's to demand and is not part of the model.
        /// </summary>
        public (PasskeysModel model, DefaultHttpContext request) NewModel(HSUser user,
                                                                          string? cookie = null,
                                                                          string host = RelyingPartyId,
                                                                          ILogger<PasskeysModel>? logger = null)
        {
            // A scope per request, as a real request has: the handler provider and the handlers it
            // caches are scoped, and a handler answers a second request with its first, memoised
            // result. Every request here gets its own.
            IServiceScope scope = _provider.CreateScope();
            _scopes.Add(scope);

            DefaultHttpContext request = new() { RequestServices = scope.ServiceProvider };
            request.Request.Scheme = "https";
            request.Request.Host = new HostString(host);
            request.Request.Path = PagePath;
            request.Request.Headers.Origin = "https://" + host;
            request.Response.Body = new MemoryStream();

            if (cookie is not null)
            {
                request.Request.Headers.Cookie = cookie;
            }

            IdentityTestHarness.SignInAsPrincipal(request, user);

            PasskeysModel model = new(Users,
                                      scope.ServiceProvider.GetRequiredService<RecentProof>(),
                                      Engine,
                                      Ceremonies,
                                      _provider.GetRequiredService<IOptionsMonitor<PasskeyAuthenticationOptions>>(),
                                      TimeProvider.System, TestLocaliser.Shared(),
                                      Mail.Notices(),
                                      Limit,
                                      logger ?? NullLogger<PasskeysModel>.Instance)
            {
                PageContext = IdentityTestHarness.NewPageContext(request),
                Url = IdentityTestHarness.NewUrlHelper(request),
                Input = new PasskeysModel.InputModel(),
            };

            return (model, request);
        }

        public async Task<HSUser> AddUserAsync(string email)
        {
            HSUser user = new(IdentityTestHarness.UsernameFor(email))
            {
                Email = email,
                EmailConfirmed = true,
            };

            IdentityResult created = await Users.CreateAsync(user, Password);
            created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Description)));

            return user;
        }

        /// <summary>A stored credential record, bypassing the ceremony, for the verbs that act on one.</summary>
        public async Task<UserPasskeyInfo> SeedPasskeyAsync(HSUser user, string name)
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

            (await Users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded.Should().BeTrue();

            return passkey;
        }

        public static string CookieOf(DefaultHttpContext request)
        {
            StringValues setCookie = request.Response.Headers.SetCookie;
            string header = setCookie.ToString();
            header.Should().NotBeNullOrEmpty("the request should have started a ceremony");

            return header[..header.IndexOf(';', StringComparison.Ordinal)];
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IServiceScope scope in _scopes)
            {
                scope.Dispose();
            }

            await _context.DisposeAsync();
        }
    }
}
