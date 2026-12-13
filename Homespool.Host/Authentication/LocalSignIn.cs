using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

using Duende.IdentityModel;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Homespool.Host.Accounts;
using Homespool.Host.Middleware;
using Homespool.Model.Entities;

namespace Homespool.Host.Authentication;

/// <summary>
/// What a verified credential becomes: the cookies a sign-in writes and clears, in one place. A
/// scheme proves a credential; a page decides what the proof is worth; this is the only thing that
/// turns the decision into a session, a pending second factor or a remembered browser.
/// </summary>
/// <remarks>
/// <para>
/// <b>Transcribed from the framework's <c>SignInManager</c> at v10.0.11</b> - <c>SignInWithClaimsAsync</c>,
/// <c>SignInOrTwoFactorAsync</c>'s cookie half, <c>DoTwoFactorSignInAsync</c>'s clean-up,
/// <c>RefreshSignInAsync</c>, <c>RememberTwoFactorClientAsync</c>, <c>ForgetTwoFactorClientAsync</c> and
/// <c>SignOutAsync</c> - with the state machine left behind. The manager decided <i>and</i> wrote; here
/// the page decides, and each method writes exactly the cookies its name says.
/// </para>
/// <para>
/// <b>The session principal is the scheme's own.</b> The claims factory built it and the handler tagged
/// it with its method, so it goes on the application cookie as it is rather than through the factory a
/// second time. A completed second factor adds the provider it was pending for, as
/// <see cref="JwtClaimTypes.IdentityProvider"/>. A refresh rebuilds the principal from the account
/// and carries the method and provider over, as the framework's refresh keeps them. A refresh is the
/// only rebuild: nothing re-reads the account into the cookie on a timer.
/// </para>
/// <para>
/// <b>The pending and remembered cookies carry <see cref="JwtClaimTypes.Subject"/></b>, not the
/// framework's <c>ClaimTypes.Name</c>: both are written and read on this side now, and the house
/// spells claims the JWT way. The remembered cookie also carries the account's security stamp, as the
/// framework's does, so a stamp change revokes it - see <see cref="RememberedBrowserStampValidator"/>.
/// </para>
/// <para>
/// <b>Every sign-in starts a new <see cref="UserSession"/></b>, and the application cookie carries its
/// secret as <see cref="HSClaimTypes.SessionSecret"/>. A session the browser already had is ended
/// first, so a sign-in never continues a session somebody else could have planted in the browser. A
/// refresh keeps the session and brings its row up to the account's stamp, when the change was this
/// request's own; signing out deletes it.
/// </para>
/// </remarks>
public sealed class LocalSignIn
{
    private readonly UserManager<HSUser> _users;
    private readonly IUserClaimsPrincipalFactory<HSUser> _claimsFactory;
    private readonly LocalSignInRules _rules;
    private readonly RecentProof _proof;
    private readonly UserSessionService _sessions;
    private readonly IdentityOptions _options;
    private readonly IOptionsMonitor<CookieAuthenticationOptions> _cookies;
    private readonly IOptionsMonitor<SecurityOptions> _security;
    private readonly TimeProvider _time;
    private readonly ILogger<LocalSignIn> _logger;

    public LocalSignIn(UserManager<HSUser> users,
                       IUserClaimsPrincipalFactory<HSUser> claimsFactory,
                       LocalSignInRules rules,
                       RecentProof proof,
                       UserSessionService sessions,
                       IOptions<IdentityOptions> options,
                       IOptionsMonitor<CookieAuthenticationOptions> cookies,
                       IOptionsMonitor<SecurityOptions> security,
                       TimeProvider time,
                       ILogger<LocalSignIn> logger)
    {
        _users = users;
        _claimsFactory = claimsFactory;
        _rules = rules;
        _proof = proof;
        _sessions = sessions;
        _options = options.Value;
        _cookies = cookies;
        _security = security;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Signs <paramref name="principal"/> in on the application cookie, clearing the external and
    /// pending cookies a sign-in supersedes. <paramref name="loginProvider"/> is the provider the
    /// sign-in came through, or that a completed second factor was pending for, when there was one.
    /// </summary>
    public async Task SignInAsync(HttpContext context, ClaimsPrincipal principal, bool isPersistent, string? loginProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(principal);

        if (loginProvider is not null && principal.Identity is ClaimsIdentity identity)
        {
            identity.AddClaim(new Claim(JwtClaimTypes.IdentityProvider, loginProvider));
        }

        await context.SignOutAsync(IdentityConstants.ExternalScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);

        await EndSessionAsync(context);

        // A new session holds no proof. The binding to the session already refuses one from before,
        // and clearing takes the cookie away rather than leaving it to be refused.
        _proof.Clear(context);

        AuthenticationProperties properties = new() { IsPersistent = isPersistent };
        await StartSessionAsync(context, principal, properties);
        await SignInCoreAsync(context, principal, properties);
    }

    /// <summary>
    /// Signs <paramref name="user"/> in on the application cookie with a principal the claims factory
    /// builds: for a sign-in no scheme proved, such as the one that follows creating the account.
    /// </summary>
    public async Task SignInAsync(HttpContext context, HSUser user, bool isPersistent, string? loginProvider = null)
    {
        ArgumentNullException.ThrowIfNull(user);

        await SignInAsync(context, await _claimsFactory.CreateAsync(user), isPersistent, loginProvider);
    }

    /// <summary>
    /// Re-issues the signed-in session for <paramref name="user"/> after something on the account
    /// changed - the stamp, a claim - keeping the cookie's own properties and the method and provider
    /// the session was signed in with. Refuses, with <see langword="false"/>, when nobody is signed in
    /// or somebody else is: a refresh is not a way to change users.
    /// </summary>
    public async Task<bool> RefreshSignInAsync(HttpContext context, HSUser user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);

        AuthenticateResult session = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);

