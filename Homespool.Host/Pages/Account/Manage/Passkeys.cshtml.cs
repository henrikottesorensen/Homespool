using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Http;
using Homespool.Host.Localisation;
using Homespool.Host.RateLimiting;
using Homespool.Host.Services;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Account.Manage;

/// <summary>
/// The signed-in account's passkeys: add one, rename one, remove one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Adding one is the registration ceremony</b>, the mirror of the sign-in the <c>Passkey</c>
/// scheme runs: the page asks the engine for creation options and starts a ceremony in
/// <see cref="PasskeyCeremonies"/>, the script hands them to <c>navigator.credentials.create</c>, and
/// the answer comes back to be verified against that ceremony and stored. The same engine, the same
/// cookie, the same single-use rule; only the operation tag differs, and a sign-in ceremony answered
/// here is refused for it.
/// </para>
/// <para>
/// <b>Adding one takes a recent proof.</b> A session is not enough: a cookie somebody else got hold
/// of, or a browser left unlocked, would otherwise mint a durable, phishing-resistant sign-in that a
/// later password change does not touch. The handler that starts the ceremony carries
/// <see cref="RequireRecentProofAttribute"/>; the proof is earned at <c>Account/Reauthenticate</c>
/// with any credential the account holds - the password, another passkey, or the account's provider -
/// and this page holds no check of its own. The view offers the way there instead of the add form
/// while the proof is missing, because the script asks for the ceremony with <c>fetch</c> and would
/// otherwise follow the filter's redirect into a page it cannot read. The five-minute ceremony is what
/// the proof unlocks; the answer needs no second proof.
/// </para>
/// <para>
/// <b>Removing one takes a recent proof too.</b> A session somebody else got hold of could otherwise
/// take away the owner's way in, or clear the list so a passkey they add later is the only one there.
/// The removal is a plain form post, so the button stays and the filter's redirect to the proof page
/// works, on a host that cannot run a ceremony as well.
/// </para>
/// <para>
/// <b>Removing the last one is allowed.</b> A passkey is a complete sign-in beside whatever else the
/// account holds, a password or a provider, rather than a factor either needs, so no removal can
/// strand anybody. The administrator's revoke on <c>Admin/Passkeys</c> is the recovery for a lost
/// device. <b>A password change or reset leaves passkeys standing</b>, unlike API tokens, which a
/// reset deletes: they are the person's own daily sign-in, not a machine's, and nothing can add one
/// without the password,
/// so what a change cannot rule out is only a passkey added by somebody who proved themselves on
/// this browser - which both password pages tell the person to go and look for.
/// </para>
/// <para>
/// <b>Adding and removing one are mailed to the owner</b>, through <see cref="CredentialNotices"/>,
/// since whoever proved themselves on this browser need not be the owner. A rename is not. Both count
/// against <see cref="CredentialChangeLimit"/>: a removal before it is written, an addition when the
/// answer is stored - with the room checked when the ceremony starts as well, so a person is refused
/// before their device mints a credential that would not be kept.
/// </para>
/// <para>
/// <b>Offered only where the relying-party id covers the host</b>, as the login page's button is:
/// a credential minted here is bound to that name, and a ceremony from any other fails in the browser
/// with nothing to say why.
/// </para>
/// </remarks>
[Authorize]
[EnableRateLimiting(RateLimitPolicies.PasskeyChallenge)]
public class PasskeysModel : StatusMessagePageModel
{
    /// <summary>The handler that starts a registration ceremony; the one handler on this page the rate limit applies to.</summary>
    public const string BeginRegistrationHandler = "BeginRegistration";

    /// <summary>The longest name a passkey may be given. It is rendered in a table row and nowhere else.</summary>
    public const int NameMaxLength = 64;

    private readonly UserManager<HSUser> _users;
    private readonly RecentProof _proof;
    private readonly IPasskeyHandler<HSUser> _engine;
    private readonly PasskeyCeremonies _ceremonies;
    private readonly IOptionsMonitor<PasskeyAuthenticationOptions> _options;
    private readonly TimeProvider _time;
    private readonly IStringLocalizer<SharedResource> _localiser;
    private readonly CredentialNotices _notices;
    private readonly CredentialChangeLimit _limit;
    private readonly ILogger<PasskeysModel> _logger;

