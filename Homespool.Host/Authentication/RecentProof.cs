using System;
using System.Globalization;
using System.Security.Claims;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

using Homespool.Host.Accounts;

namespace Homespool.Host.Authentication;

/// <summary>
/// The mark a person earns by proving they hold the account at <c>Account/Reauthenticate</c>, and which
/// every page carrying <see cref="RequireRecentProofAttribute"/> requires: a short, sliding window
/// during which those pages act without asking again.
/// </summary>
/// <remarks>
/// <para>
/// <b>A session is a proof of continuity, not of presence.</b> It says a browser signed in once. The
/// acts that want more - closing somebody's account, clearing a second factor, moving the address a
/// password reset goes to, removing a printer - are the acts a walk-up on an unlocked browser or a
/// holder of a stolen cookie would want, so they ask for a credential again, recently, and this is the
/// record that one was given.
/// </para>
/// <para>
/// <b>Its own timer, deliberately not the session's authentication time.</b> A login starts a session;
/// it does not open the administration screens. The window here runs from the last proof and slides
/// with use, so it is a different clock from the one the session keeps, and a person who signed in an
/// hour ago and a person who signed in a minute ago are asked the same question the first time they
/// reach a gated page.
/// </para>
/// <para>
/// <b>Bound to the session it was earned in, the account and the server's clock, and none is taken
/// from the client.</b> The cookie carries a data-protected user id, issue time, the hash of the
/// session's <see cref="HSClaimTypes.SessionSecret"/> and the method that proved. A mark earned by one
/// account does not serve another on the same browser, and one earned in one session does not serve
/// the next: every sign-in starts a new session, so a sign-in never inherits a proof - not after a
/// browser restart, not when somebody signs in over a session still open, and not when a proof cookie
/// is carried to another session of the same account. A refresh keeps the session's secret, so the
/// person's own proved acts - a password change, a new authenticator - keep the proof they were proved
/// for. The window is measured from the protected timestamp rather than from the cookie's lifetime.
/// </para>
/// <para>
/// <b>A browser-session cookie</b>, with no expiry of its own: closing the browser ends it even under a
/// remembered sign-in, and the protected timestamp is what bounds it while the browser stays open.
/// Sign-in and sign-out both clear it as well, so the browser is not left holding a dead one.
/// </para>
/// <para>
/// <b>Site-wide, since the pages that want it are everywhere</b> - the administration screens, the
/// account pages, a printer's removal. What keeps it from travelling where it should not is not a path
/// but <c>SameSite=Strict</c>, <c>HttpOnly</c>, the account binding and the window.
/// </para>
/// </remarks>
public sealed class RecentProof
{
    /// <summary>The method a provider round trip is recorded as; passwords and passkeys use their handlers' constants.</summary>
    public const string ProviderMethod = "external";

    private const string CookieName = "Homespool.RecentProof";

    private const string ProtectorPurpose = "Homespool.Host.Authentication.RecentProof.v1";

    /// <summary>
    /// How long a proof lasts without activity. Long enough to work through several accounts or
    /// several settings without retyping, short enough that a walked-away browser is not an open user
    /// manager.
    /// </summary>
    /// <remarks>
    /// It <b>slides</b>: every gated request that finds a live proof reissues it, so the window is
    /// measured from the last gated request rather than from the credential. A fixed window would
    /// interrupt the middle of a job for no gain, since the risk being bounded is an unattended browser
    /// rather than a long session. Only <see cref="Renew"/> slides it; a page that merely asks
    /// <see cref="IsProved"/> to decide what to render does not, or loading a page that acts on nothing
    /// would keep the window open.
    /// </remarks>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;

    public RecentProof(IDataProtectionProvider dataProtection, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(dataProtection);

        _protector = dataProtection.CreateProtector(ProtectorPurpose);
        _time = time;
    }

    /// <summary>
    /// Whether <paramref name="userId"/> proved themselves in this request's session within
    /// <paramref name="maxAge"/> - <see cref="Window"/> when none is given. Reads only: the window is left
    /// where it was.
    /// </summary>
    public bool IsProved(HttpContext context, long userId, TimeSpan? maxAge = null)
    {
        return Read(context, userId, maxAge) is not null;
    }

