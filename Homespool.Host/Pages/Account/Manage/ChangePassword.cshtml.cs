// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Localisation;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Account.Manage;

[Authorize]
[NoRecentProof("Takes the current password itself, which is the proof, or checks for a passkey proof in its place.")]
public class ChangePasswordModel : StatusMessagePageModel
{
    private readonly UserManager<HSUser> _userManager;
    private readonly LocalSignIn _signIn;
    private readonly StepUpGate _stepUp;
    private readonly StepUpText _stepUpText;
    private readonly RecentProof _proof;
    private readonly CredentialNotices _notices;
    private readonly CredentialChangeLimit _limit;
    private readonly IOptionsMonitor<PasskeyAuthenticationOptions> _passkeys;
    private readonly IStringLocalizer<SharedResource> _localiser;
    private readonly ILogger<ChangePasswordModel> _logger;

    public ChangePasswordModel(UserManager<HSUser> userManager,
                               LocalSignIn signIn,
                               StepUpGate stepUp,
                               StepUpText stepUpText,
                               RecentProof proof,
                               CredentialNotices notices,
                               CredentialChangeLimit limit,
                               IOptionsMonitor<PasskeyAuthenticationOptions> passkeys,
                               IStringLocalizer<SharedResource> localiser,
                               ILogger<ChangePasswordModel> logger)
    {
        _userManager = userManager;
        _signIn = signIn;
        _stepUp = stepUp;
        _stepUpText = stepUpText;
        _proof = proof;
        _notices = notices;
        _limit = limit;
        _passkeys = passkeys;
        _localiser = localiser;
        _logger = logger;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>
    /// Whether this account has a local password at all. False means it signs in with an external
    /// provider, and <b>the view shows an explanation instead of the form</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The scaffolded page redirects such an account to <c>./SetPassword</c>, and this one answers
    /// instead.</b> That page went with the Identity.UI package, and an unresolvable
    /// <c>RedirectToPage</c> throws in the executor rather than answering - a <b>500</b> for exactly the
    /// accounts an external provider creates, since every other creation path sets a password.
    /// </para>
    /// <para>
    /// <b>An account whose credential is the provider does not get a local one</b>, so there is nothing
    /// to offer - only something to say. <c>ForgotPassword</c> is gated for the same reason and by the
    /// same test; between them there is no route to a password for such an account.
    /// </para>
    /// </remarks>
    public bool HasPassword { get; private set; }

    /// <summary>
    /// Whether this session was proved by a passkey within <see cref="RecentProof.Window"/>, so the
    /// form does not ask for the current password.
    /// </summary>
    public bool ProvedByPasskey { get; private set; }

    /// <summary>Whether this account has a passkey that works on this host, to offer in place of the current password.</summary>
    public bool PasskeysAvailable { get; private set; }

    public class InputModel
    {
        [Required]
        [DataType(DataType.Password)]
        [Display(Name = "Manage_CurrentPassword")]
        public string OldPassword { get; set; } = string.Empty;

        [Required]
        [StringLength(100, ErrorMessage = "Validation_Length", MinimumLength = IdentityConfiguration.MinimumPasswordLength)]
        [DataType(DataType.Password)]
        [Display(Name = "Manage_NewPassword")]
        public string NewPassword { get; set; } = string.Empty;

        [DataType(DataType.Password)]
        [Display(Name = "Manage_ConfirmNewPassword")]
        [Compare("NewPassword", ErrorMessage = "Validation_NewPasswordMismatch")]
        public string? ConfirmPassword { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        HSUser? user = await _userManager.GetUserAsync(User);
        if (user == null)
        {
            return NotFound();
        }

        await LoadAsync(user);

        return Page();
    }

    /// <summary>
    /// Changes the password, and changes nothing else the account holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The current password is a step-up, and is counted as one.</b> It is checked through
    /// <see cref="StepUpGate.PasswordAsync"/> before anything is changed, so a wrong one backs off the
    /// account's step-ups and a backed-off account is refused before the password is compared. Passed
    /// straight to <c>ChangePasswordAsync</c>, which counts nothing, it could be guessed at request rate
    /// by whoever holds the session - and this page asks for no recent proof precisely because the
    /// current password is the proof. The account lockout is left alone, as on every step-up: a session
    /// holder guessing here must not be able to lock the owner out of signing in. An account that is
    /// already locked out is refused here too, for as long as the lockout lasts.
    /// </para>
    /// <para>
    /// <b>A recent passkey proof stands in for the current password</b>, for somebody who has forgotten
    /// it. The mailed reset needs a mail server and a recovery invite needs a second administrator, so
    /// without this a sole administrator could change every setting but not their own password. Only a
    /// passkey: a proof earned by the password came from somebody who has it to type, and accepting
    /// that one would leave the page asking for nothing for the rest of the window. A current password
    /// that is posted is always checked, whatever the session has proved.
    /// </para>
    /// <para>
    /// <b>The owner is told of every change</b>, through <see cref="CredentialNotices"/>, since the session
    /// making it may not be theirs. <see cref="CredentialChangeLimit"/> spaces the changes, so a loop
    /// cannot mail them at request rate: a passkey proof is not used up by using it.
    /// </para>
    /// <para>
    /// <b>A password change does not revoke this account's API tokens</b>, and the asymmetry with
    /// <c>Account/ResetPassword</c>, which does, is the point. This form takes the current password or
    /// a passkey inside a live session, so it is overwhelmingly a rotation by somebody in possession
    /// of their account, and breaking every script they run is a poor answer to routine hygiene. The
    /// reset path is where somebody locked out of a compromised account arrives, and there the tokens
    /// go. An account whose tokens must die while its owner still holds it has two other routes: the
    /// owner revokes them on <c>Manage/ApiTokens</c>, or an administrator does on <c>Admin/Users</c>.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnPostAsync()
    {
        HSUser? user = await _userManager.GetUserAsync(User);
        if (user == null)
        {
            return NotFound();
        }

        await LoadAsync(user);

        // Checked on the post as well, not only rendered. The GET withholds the form; that keeps an
        // external account from being offered something it cannot have, and keeps nothing at all from
        // a hand-made request. ChangePasswordAsync would refuse this anyway - there is no old password
        // to match - but as a validation error about the wrong thing, which reads as "you typed your
        // current password incorrectly" to somebody who has never had one.
        if (!HasPassword)
        {
            return Page();
        }

        bool byPasskey = ProvedByPasskey && string.IsNullOrEmpty(Input.OldPassword);

        if (byPasskey)
        {
            // The form did not ask for it. Without the proof the requirement stands, so a window that
            // closed while the form was open is answered by asking for the current password.
            ModelState.Remove($"{nameof(Input)}.{nameof(InputModel.OldPassword)}");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (!byPasskey)
        {
            StepUpResult proof = await _stepUp.PasswordAsync(HttpContext, Input.OldPassword);

            if (!proof.Succeeded)
            {
                ModelState.AddModelError(string.Empty, _stepUpText.Describe(proof));

                return Page();
            }
        }

        if (!await _limit.TryStartPasswordAsync(user.Id, HttpContext.RequestAborted))
        {
            ModelState.AddModelError(string.Empty, _localiser["CredentialChange_TooMany"]);

            return Page();
        }

        IdentityResult changePasswordResult;

        if (byPasskey)
        {
            string token = await _userManager.GeneratePasswordResetTokenAsync(user);

            changePasswordResult = await _userManager.ResetPasswordAsync(user, token, Input.NewPassword);
        }
        else
        {
            changePasswordResult = await _userManager.ChangePasswordAsync(user, Input.OldPassword, Input.NewPassword);
        }

        if (!changePasswordResult.Succeeded)
        {
            await _limit.ReturnPasswordAsync(user.Id, HttpContext.RequestAborted);

            foreach (IdentityError error in changePasswordResult.Errors)
            {
                ModelState.AddModelError(string.Empty, error.Description);
            }

            return Page();
        }

        // Counted, not revoked. A passkey is the person's daily sign-in, and losing it on every
        // password change would mean re-enrolling every device every time; and adding one takes a
        // recent proof, so a hijacked session alone cannot have planted one. What a change cannot
        // rule out is a passkey added by somebody who KNEW the password, so the person is told to
        // look, with the list one click away.
        int passkeys = (await _userManager.GetPasskeysAsync(user)).Count;

        await _signIn.RefreshSignInAsync(HttpContext, user);

        _logger.LogInformation("User {UserId} changed their password, proved by {AuthenticationMethod}.",
                               user.Id,
                               byPasskey ? PasskeyAuthenticationHandler.AuthenticationMethod : UserPasswordAuthenticationHandler.AuthenticationMethod);

        await _notices.TellAsync(user, CredentialChange.PasswordChanged);

        string message = _localiser["Manage_PasswordChanged"];

        if (passkeys > 0)
        {
            message += " " + _localiser["Manage_PasswordChangedPasskeys", passkeys];
        }

        StatusMessage = message;
        StatusMessageKind = StatusKind.Success;

        return RedirectToPage();
    }

    private async Task LoadAsync(HSUser user)
    {
        HasPassword = await _userManager.HasPasswordAsync(user);
        ProvedByPasskey = _proof.IsProvedBy(HttpContext, user.Id, PasskeyAuthenticationHandler.AuthenticationMethod);
        PasskeysAvailable = _passkeys.Get(Schemes.Passkey).Covers(Request.Host) &&
                            (await _userManager.GetPasskeysAsync(user)).Count > 0;
    }
}