        if (!session.Succeeded || session.Principal.Identity?.IsAuthenticated != true)
        {
            _logger.LogError("A sign-in refresh was refused because nobody is signed in; sign in instead.");

            return false;
        }

        string? signedIn = _users.GetUserId(session.Principal);
        string refreshed = await _users.GetUserIdAsync(user);

        if (signedIn is null || !string.Equals(signedIn, refreshed, StringComparison.Ordinal))
        {
            _logger.LogError("A sign-in refresh was refused because a different account is signed in; sign in instead.");

            return false;
        }

        ClaimsPrincipal rebuilt = await RebuiltPrincipalAsync(user, session.Principal);
        string? secret = rebuilt.FindFirstValue(HSClaimTypes.SessionSecret);

        // The row moves to the stamp the rebuilt principal carries, which is what keeps this browser
        // signed in across a change to the account that ends every other one - but only across a
        // change this request made. One made elsewhere since this request was checked ends this
        // session too, and the refresh is refused rather than carrying the row past it.
        IReadOnlyList<string> replaced = _users is HSUserManager manager ? manager.StampsReplaced(user) : [];

        if (secret is null || !await _sessions.RefreshAsync(secret, StampOf(rebuilt), replaced, context.RequestAborted))
        {
            _logger.LogError("A sign-in refresh was refused because this browser's session has ended, or the account was changed elsewhere; sign in instead.");

            return false;
        }

        await SignInCoreAsync(context, rebuilt, session.Properties);