    public PasskeysModel(UserManager<HSUser> users,
                         RecentProof proof,
                         IPasskeyHandler<HSUser> engine,
                         PasskeyCeremonies ceremonies,
                         IOptionsMonitor<PasskeyAuthenticationOptions> options,
                         TimeProvider time,
                         IStringLocalizer<SharedResource> localiser,
                         CredentialNotices notices,
                         CredentialChangeLimit limit,
                         ILogger<PasskeysModel> logger)
    {
        _users = users;
        _proof = proof;
        _engine = engine;
        _ceremonies = ceremonies;
        _options = options;
        _time = time;
        _localiser = localiser;
        _notices = notices;
        _limit = limit;
        _logger = logger;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public IReadOnlyList<UserPasskeyInfo> Passkeys { get; private set; } = [];

    /// <summary>Whether a passkey can be added from the host this request arrived on.</summary>
    public bool PasskeysAvailable { get; private set; }

    /// <summary>Whether the person has proved themselves recently, so the add form is worth showing.</summary>
    public bool Proved { get; private set; }

    /// <summary>The relying-party id, for saying which address to come back by; null when none is configured.</summary>
    public string? ServerDomain { get; private set; }

    public class InputModel
    {
        [StringLength(NameMaxLength, ErrorMessage = "Passkeys_NameInvalid")]
        [Display(Name = "Passkeys_NameLabel")]
        public string? Name { get; set; }
    }

    /// <summary>
    /// Whether <paramref name="name"/> may be a passkey's name: something to show, within the length,
    /// with no control characters and none of the invisible marks that would let a name render
    /// deceptively in the table. What those are is <see cref="PrintableText"/>'s to say.
    /// </summary>
    public static bool IsAcceptableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > NameMaxLength)
        {
            return false;
        }