    /// <summary>
    /// As <see cref="IsProved"/>, and only for a proof earned by <paramref name="method"/>. For an act
    /// that one credential opens and the others do not.
    /// </summary>
    public bool IsProvedBy(HttpContext context, long userId, string method)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);

        return string.Equals(Read(context, userId, maxAge: null), method, StringComparison.Ordinal);
    }

    /// <summary>
    /// As <see cref="IsProved"/>, and when the proof is live, starts its window again from now. For the
    /// gate in front of a declared handler, which is the one request the window is measured from.
    /// </summary>
    public bool Renew(HttpContext context, long userId, TimeSpan? maxAge = null)
    {
        string? method = Read(context, userId, maxAge);

        if (method is null)
        {
            return false;
        }

        Grant(context, userId, method);

        return true;
    }

    /// <summary>The method a live proof for <paramref name="userId"/> was earned by, or <see langword="null"/> when there is none.</summary>
    private string? Read(HttpContext context, long userId, TimeSpan? maxAge)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Request.Cookies.TryGetValue(CookieName, out string? cookie) || string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        string payload;

        try
        {
            payload = _protector.Unprotect(cookie);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Tampered, or protected by a key ring this instance no longer has. Either way it is not
            // a proof, and it is not an error worth showing anybody: the proof page is the answer to
            // both.
            return null;
        }

        string[] parts = payload.Split('|');

        if (parts.Length != 4 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long proved) ||
            !long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long issuedTicks))
        {
            return null;
        }

        if (proved != userId)
        {
            return null;
        }

        // No session, or another one: a proof cookie outliving the session it was earned in - the
        // browser closed under a remembered proof, a sign-in over an open session, a cookie copied
        // across - is no proof here.
        if (SessionOf(context) is not string session || !string.Equals(parts[2], session, StringComparison.Ordinal))
        {
            return null;
        }

        DateTimeOffset issued = new(issuedTicks, TimeSpan.Zero);
        TimeSpan age = _time.GetUtcNow() - issued;

        if (age < TimeSpan.Zero || age > (maxAge ?? Window))
        {
            return null;
        }

        return parts[3];
    }

    /// <summary>
    /// Records that <paramref name="userId"/> proved themselves by <paramref name="method"/> in this
    /// request's session, for <see cref="Window"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request is not signed in to a session.</exception>
    public void Grant(HttpContext context, long userId, string method)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(method);

        string session = SessionOf(context) ??
                         throw new InvalidOperationException("A proof is earned inside a signed-in session, and this request carries none.");

        DateTimeOffset now = _time.GetUtcNow();

        string payload = string.Create(CultureInfo.InvariantCulture, $"{userId}|{now.UtcTicks}|{session}|{method.Replace('|', '_')}");

        context.Response.Cookies.Append(CookieName, _protector.Protect(payload), Options(context));
    }

    /// <summary>
    /// Ends any proof on this browser. Sign-in and sign-out call it; the session binding already
    /// refuses a proof from an earlier session, and this takes the dead cookie away too.
    /// </summary>
    public void Clear(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.Cookies.Delete(CookieName, Options(context));
    }

    /// <summary>
    /// The hash of the session secret the request is signed in with, or <see langword="null"/> when it
    /// carries none. The hash rather than the secret, so the session's credential is not written into
    /// a second cookie.
    /// </summary>
    private static string? SessionOf(HttpContext context)
    {
        string? secret = context.User.FindFirstValue(HSClaimTypes.SessionSecret);

        return string.IsNullOrEmpty(secret) ? null : ApiTokenService.HashSecret(secret);
    }

    private static CookieOptions Options(HttpContext context)
    {
        return new CookieOptions
        {
            Path = "/",
            HttpOnly = true,

            // Strict rather than Lax: a cross-site navigation that arrived proved would be exactly the
            // walked-away-browser case this is bounding, and the cost of Strict is one more proof on a
            // gated page reached from somewhere else, which is rare and cheap.
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
        };
    }
}
