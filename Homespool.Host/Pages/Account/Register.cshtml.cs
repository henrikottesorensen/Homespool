// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Localisation;
using Homespool.Host.Mail;
using Homespool.Host.Notifications;
using Homespool.Host.Services;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Account;

/// <summary>
/// Invite-accept page. Registration is invite-only: this page is reachable
/// only with a valid, unexpired, unused invite token, and creates the account bound to the invite's
/// email. It replaces the public self-service registration the Identity scaffold shipped with.
/// </summary>
[AllowAnonymous] // The invite token is the credential here, not a session.
public class RegisterModel : PageModel
{
    /// <summary>Both types: this page creates accounts and is where a recovery is redeemed.</summary>
    private static readonly InvitationType[] RedeemableHere = [InvitationType.Signup, InvitationType.Recovery];

    private readonly LocalSignIn _signIn;
    private readonly LocalSignInRules _rules;
    private readonly ExternalSignIn _externalSignIn;
    private readonly UserManager<HSUser> _userManager;
    private readonly IUserStore<HSUser> _userStore;
    private readonly IUserEmailStore<HSUser> _emailStore;
    private readonly ILogger<RegisterModel> _logger;
    private readonly IEmailSender _emailSender;
    private readonly AccountConfirmationPolicy _accountConfirmationPolicy;
    private readonly InvitationService _invitationService;
    private readonly TeamService _teamService;
    private readonly UnitOfWork _unitOfWork;
    private readonly ApiTokenService _apiTokens;
    private readonly NotificationDestinationService _destinations;
    private readonly TimeProvider _time;
    private readonly IStringLocalizer<SharedResource> _localiser;

    public RegisterModel(UserManager<HSUser> userManager,
                         IUserStore<HSUser> userStore,
                         LocalSignIn signIn,
                         LocalSignInRules rules,
                         ExternalSignIn externalSignIn,
                         ILogger<RegisterModel> logger,
                         IEmailSender emailSender,
                         AccountConfirmationPolicy accountConfirmationPolicy,
                         InvitationService invitationService,
                         TeamService teamService,
                         UnitOfWork unitOfWork,
                         ApiTokenService apiTokens,
                         NotificationDestinationService destinations,
                         TimeProvider time,
                         IStringLocalizer<SharedResource> localiser)
    {
        _userManager = userManager;
        _userStore = userStore;
        _emailStore = GetEmailStore();
        _signIn = signIn;
        _rules = rules;
        _externalSignIn = externalSignIn;
        _logger = logger;
        _emailSender = emailSender;
        _accountConfirmationPolicy = accountConfirmationPolicy;
        _time = time;
        _localiser = localiser;
        _invitationService = invitationService;
        _teamService = teamService;
        _unitOfWork = unitOfWork;
        _apiTokens = apiTokens;
        _destinations = destinations;
    }

    /// <summary>Invite uuid, carried in the accept link and echoed back on post via a hidden field.</summary>
    [BindProperty(SupportsGet = true)]
    public Guid InviteUuid { get; set; }

    /// <summary>The Base64Url-encoded invite token from the accept link.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public string? ReturnUrl { get; set; }

    /// <summary>True when the invite validated; the view shows the password form only then.</summary>
    public bool InviteValid { get; private set; }

    /// <summary>The invite's bound email, shown read-only. The account is created as this address.</summary>
    public string? Email { get; private set; }

    /// <summary>
    /// Registered external providers, so an invitee can accept with one <em>instead of</em> setting a
    /// password — arriving with the provider as their only credential.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the token door's entry point, and it is the stronger of the two.</b> The invite's id
    /// and token ride through the provider round trip, so the callback spends the invite on proof the
    /// invitee holds the emailed secret and never consults the provider's claims. The other door —
    /// matching an outstanding invite against a provider-asserted address — trusts
    /// <c>email_verified</c> instead, which is why it is off by default.
    /// </para>
    /// <para>
    /// <b>Without this button the safer door had no UI</b>, so an operator who wanted provider-only
    /// accounts had to switch the weaker one on to get them. That is the wrong way round, and it is
    /// the reason this exists (Henrik, 2026-08-22).
    /// </para>
    /// <para>
    /// <b>Not offered on a recovery.</b> The provider path only ever creates an account and refuses a
    /// recovery invite however it arrives, so a recovery is redeemed with a password on this page and
    /// nowhere else. Hiding the button is presentation; the refusal is what holds.
    /// </para>
    /// </remarks>
    public IList<AuthenticationScheme> ExternalLogins { get; private set; } = [];

