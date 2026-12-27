using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Authorisation;
using Homespool.Host.Localisation;
using Homespool.Host.Mail;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Admin.Users;

/// <summary>
/// One account, everything it can sign in with, and the four things an administrator may do to it:
/// close it, reopen it, revoke its API tokens, and lift what is holding it out.
/// </summary>
/// <remarks>
/// <para>
/// <b>What stands between a session and these acts is a recent proof</b>, earned at
/// <c>Account/Reauthenticate</c> and good for <see cref="RecentProof.Window"/> - so this page
/// asks for nothing itself. A password field beside every button would be retyped until it stopped
/// being read, and on a page about somebody else's account it also asks a confusing question: whose
/// password is this? The reason for having a gate at all is unchanged - a session says only that a
/// browser signed in once, and closing an account is exactly what a walk-up on an unlocked
/// administrator's browser would want to do.
/// </para>
/// <para>
/// <b>The listings are read-only except where an administrator is the only one who can act.</b>
/// Passkeys have a revoke because losing the device one lives on leaves a credential the owner
/// cannot remove; tokens revoke as a set, because the case that brings somebody to this page is a
/// compromised account rather than one awkward script. There is no per-token button for that reason,
/// and no delete for the account at all.
/// </para>
/// </remarks>
[Authorize(Policy = Policies.Administrator)]
[RequireRecentProof]
public class DetailModel : StatusMessagePageModel
{
    private readonly HomespoolDbContext _context;
    private readonly UserManager<HSUser> _users;
    private readonly UserAdministration _administration;
    private readonly TeamService _teams;
    private readonly InvitationService _invitations;
    private readonly IEmailSender _emailSender;
    private readonly CapabilityText _capabilities;
    private readonly IStringLocalizer<SharedResource> _localiser;
    private readonly TimeProvider _time;
    private readonly ILogger<DetailModel> _logger;

    /// <summary>
    /// The account's stored language, for mail written to its owner. Not a page property: the page
    /// shows nothing of it.
    /// </summary>
    private string? _accountLanguage;

    public DetailModel(HomespoolDbContext context,
                       UserManager<HSUser> users,
                       UserAdministration administration,
                       TeamService teams,
                       InvitationService invitations,
                       IEmailSender emailSender,
                       CapabilityText capabilities,
                       IStringLocalizer<SharedResource> localiser,
                       TimeProvider time,
                       ILogger<DetailModel> logger)
    {
        _context = context;
        _users = users;
        _administration = administration;
        _teams = teams;
        _invitations = invitations;
        _emailSender = emailSender;
        _capabilities = capabilities;
        _localiser = localiser;
        _time = time;
        _logger = logger;
    }

    /// <summary>One of this account's passkeys.</summary>
    public sealed record PasskeyRow(string Id, string? Name, DateTimeOffset CreatedAt, bool Synced);

    /// <summary>One of this account's API tokens. Named and dated; the secret is not recoverable.</summary>
    public sealed record TokenRow(string? Name, string Scope, DateTimeOffset CreatedAt);

    /// <summary>One of this account's team memberships, and what it permits there.</summary>
    public sealed record TeamRow(string Name, string Capabilities, bool IsDefault);

    /// <summary>
    /// Whether a recovery issued now also clears the account's authenticator - ticked when the person
    /// has lost their second factor as well as their password.
    /// </summary>
    [BindProperty]
    public bool ClearAuthenticator { get; set; }

    /// <summary>
    /// The recovery link just issued, rendered by the POST that made it.
    /// </summary>
    /// <remarks>
    /// <b>Not carried through a redirect.</b> A recovery link is a credential for the account it
    /// names, and <c>TempData</c> is a cookie - the same reason the API token page renders its secret
    /// in the response that mints it. It exists in one HTTP response and in the mail.
    /// </remarks>
    public string? RecoveryLink { get; private set; }

    public long Id { get; private set; }

    /// <summary>The account's public identifier, which every link and form on this page carries.</summary>
    public Guid Uuid { get; private set; }

    public string UserName { get; private set; } = string.Empty;