        return PrintableText.IsPrintable(name);
    }

    /// <summary>The credential id as the page and the forms spell it: base64url.</summary>
    public static string IdOf(UserPasskeyInfo passkey)
    {
        ArgumentNullException.ThrowIfNull(passkey);

        return Base64Url.EncodeToString(passkey.CredentialId);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        return await LoadAsync() ? Page() : NotFound();
    }

    /// <summary>
    /// The first half of adding a passkey: creation options for the browser, and a ceremony started.
    /// A POST so the antiforgery token guards it; 404 where passkeys are withheld. The recent proof is
    /// the filter's to demand, before this runs.
    /// </summary>
    [RequireRecentProof]
    public async Task<IActionResult> OnPostBeginRegistrationAsync(CancellationToken cancellationToken)
    {
        HSUser? user = await _users.GetUserAsync(User);

        if (user is null || !Scheme.Covers(Request.Host))
        {
            return NotFound();
        }

        if (!await _limit.HasRoomAsync(user.Id, cancellationToken))
        {
            // Answered as the script expects a refusal: a status it does not treat as success, and the
            // sentence to show.
            return new JsonResult(new { message = _localiser["CredentialChange_TooMany"].Value })
            {
                StatusCode = StatusCodes.Status429TooManyRequests,
            };
        }

        PasskeyCreationOptionsResult creation = await _engine.MakeCreationOptionsAsync(
            new PasskeyUserEntity
            {
                Id = user.Id.ToString(CultureInfo.InvariantCulture),
                Name = user.UserName!,
                DisplayName = user.UserName!,
            },
            HttpContext);

        _ceremonies.Begin(HttpContext, PasskeyCeremonies.Attestation, creation.AttestationState!);

        Response.Headers.CacheControl = CacheControlValues.NoStore;

        return Content(creation.CreationOptionsJson, "application/json; charset=utf-8");
    }

    /// <summary>
    /// The second half: the browser's attestation, verified against the ceremony started above and
    /// stored under the name given. The proof was demanded when the ceremony began, and the ceremony
    /// cookie is the evidence it was.
    /// </summary>
    public async Task<IActionResult> OnPostRegisterAsync(string? credential)
    {
        HSUser? user = await _users.GetUserAsync(User);

        if (user is null)
        {
            return NotFound();
        }

        await LoadAsync();

        // The length attribute is the browser's half; this is the character rule, which no attribute
        // states. An empty name is fine here and gets the dated default below.
        if (!string.IsNullOrWhiteSpace(Input.Name) && !IsAcceptableName(Input.Name))
        {
            ModelState.AddModelError("Input.Name", _localiser["Passkeys_NameInvalid"]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        PasskeyCeremonies.Outcome ceremony = _ceremonies.Take(HttpContext, PasskeyCeremonies.Attestation);

        if (!ceremony.Succeeded || string.IsNullOrWhiteSpace(credential))
        {
            _logger.LogInformation("Passkey registration refused for user {UserId}: {Reason}.",
                                   user.Id,
                                   ceremony.Succeeded ? "no credential was posted" : ceremony.Reason);

            return Refused();
        }

        PasskeyAttestationResult attested = await _engine.PerformAttestationAsync(new PasskeyAttestationContext
        {
            HttpContext = HttpContext,
            CredentialJson = credential,
            AttestationState = ceremony.EngineState,
        });

        if (!attested.Succeeded)
        {
            // The engine quotes fields of the posted credential in its reason, so it is cleaned and cut.
            _logger.LogInformation("Passkey registration refused for user {UserId}: {Reason}",
                                   user.Id,
                                   LogText.Clean(attested.Failure?.Message, PasskeyAuthenticationHandler.MaxLoggedFailureLength));

            return Refused();
        }

        // The ceremony was started for this account and the cookie is bound to this browser, so the
        // entity the engine hands back can only be this account's. Checked anyway: a mismatch here
        // would mean the ceremony state was not ours, and storing a credential under the wrong
        // account is the one outcome worse than refusing.
        if (!string.Equals(attested.UserEntity!.Id, user.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            _logger.LogWarning("Passkey registration refused: the ceremony named user {CeremonyUserId}, the session is user {UserId}.",
                               attested.UserEntity.Id,
                               user.Id);

            return Refused();
        }

        // The engine has checked which algorithm the key names, and not what the key is.
        PasskeyPublicKey? key = PasskeyPublicKey.Read(attested.Passkey!.PublicKey);

        if (key is null || key.Refusal is not null)
        {
            _logger.LogInformation("Passkey registration refused for user {UserId}: {Reason}.",
                                   user.Id,
                                   key is null ? "the public key could not be read" : key.Refusal);

            return Refused();
        }

        // Verified and for this account, so now it is answered; a record refused is a concurrent
        // copy of this request that got there first.
        if (_ceremonies.Spend(ceremony) is string notSpent)
        {
            _logger.LogInformation("Passkey registration refused for user {UserId}: {Reason}.", user.Id, notSpent);

            return Refused();
        }

        UserPasskeyInfo passkey = attested.Passkey;
        passkey.Name = string.IsNullOrWhiteSpace(Input.Name) ?
            _localiser["Passkeys_DefaultName", _time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)].Value :
            Input.Name.Trim();

        if (!await _limit.TryStartAsync(user.Id, HttpContext.RequestAborted))
        {
            ModelState.AddModelError(string.Empty, _localiser["CredentialChange_TooMany"]);

            return Page();
        }

        IdentityResult stored = await _users.AddOrUpdatePasskeyAsync(user, passkey);

        if (!stored.Succeeded)
        {
            _logger.LogError("Passkey registration for user {UserId} could not be stored.", user.Id);

            return Refused();
        }

        _logger.LogInformation("User {UserId} added passkey {PasskeyName}{Synced}, {PasskeyKey}.",
                               user.Id,
                               passkey.Name,
                               passkey.IsBackupEligible ? " (synced)" : string.Empty,
                               key.ToString());

        await _notices.TellAsync(user, CredentialChange.PasskeyAdded);

        StatusMessage = _localiser["Passkeys_Added"];
        StatusMessageKind = StatusKind.Success;

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRenameAsync(string? id, string? name)
    {
        HSUser? user = await _users.GetUserAsync(User);

        if (user is null || !TryDecode(id, out byte[] credentialId))
        {
            return NotFound();
        }

        string trimmed = name?.Trim() ?? string.Empty;

        if (!IsAcceptableName(trimmed))
        {
            await LoadAsync();
            ModelState.AddModelError(string.Empty, _localiser["Passkeys_NameInvalid"]);

            return Page();
        }

        UserPasskeyInfo? passkey = await _users.GetPasskeyAsync(user, credentialId);

        if (passkey is null)
        {
            StatusMessage = _localiser["Passkeys_Gone"];
            StatusMessageKind = StatusKind.Info;

            return RedirectToPage();
        }

        passkey.Name = trimmed;
        IdentityResult renamed = await _users.AddOrUpdatePasskeyAsync(user, passkey);

        // The new name is saved with the account row, so a refused row leaves the old name standing.
        if (!renamed.Succeeded)
        {
            _logger.LogWarning("User {UserId}'s passkey was not renamed: {IdentityErrorCodes}.",
                               user.Id,
                               string.Join(", ", renamed.Errors.Select(error => error.Code)));

            StatusMessage = _localiser["Passkeys_RenameFailed"];
            StatusMessageKind = StatusKind.Danger;

            return RedirectToPage();
        }

        StatusMessage = _localiser["Passkeys_Renamed"];
        StatusMessageKind = StatusKind.Success;

        return RedirectToPage();
    }

    [RequireRecentProof]
    public async Task<IActionResult> OnPostRemoveAsync(string? id)
    {
        HSUser? user = await _users.GetUserAsync(User);

        if (user is null || !TryDecode(id, out byte[] credentialId))
        {
            return NotFound();
        }

        // Looked up first because the store's remove says nothing about whether there was anything
        // to remove - and "already gone" covers somebody else's id too, rather than reporting on the
        // existence of other people's credentials.
        UserPasskeyInfo? passkey = await _users.GetPasskeyAsync(user, credentialId);

        if (passkey is null)
        {
            StatusMessage = _localiser["Passkeys_Gone"];
            StatusMessageKind = StatusKind.Info;

            return RedirectToPage();
        }

        if (!await _limit.TryStartAsync(user.Id, HttpContext.RequestAborted))
        {
            StatusMessage = _localiser["CredentialChange_TooMany"];
            StatusMessageKind = StatusKind.Warning;

            return RedirectToPage();
        }

        IdentityResult removed = await _users.RemovePasskeyAsync(user, credentialId);

        // The deletion is saved with the account row, in one transaction, so a failed result means
        // the passkey is still there: the page says so and nobody is told it went. What failed is the
        // account's own row - a name or address the user validators now refuse, or an update that
        // raced this one. The codes only: a description can carry the username.
        if (!removed.Succeeded)
        {
            _logger.LogWarning("User {UserId}'s passkey {PasskeyName} was not removed: {IdentityErrorCodes}.",
                               user.Id,
                               passkey.Name,
                               string.Join(", ", removed.Errors.Select(error => error.Code)));

            StatusMessage = _localiser["Passkeys_RemoveFailed"];
            StatusMessageKind = StatusKind.Danger;

            return RedirectToPage();
        }

        _logger.LogInformation("User {UserId} removed passkey {PasskeyName}.", user.Id, passkey.Name);

        await _notices.TellAsync(user, CredentialChange.PasskeyRemoved);

        StatusMessage = _localiser["Passkeys_Removed"];
        StatusMessageKind = StatusKind.Success;

        return RedirectToPage();
    }

    private PasskeyAuthenticationOptions Scheme => _options.Get(Schemes.Passkey);

    private IActionResult Refused()
    {
        ModelState.AddModelError(string.Empty, _localiser["Passkeys_RegistrationFailed"]);

        return Page();
    }

    private static bool TryDecode(string? id, out byte[] credentialId)
    {
        credentialId = [];

        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        try
        {
            credentialId = Base64Url.DecodeFromChars(id);

            return credentialId.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<bool> LoadAsync()
    {
        HSUser? user = await _users.GetUserAsync(User);

        if (user is null)
        {
            return false;
        }

        Passkeys = [.. await _users.GetPasskeysAsync(user)];
        PasskeysAvailable = Scheme.Covers(Request.Host);
        Proved = _proof.IsProved(HttpContext, user.Id);
        ServerDomain = Scheme.IsConfigured ? Scheme.ServerDomain!.Trim() : null;

        return true;
    }
}