    /// <summary>
    /// The account's username when <see cref="Recovering"/>. Shown read-only and never re-chosen: it
    /// is already theirs, and letting an invite rename an account is not a thing this flow is for.
    /// </summary>
    public string? ExistingUsername { get; private set; }

    /// <summary>
    /// True when this invite is a <b>recovery</b> an administrator issued for an account whose owner
    /// lost their credentials: redeeming it sets a new password on that account rather than creating
    /// one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It names its account by id</b>, so nothing about the address decides who is recovered - an
    /// address change between issuing and redeeming cannot retarget it, and the page shows whose
    /// account it is before anything is typed.
    /// </para>
    /// <para>
    /// <b>The proof is the same as any invite's</b>: single-use, expiring, and presented with its
    /// token. What differs is what redeeming does, and that an administrator had to name the subject
    /// to issue it at all.
    /// </para>
    /// </remarks>
    public bool Recovering { get; private set; }

    /// <summary>Whether redeeming this recovery also clears the account's authenticator.</summary>
    public bool RecoveryClearsTwoFactor { get; private set; }

    public class InputModel
    {
        /// <summary>
        /// The sign-in name, and what the interface calls this person.
        /// </summary>
        /// <remarks>
        /// The one thing on this form the invitee chooses about their identity - the address is the
        /// invite's and is never taken from what they typed. Only the length is checked
        /// here; the character set and uniqueness belong to Identity's <c>UserValidator</c>.
        /// </remarks>
        [Required]
        [StringLength(HSUser.UsernameMaxLength)]
        [Display(Name = "Account_Username")]
        public string Username { get; set; } = string.Empty;

        [Required]
        [StringLength(100, ErrorMessage = "Validation_Length", MinimumLength = IdentityConfiguration.MinimumPasswordLength)]
        [DataType(DataType.Password)]
        [Display(Name = "Account_Password")]
        public string Password { get; set; } = string.Empty;

        [DataType(DataType.Password)]
        [Display(Name = "Account_ConfirmPassword")]
        [Compare(nameof(Password), ErrorMessage = "Validation_PasswordMismatch")]
        public string? ConfirmPassword { get; set; }
    }

    public async Task OnGetAsync(string? returnUrl, CancellationToken cancellationToken)
    {
        ReturnUrl = returnUrl;

        Invitation? invitation = await _invitationService.ValidateAsync(InviteUuid, DecodeToken(Code), RedeemableHere, cancellationToken);

        InviteValid = invitation is not null;
        Email = invitation?.Email;

        if (invitation is not null &&
            await ResolveExistingAccountAsync(invitation) is null &&
            Recovering)
        {
            // Shown as the dead link it is, rather than as a form whose submission can only fail.
            InviteValid = false;
        }

        ExternalLogins = [.. await _externalSignIn.ProvidersAsync()];
    }