    public string? Email { get; private set; }

    public bool EmailConfirmed { get; private set; }

    public bool IsAdministrator { get; private set; }

    public bool TwoFactorEnabled { get; private set; }

    public bool HasPassword { get; private set; }

    public DateTimeOffset? DeactivatedAt { get; private set; }

    public bool LockedOut { get; private set; }

    /// <summary>Whether this account is the one the administrator reading the page signs in as.</summary>
    public bool IsSelf { get; private set; }

    public IReadOnlyList<PasskeyRow> Passkeys { get; private set; } = [];

    public IReadOnlyList<TokenRow> Tokens { get; private set; } = [];

    public IReadOnlyList<TeamRow> Teams { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return await LoadAsync(uuid, cancellationToken) ? Page() : NotFound();
    }

    public async Task<IActionResult> OnPostDeactivateAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return await ActAsync(uuid,
                              (administratorId, accountId) => _administration.DeactivateAsync(administratorId, accountId, cancellationToken),
                              result => new(result.Affected switch
                              {
                                  0 => _localiser["AdminUsers_Deactivated"].Value,
                                  1 => _localiser["AdminUsers_DeactivatedOneToken"].Value,
                                  _ => _localiser["AdminUsers_DeactivatedTokens", result.Affected].Value,
                              }, StatusKind.Success),
                              _localiser["AdminUsers_RefusedSelf"].Value,
                              cancellationToken);
    }

    public async Task<IActionResult> OnPostReactivateAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return await ActAsync(uuid,
                              (administratorId, accountId) => _administration.ReactivateAsync(administratorId, accountId, cancellationToken),
                              _ => new(_localiser["AdminUsers_Reactivated"].Value, StatusKind.Success),
                              refusedSelf: null,
                              cancellationToken);
    }

    public async Task<IActionResult> OnPostRevokeTokensAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return await ActAsync(uuid,
                              (administratorId, accountId) => _administration.RevokeTokensAsync(administratorId, accountId, cancellationToken),
                              result => result.Affected switch
                              {
                                  0 => new(_localiser["AdminUsers_NoTokensToRevoke"].Value, StatusKind.Info),
                                  1 => new(_localiser["AdminUsers_RevokedOneToken"].Value, StatusKind.Success),
                                  _ => new(_localiser["AdminUsers_RevokedTokens", result.Affected].Value, StatusKind.Success),
                              },
                              refusedSelf: null,
                              cancellationToken);
    }

    public async Task<IActionResult> OnPostClearLockoutAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return await ActAsync(uuid,
                              (administratorId, accountId) => _administration.ClearLockoutAsync(administratorId, accountId, cancellationToken),
                              _ => new(_localiser["AdminUsers_LockoutCleared"].Value, StatusKind.Success),
                              refusedSelf: null,
                              cancellationToken);
    }

    /// <summary>
    /// Issues a recovery invite for this account: a single-use, expiring link that lets its owner set
    /// a new password, and clears their authenticator when <see cref="ClearAuthenticator"/> says so.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What an administrator has instead of knowing somebody's password.</b> The self-service
    /// routes need something the person no longer has - the mailbox for a reset link, the password for
    /// a re-key - so an account whose owner has lost everything had no way back at all.
    /// </para>
    /// <para>
    /// <b>Not for your own account.</b> An administrator on this page has already proved themselves,
    /// and their own account has its own routes behind that proof - <c>Manage/ResetAuthenticator</c>
    /// and <c>Manage/Disable2fa</c> - which say what they do to the account. A recovery issued to
    /// yourself would be the same outcome by a path built for somebody else, mailed as an invite. The
    /// route out for an administrator who can no longer prove anything is the recovery codes, or
    /// another administrator.
    /// </para>
    /// <para>
    /// <b>Refused for a closed account</b>, because the sign-in gate would refuse the result: an
    /// invite that cannot be redeemed is worse than a refusal, being a thing that looks like help.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnPostRecoverAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? administrator = await _users.GetUserAsync(User);

        if (administrator is null || !await LoadAsync(uuid, cancellationToken))
        {
            return NotFound();
        }

        if (IsSelf)
        {
            StatusMessage = _localiser["AdminUsers_RefusedSelfRecovery"].Value;
            StatusMessageKind = StatusKind.Warning;

            return Page();
        }

        if (DeactivatedAt is not null)
        {
            StatusMessage = _localiser["AdminUsers_RefusedRecoverDeactivated"].Value;
            StatusMessageKind = StatusKind.Warning;

            return Page();
        }

        if (string.IsNullOrEmpty(Email))
        {
            StatusMessage = _localiser["AdminUsers_RefusedRecoverNoAddress"].Value;
            StatusMessageKind = StatusKind.Warning;

            return Page();
        }

        (Invitation invitation, string plaintext) = await _invitations.CreateRecoveryAsync(
            Id, Email, ClearAuthenticator, administrator.Id, expiresAt: null, cancellationToken);

        string code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(plaintext));

        RecoveryLink = Url.Page("/Account/Register",
                                pageHandler: null,
                                values: new { inviteUuid = invitation.Uuid, code },
                                protocol: Request.Scheme);

        // Written in the account's language, expiry included, not the administrator's: the owner reads
        // it. A failed send is logged and nothing more - the link is on this page to hand over anyway.
        (string subject, string body) = UserCultures.InCulture(_accountLanguage, () => (
            _localiser["Email_RecoverySubject"].Value,
            _localiser["Email_RecoveryBody",
                       HtmlEncoder.Default.Encode(RecoveryLink!),
                       invitation.ExpiresAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)].Value));

        if (await _emailSender.SendEmailAsync(Email, subject, body) == EmailSendResult.Failed)
        {
            _logger.LogWarning("The recovery invitation {InviteUuid} for user {UserId} could not be mailed.", invitation.Uuid, Id);
        }

        _logger.LogWarning(
            "Administrator {AdministratorId} issued recovery invitation {InviteUuid} for user {UserId}; clears two-factor: {ClearsTwoFactor}.",
            administrator.Id,
            invitation.Uuid,
            Id,
            ClearAuthenticator);

        StatusMessage = _localiser["AdminUsers_RecoveryIssued"].Value;
        StatusMessageKind = StatusKind.Success;

        return Page();
    }

    /// <summary>
    /// Removes one of this account's passkeys - the recovery path for somebody whose device is gone,
    /// who then signs in some other way and enrols another. Refused for your own account, whose
    /// passkeys have their own page.
    /// </summary>
    public async Task<IActionResult> OnPostRevokePasskeyAsync(Guid uuid, string? credentialId, CancellationToken cancellationToken)
    {
        byte[] key;

        try
        {
            key = Base64Url.DecodeFromChars(credentialId ?? string.Empty);
        }
        catch (FormatException)
        {
            return NotFound();
        }

        return await ActAsync(uuid,
                              (administratorId, accountId) => _administration.RevokePasskeyAsync(administratorId, accountId, key, cancellationToken),
                              result => result.Affected == 0 ?
                                  new(_localiser["Passkeys_Gone"].Value, StatusKind.Info) :
                                  new(_localiser["AdminPasskeys_Revoked"].Value, StatusKind.Success),
                              _localiser["AdminPasskeys_RefusedSelf"].Value,
                              cancellationToken);
    }

    /// <summary>
    /// The one shape every act on this page has: find the administrator, run the act, and say what
    /// happened - including why it was refused, which is a decision the service makes and this only
    /// puts into words.
    /// </summary>
    /// <param name="uuid">The account acted on.</param>
    /// <param name="act">The act, given the administrator's id and the account's.</param>
    /// <param name="describe">
    /// What to say when it went through, and what kind of news that is - an act with nothing to do,
    /// such as revoking a passkey that is already gone, is information rather than a success.
    /// </param>
    /// <param name="refusedSelf">
    /// What to say when the act refuses the administrator's own account, which each act that refuses
    /// it explains differently; <see langword="null"/> for an act that never does.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads and the act.</param>
    private async Task<IActionResult> ActAsync(Guid uuid,
                                               Func<long, long, Task<UserAdminResult>> act,
                                               Func<UserAdminResult, StatusAlert> describe,
                                               string? refusedSelf,
                                               CancellationToken cancellationToken)
    {
        HSUser? administrator = await _users.GetUserAsync(User);

        if (administrator is null)
        {
            return NotFound();
        }

        if (!await LoadAsync(uuid, cancellationToken))
        {
            return NotFound();
        }

        UserAdminResult result = await act(administrator.Id, Id);

        if (result.Refusal is UserAdminRefusal.NotAnAdministrator)
        {
            // The page's policy already reads the row, so this is reached only when the account was
            // closed between that read and the act. Same answer: nothing to tell the session, and
            // the stamp check ends it when it next falls due.
            return Forbid();
        }

        (StatusMessage, StatusMessageKind) = result.Refusal switch
        {
            UserAdminRefusal.None => describe(result),
            UserAdminRefusal.Self when refusedSelf is not null => new(refusedSelf, StatusKind.Warning),
            UserAdminRefusal.NoSuchAccount => new(_localiser["AdminUsers_Gone"].Value, StatusKind.Info),
            _ => throw new InvalidOperationException($"User administration answered {result.Refusal}, which no act produces."),
        };

        return RedirectToPage(new { uuid });
    }

    /// <summary>Fills the page from the account, or answers false when there is no such account.</summary>
    private async Task<bool> LoadAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? account = await _context.Users
                                        .AsNoTracking()
                                        .SingleOrDefaultAsync(user => user.Uuid == uuid, cancellationToken);

        if (account is null)
        {
            return false;
        }

        Id = account.Id;
        Uuid = account.Uuid;
        UserName = account.UserName ?? string.Empty;
        Email = account.Email;
        _accountLanguage = account.Language;
        EmailConfirmed = account.EmailConfirmed;
        TwoFactorEnabled = account.TwoFactorEnabled;
        HasPassword = account.PasswordHash is not null;
        DeactivatedAt = account.DeactivatedAt;
        LockedOut = account.LockoutEnd > _time.GetUtcNow();
        IsSelf = _users.GetUserId(User) == account.Id.ToString(CultureInfo.InvariantCulture);

        IsAdministrator = await (from membership in _context.UserRoles
                                 join role in _context.Roles on membership.RoleId equals role.Id
                                 where role.Name == AdminBootstrap.AdminRole && membership.UserId == account.Id
                                 select membership.UserId)
                                .AnyAsync(cancellationToken);

        // The fields are named in the query so that only they leave the database: the record also holds
        // the attestation object and client data, which a browser sized and nothing here shows.
        Passkeys =
        [
            .. (await _context.Set<IdentityUserPasskey<long>>()
                              .Where(passkey => passkey.UserId == account.Id)
                              .Select(passkey => new
                              {
                                  passkey.CredentialId,
                                  passkey.Data.Name,
                                  passkey.Data.CreatedAt,
                                  passkey.Data.IsBackupEligible,
                              })
                              .ToListAsync(cancellationToken))
               .Select(passkey => new PasskeyRow(Base64Url.EncodeToString(passkey.CredentialId),
                                                 passkey.Name,
                                                 passkey.CreatedAt,
                                                 passkey.IsBackupEligible))
               .OrderBy(row => row.CreatedAt)
        ];

        Tokens =
        [
            .. (await _context.ApiTokens
                              .AsNoTracking()
                              .Where(token => token.UserId == account.Id)
                              .OrderByDescending(token => token.CreatedAt)
                              .ToListAsync(cancellationToken))
               .Select(token => new TokenRow(token.Name, _capabilities.Describe(token.Scope), token.CreatedAt))
        ];

        Teams =
        [
            .. (await _teams.GetTeamsForUserAsync(account.Id, cancellationToken))
               .Select(membership => new TeamRow(
                           membership.Team?.Name ?? _localiser["Common_TeamNumbered", membership.TeamId].Value,
                           _capabilities.Describe(membership.Capabilities),
                           membership.IsDefault))
        ];

        return true;
    }
}