        return true;
    }

    /// <summary>
    /// A fresh principal for <paramref name="user"/> from the claims factory, carrying the method,
    /// provider, passkey and session claims <paramref name="current"/> was signed in with.
    /// </summary>
    private async Task<ClaimsPrincipal> RebuiltPrincipalAsync(HSUser user, ClaimsPrincipal current)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(current);

        ClaimsPrincipal fresh = await _claimsFactory.CreateAsync(user);

        if (fresh.Identity is ClaimsIdentity identity)
        {
            foreach (Claim carried in current.FindAll(claim => claim.Type is JwtClaimTypes.AuthenticationMethod or
                                                                             JwtClaimTypes.IdentityProvider or
                                                                             HSClaimTypes.PasskeyCredentialId or
                                                                             HSClaimTypes.SessionSecret))
            {
                identity.AddClaim(new Claim(carried.Type, carried.Value));
            }
        }

        return fresh;
    }

    /// <summary>
    /// Whether <paramref name="user"/> still owes a second factor on this browser: two-factor is on,
    /// the account has a provider to answer with, and this browser was not remembered after one.
    /// </summary>
    public async Task<bool> OwesSecondFactorAsync(HttpContext context, HSUser user)
    {
        if (!_users.SupportsUserTwoFactor || !await _users.GetTwoFactorEnabledAsync(user))
        {
            return false;
        }

        if ((await _users.GetValidTwoFactorProvidersAsync(user)).Count == 0)
        {
            return false;
        }

        return !await _rules.IsTwoFactorClientRememberedAsync(context, user);
    }

    /// <summary>
    /// Records that <paramref name="user"/> passed its first factor and owes its second: the pending
    /// cookie, carrying the provider the first factor came through when it was not a password, and the
    /// account's security stamp, so a change to the account forgets the pending sign-in.
    /// </summary>
    public async Task BeginSecondFactorAsync(HttpContext context, HSUser user, string? loginProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);

        Claim? stamp = _users.SupportsUserSecurityStamp ?
            new Claim(_options.ClaimsIdentity.SecurityStampClaimType, await _users.GetSecurityStampAsync(user)) :
            null;

        await context.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, LocalSignInRules.PendingTwoFactor(user, loginProvider, stamp));
    }

    /// <summary>
    /// Remembers this browser for <paramref name="user"/>, so the next sign-in owes no second factor.
    /// The cookie carries the account's security stamp, so a stamp change forgets every browser - bar
    /// one a page remembers again after its own change, as the rename and the address change do for a
    /// browser that was remembered before it.
    /// </summary>
    public async Task RememberClientAsync(HttpContext context, HSUser user)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);

        ClaimsIdentity identity = new(IdentityConstants.TwoFactorRememberMeScheme);
        identity.AddClaim(new Claim(JwtClaimTypes.Subject, user.Id.ToString(CultureInfo.InvariantCulture)));

        if (_users.SupportsUserSecurityStamp)
        {
            identity.AddClaim(new Claim(_options.ClaimsIdentity.SecurityStampClaimType, await _users.GetSecurityStampAsync(user)));
        }

        await context.SignInAsync(IdentityConstants.TwoFactorRememberMeScheme,
                                  new ClaimsPrincipal(identity),
                                  new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>Forgets this browser, so the next sign-in asks for the second factor again.</summary>
    public Task ForgetClientAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.SignOutAsync(IdentityConstants.TwoFactorRememberMeScheme);
    }

    /// <summary>
    /// Ends the session: its row, the application cookie, the external and pending cookies a sign-in
    /// in progress may have left, and any recent proof. The remembered browser stays remembered, as the
    /// framework leaves it.
    /// </summary>
    /// <remarks>
    /// <b>The proof goes with the session.</b> It is bound to the session's secret, so no later session
    /// would accept it; it is cleared here rather than on the logout page so that every route out of a
    /// session takes the cookie as well.
    /// </remarks>
    public async Task SignOutAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await EndSessionAsync(context);
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);
        await context.SignOutAsync(IdentityConstants.ExternalScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);

        _proof.Clear(context);
    }

    /// <summary>
    /// Records a new session for <paramref name="principal"/> and puts its secret on the principal,
    /// replacing any it arrived with, and fixes the cookie's issue and expiry times the row is kept in
    /// step with: <see cref="SecurityOptions.RememberedSessionDays"/> for a remembered sign-in, read
    /// now so a change reaches the next one, and the cookie's own lifetime otherwise. The span between
    /// the two is what the handler slides by, so a session keeps its length through every renewal and
    /// refresh.
    /// </summary>
    private async Task StartSessionAsync(HttpContext context, ClaimsPrincipal principal, AuthenticationProperties properties)
    {
        if (principal.Identity is not ClaimsIdentity identity)
        {
            throw new InvalidOperationException("A sign-in's principal has no claims identity to carry its session.");
        }

        string userId = _users.GetUserId(principal) ??
                        throw new InvalidOperationException("A sign-in's principal names no account.");

        DateTimeOffset issued = _time.GetUtcNow();
        properties.IssuedUtc = issued;
        properties.ExpiresUtc = issued + (properties.IsPersistent ?
                                              TimeSpan.FromDays(_security.CurrentValue.RememberedSessionDays) :
                                              _cookies.Get(IdentityConstants.ApplicationScheme).ExpireTimeSpan);

        string secret = await _sessions.StartAsync(long.Parse(userId, CultureInfo.InvariantCulture),
                                                   StampOf(principal),
                                                   PasskeyOf(principal),
                                                   properties.ExpiresUtc.Value,
                                                   context.RequestAborted);

        foreach (Claim arrived in identity.FindAll(HSClaimTypes.SessionSecret).ToList())
        {
            identity.RemoveClaim(arrived);
        }

        identity.AddClaim(new Claim(HSClaimTypes.SessionSecret, secret));
    }

    /// <summary>
    /// Deletes the row of the session this request was signed in with, when it was. Read from
    /// <see cref="HttpContext.User"/> rather than by authenticating, so that it also serves a request
    /// whose authentication is what is ending the session.
    /// </summary>
    private async Task EndSessionAsync(HttpContext context)
    {
        string? secret = context.User.FindFirstValue(HSClaimTypes.SessionSecret);

        if (secret is not null)
        {
            await _sessions.EndAsync(secret, context.RequestAborted);
        }
    }

    /// <summary>The account's security stamp as <paramref name="principal"/> carries it.</summary>
    private string StampOf(ClaimsPrincipal principal)
    {
        return principal.FindFirstValue(_options.ClaimsIdentity.SecurityStampClaimType) ??
               throw new InvalidOperationException("A session's principal carries no security stamp, so nothing could end it.");
    }

    /// <summary>
    /// The passkey <paramref name="principal"/> was signed in with, or null when it was not a passkey
    /// sign-in. A passkey sign-in that does not say which passkey is refused: its session could not be
    /// ended by revoking the passkey, which is the one thing a lost device's owner can do.
    /// </summary>
    private static byte[]? PasskeyOf(ClaimsPrincipal principal)
    {
        if (!principal.HasClaim(JwtClaimTypes.AuthenticationMethod, PasskeyAuthenticationHandler.AuthenticationMethod))
        {
            return null;
        }

        string? encoded = principal.FindFirstValue(HSClaimTypes.PasskeyCredentialId);

        if (encoded is not null && Base64Url.IsValid(encoded, out int length) && length > 0)
        {
            return Base64Url.DecodeFromChars(encoded);
        }

        throw new InvalidOperationException("A passkey sign-in must name the passkey it proved.");
    }

    private static async Task SignInCoreAsync(HttpContext context, ClaimsPrincipal principal, AuthenticationProperties? properties)
    {
        await context.SignInAsync(IdentityConstants.ApplicationScheme, principal, properties);

        // So that the rest of this request sees the person as signed in, as the framework does.
        context.User = principal;
    }
}