    /// <summary>
    /// The account this invite concerns, if there is one: the account a recovery names, or whatever
    /// already holds the invited address.
    /// </summary>
    /// <remarks>
    /// <b>Finding one is no longer a reason to adopt it.</b> An invite that is not a recovery creates
    /// an account or is refused - re-credentialing one that exists happens only through a recovery an
    /// administrator issued for it by name. Until 2026-09-12 an address holding a password-less
    /// account was adopted instead, which meant an ordinary invite could silently re-credential a
    /// working provider account, and could bring a deactivated one back under the invite-holder's
    /// password.
    /// </remarks>
    private async Task<HSUser?> ResolveExistingAccountAsync(Invitation invitation)
    {
        if (invitation.Type == InvitationType.Recovery)
        {
            // Set before the lookup, not after it: a recovery whose account cannot be found is still
            // a recovery, and the caller refuses it as one. Deciding it by whether the lookup
            // succeeded would hand a missing account to the signup branch below.
            Recovering = true;
            RecoveryClearsTwoFactor = invitation.ClearsTwoFactor;

            // Named, not looked up: the address on a recovery is where the link was sent, and the id
            // is who it is for. A miss means the account is gone, which is a recovery that can no
            // longer be redeemed rather than one to redirect at somebody else.
            HSUser? subject = await _userManager.FindByIdAsync(invitation.RecoversUserId!.Value.ToString(CultureInfo.InvariantCulture));

            ExistingUsername = subject?.UserName;

            return subject;
        }

        return await _userManager.FindByEmailAsync(invitation.Email);
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl, CancellationToken cancellationToken)
    {
        returnUrl = Url.LocalOrHome(returnUrl);
        ReturnUrl = returnUrl;

        // Re-validate on post: the token could be tampered with, and the invite could have expired or
        // been spent since the form was rendered.
        Invitation? invitation = await _invitationService.ValidateAsync(InviteUuid, DecodeToken(Code), RedeemableHere, cancellationToken);

        if (invitation is null)
        {
            InviteValid = false;

            return Page();
        }

        InviteValid = true;
        Email = invitation.Email;

        HSUser? existing = await ResolveExistingAccountAsync(invitation);

        if (Recovering)
        {
            if (existing is null)
            {
                // The account this recovery names is gone. Nothing to give back, and nothing to
                // create in its place: an invite that says "recover" is not an invite that says
                // "register".
                InviteValid = false;

                return Page();
            }

            ModelState.Remove($"{nameof(Input)}.{nameof(InputModel.Username)}");

            if (!ModelState.IsValid)
            {
                return Page();
            }

            return await RecoverAsync(existing, invitation, returnUrl, cancellationToken);
        }

        if (existing is not null)
        {
            // The address already has an account that works. Refused rather than attempted, because
            // what CreateAsync answers here is a duplicate-address validation error, which reads as a
            // problem with the form rather than as "this invite is for somebody who can already sign
            // in" - and is what this page did before the branch below existed.
            ModelState.AddModelError(string.Empty, _localiser["Account_InviteAddressAlreadyActive"]);

            return Page();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        HSUser user = new();

        // One transaction wraps the account, its team(s) and spending the invite - mirroring Setup.
        // Any early return before CommitAsync disposes the transaction uncommitted, rolling back every
        // write made through it, so no failure path needs a compensating delete.
        await using IDbContextTransaction transaction = await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            // The address is bound to the invite, never anything the invitee typed. The
            // username is theirs to pick: it is not an identity the invite confers, and it cannot be
            // used to reach anything the invite did not already grant.
            await _userStore.SetUserNameAsync(user, Usernames.Prepare(Input.Username), cancellationToken);
            await _emailStore.SetEmailAsync(user, invitation.Email, cancellationToken);

            _accountConfirmationPolicy.Apply(user);

            IdentityResult createResult = await _userManager.CreateAsync(user, Input.Password);

            if (!createResult.Succeeded)
            {
                AddErrors(createResult);

                return Page();
            }

            // Every user gets their own default team, so printer-claim identity resolution (step 7)
            // always has one. A team-scoped invite additionally joins that existing team.
            await _teamService.AddDefaultTeamAsync(user.Id, _time.GetUtcNow(), cancellationToken);

            if (invitation.TeamId is int teamId)
            {
                await _teamService.AddMemberAsync(teamId, user.Id, CapabilityPresets.Operator,
                                                  cancellationToken);
            }

            if (!await _invitationService.TryMarkUsedAsync(invitation, cancellationToken))
            {
                // Revoked or spent since it was validated above. The same answer as an invite that
                // was dead on arrival, and nothing this transaction wrote survives.
                InviteValid = false;

                return Page();
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            // Both, because an update or delete run as one statement throws the provider's exception
            // unwrapped.
            _logger.LogError(ex, "Failed to accept invitation {InviteUuid}; rolling back the account.", InviteUuid);
            ModelState.AddModelError(string.Empty, _localiser["Account_RegistrationFailed"]);

            return Page();
        }

        _logger.LogInformation("Invitation {InviteUuid} accepted; account created for {Email}.", InviteUuid, invitation.Email);

        // Follow AccountConfirmationPolicy: when SMTP is configured the account is
        // unconfirmed, so send the confirmation mail and hold at RegisterConfirmation; otherwise it is
        // already confirmed and we can sign straight in.
        if (!user.EmailConfirmed)
        {
            // No stored language to prefer: the account was created above without one, and the person
            // who accepted the invitation is the person who reads this.
            return await HoldForConfirmationAsync(user, invitation.Email, language: null, returnUrl);
        }

        await _signIn.SignInAsync(HttpContext, user, isPersistent: false);

        return LocalRedirect(returnUrl);
    }

    /// <summary>
    /// Gives an account back to its owner: a new password, optionally a cleared authenticator, its API
    /// tokens revoked and its browsers unsubscribed - on an invite an administrator issued naming that
    /// account.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The password is reset, never added.</b> <c>ResetPasswordAsync</c> writes the hash whether or
    /// not one exists, so the one method serves an account that forgot its password and one that never
    /// had a local credential. Removing a password is what nothing here may do - one administrator
    /// always retaining one is what keeps a deployment from locking itself out.
    /// </para>
    /// <para>
    /// <b>An account with no password loses its provider logins.</b> A password beside a live provider
    /// link is the parallel credential the account rules refuse, so a recovery of a provider account is
    /// a swap rather than an addition.
    /// An account that already had a password keeps whatever it holds; the recovery is not a tidy-up.
    /// </para>
    /// <para>
    /// <b>The tokens go, and so do the notification destinations.</b> A recovery is somebody locked out
    /// of an account they may no longer have been alone in - the same reasoning that makes
    /// <c>Account/ResetPassword</c> revoke, and the opposite of a password change made from inside a
    /// live session.
    /// </para>
    /// <para>
    /// <b>The second factor is cleared only when the invite says so</b> - the authenticator and the
    /// recovery codes together. Restoring a password gives the account back to somebody who can still
    /// prove possession of their device; clearing the second factor as well hands whoever holds the
    /// link the entire account, which is a thing an administrator decides deliberately when issuing.
    /// </para>
    /// <para>
    /// <b>One transaction, and the mail is outside it.</b> Every half-done state here is worse than
    /// either end - a cleared authenticator on an unchanged password, or a spent invite that changed
    /// nothing - and telling the owner is not part of the write.
    /// </para>
    /// </remarks>
    private async Task<IActionResult> RecoverAsync(HSUser subject, Invitation invitation, string returnUrl,
                                                   CancellationToken cancellationToken)
    {
        // A closed account is not recoverable, and saying so beats a redemption that appears to work
        // and then cannot sign in: the sign-in gate refuses it whatever credential it now holds.
        if (subject.DeactivatedAt is not null)
        {
            ModelState.AddModelError(string.Empty, _localiser["Account_RecoveryDeactivated"]);

            return Page();
        }

        bool hadPassword = await _userManager.HasPasswordAsync(subject);
        int revoked;
        int silenced;

        await using IDbContextTransaction transaction = await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            string resetToken = await _userManager.GeneratePasswordResetTokenAsync(subject);
            IdentityResult reset = await _userManager.ResetPasswordAsync(subject, resetToken, Input.Password);

            if (!reset.Succeeded)
            {
                AddErrors(reset);

                return Page();
            }

            if (!hadPassword)
            {
                foreach (UserLoginInfo login in await _userManager.GetLoginsAsync(subject))
                {
                    IdentityResult removed =
                        await _userManager.RemoveLoginAsync(subject, login.LoginProvider, login.ProviderKey);

                    if (!removed.Succeeded)
                    {
                        AddErrors(removed);

                        return Page();
                    }
                }
            }

            if (invitation.ClearsTwoFactor)
            {
                // The flag, the key and the recovery codes, as Manage/ResetAuthenticator clears them:
                // the old key or the old codes left standing are a second factor that comes back into
                // force without anybody holding the device.
                HSUserManager users = _userManager as HSUserManager ??
                                      throw new NotSupportedException("Clearing two-factor needs HSUserManager.");

                IdentityResult cleared = await users.ClearTwoFactorAsync(subject);

                if (!cleared.Succeeded)
                {
                    AddErrors(cleared);

                    return Page();
                }
            }

            revoked = await _apiTokens.RevokeAllForUserAsync(subject.Id, cancellationToken);
            silenced = await _destinations.RemoveAllAsync(subject.Id, cancellationToken);

            if (!await _invitationService.TryMarkUsedAsync(invitation, cancellationToken))
            {
                // Revoked or spent since it was validated above. The same answer as an invite that
                // was dead on arrival, and nothing this transaction wrote survives.
                InviteValid = false;

                return Page();
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            // Both, because an update or delete run as one statement throws the provider's exception
            // unwrapped.
            _logger.LogError(ex, "Failed to redeem recovery invitation {InviteUuid}; rolling back.", InviteUuid);
            ModelState.AddModelError(string.Empty, _localiser["Account_RegistrationFailed"]);

            return Page();
        }

        _logger.LogWarning(
            "Recovery invitation {InviteUuid} redeemed for user {UserId}; two-factor cleared: {ClearedTwoFactor}; {RevokedTokenCount} API tokens revoked; {RemovedDestinationCount} notification destinations removed.",
            InviteUuid,
            subject.Id,
            invitation.ClearsTwoFactor,
            revoked,
            silenced);

        // The owner's only signal, if this recovery was not theirs. Sent to the account's own address
        // rather than the invite's, which is the same string today and need not stay so, and written in
        // the account's language: the browser redeeming the link is exactly the one that may not be
        // the owner's. The page says nothing about the notice either way, for the same reason.
        (string noticeSubject, string noticeBody) = UserCultures.InCulture(subject.Language, () => (
            _localiser["Email_RecoveredSubject"].Value,
            _localiser["Email_RecoveredBody"].Value));

        if (await _emailSender.SendEmailAsync(IdentityConfiguration.EmailOf(subject), noticeSubject, noticeBody) == EmailSendResult.Failed)
        {
            _logger.LogWarning("User {UserId} was recovered, and the notice to the account's address could not be sent.", subject.Id);
        }

        // What follows a proved password anywhere else: the account may be locked out or unconfirmed,
        // and a recovery is not a way around either.
        switch (await _rules.PreSignInCheckAsync(subject))
        {
            case SignInRefusal.LockedOut:
                _logger.LogWarning("Recovered account {UserId} is locked out.", subject.Id);

                return RedirectToPage("./Lockout");

            case SignInRefusal.NotAllowed when !subject.EmailConfirmed:
                return await HoldForConfirmationAsync(subject, IdentityConfiguration.EmailOf(subject), subject.Language, returnUrl);

            case SignInRefusal.NotAllowed:
                ModelState.AddModelError(string.Empty, _localiser["Account_InvalidLogin"]);

                return Page();
        }

        // An account that still holds an authenticator is still owed its code. A recovery restores a
        // password and, when the administrator said so, clears the second factor - and where they did
        // not say so, signing the holder straight in would quietly deliver the half they withheld.
        if (await _signIn.OwesSecondFactorAsync(HttpContext, subject))
        {
            await _signIn.BeginSecondFactorAsync(HttpContext, subject);

            return RedirectToPage("./LoginWith2fa", new { ReturnUrl = returnUrl, RememberMe = false });
        }

        await _signIn.SignInAsync(HttpContext, subject, isPersistent: false);

        return LocalRedirect(returnUrl);
    }

    /// <summary>
    /// Sends <paramref name="user"/> the confirmation mail and holds at <c>RegisterConfirmation</c>:
    /// the account is not signed in until the address answers.
    /// </summary>
    /// <param name="user">The account to confirm.</param>
    /// <param name="email">The address the mail goes to.</param>
    /// <param name="language">
    /// The account's stored language, or null to write in the request's - which is right only when
    /// the account has none yet.
    /// </param>
    /// <param name="returnUrl">Where to go once confirmed.</param>
    private async Task<IActionResult> HoldForConfirmationAsync(HSUser user, string email, string? language, string returnUrl)
    {
        string confirmToken = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        confirmToken = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(confirmToken));
        string callbackUrl = EmailedToken.Link(Url, "/Account/ConfirmEmail", new { userUuid = user.Uuid, code = confirmToken, returnUrl });

        (string subject, string body) = UserCultures.InCulture(language, () => (
            _localiser["Email_ConfirmSubject"].Value,
            _localiser["Email_ConfirmBody", HtmlEncoder.Default.Encode(callbackUrl)].Value));

        EmailSendResult sendResult = await _emailSender.SendEmailAsync(email, subject, body);

        bool emailFailed = sendResult == EmailSendResult.Failed;

        return RedirectToPage("RegisterConfirmation", new { email, returnUrl, emailFailed });
    }

    /// <summary>Reverses the Base64Url encoding the accept link uses. Null/invalid input yields null.</summary>
    private static string? DecodeToken(string? code)
    {
        return EmailedToken.Decode(code);
    }

    private void AddErrors(IdentityResult result)
    {
        foreach (IdentityError error in result.Errors)
        {
            ModelState.AddModelError(string.Empty, error.Description);
        }
    }

    private IUserEmailStore<HSUser> GetEmailStore()
    {
        if (!_userManager.SupportsUserEmail)
        {
            throw new NotSupportedException("The default UI requires a user store with email support.");
        }

        return (IUserEmailStore<HSUser>)_userStore;
    }
}
