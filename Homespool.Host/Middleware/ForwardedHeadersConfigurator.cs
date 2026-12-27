using System;
using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace Homespool.Host.Middleware;

/// <summary>
/// Translates <see cref="XForwardedOptions"/> onto the framework's
/// <see cref="ForwardedHeadersOptions"/>.
/// </summary>
/// <remarks>
/// Its own type rather than a private method in <c>Program</c> so the mapping can be tested directly:
/// an entry lost here is a silent mistake. An unparseable one is skipped rather than throwing a
/// deployment into a crash loop over one typo beside a good entry; the caller reports it from
/// <see cref="XForwardedOptions.UnusableEntries"/>.
/// </remarks>
public static class ForwardedHeadersConfigurator
{
    /// <summary>
    /// Applies the usable entries of <paramref name="source"/> to <paramref name="target"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The framework defaults are replaced, not extended.</b> They trust loopback; a deployment
    /// that has said which network its proxy is on does not also want loopback trusted, and anything
    /// wider than what was configured is a guess.
    /// </para>
    /// <para>
    /// <b>This is only safe because the caller does not register the middleware at all when nothing
    /// is trusted</b> (<see cref="XForwardedOptions.TrustsAnything"/>). Empty lists do not disable
    /// forwarding — ASP.NET performs its peer check only when at least one entry is present, so
    /// clearing both and adding none makes it honour headers from every client. Never call this and
    /// then use the middleware unconditionally.
    /// </para>
    /// </remarks>
    /// <param name="source">The deployment's configuration.</param>
    /// <param name="target">The framework options to populate.</param>
    public static void Apply(XForwardedOptions source, ForwardedHeadersOptions target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        // Scheme as well as the address, and NOT the host. The scheme is what makes an absolute URL -
        // a password-reset link above all - say https behind a proxy that terminates TLS. The host
        // those links name is Request.Host, and the Host header already carries the address the user
        // reached: the proxy passes the browser's own name through, and host filtering refuses any
        // value outside the deployment's names. X-Forwarded-Host would be a second way to set the
        // same thing, from a header a browser can send and host filtering never sees - trusting the
        // peer says the request came through the proxy, not that the proxy wrote the header. A proxy
        // that rewrites the NAME is therefore unsupported; host filtering answers it with a 400, so
        // the failure is on the first page rather than in somebody's inbox.
        //
        // The port on that header is the proxy's to set, and the shipped one does: host filtering
        // matches names and never ports, so a port taken from the request is a value nothing checks
        // and whoever sent the request would choose the one in a link mailed to somebody else.
        target.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                                  ForwardedHeaders.XForwardedProto;

        target.ForwardedForHeaderName = source.ClientAddressHeader;
        target.ForwardLimit = source.ForwardLimit;

        target.KnownProxies.Clear();
        target.KnownIPNetworks.Clear();

        foreach (IPAddress proxy in source.TrustedProxies)
        {
            target.KnownProxies.Add(proxy);
        }

        foreach (System.Net.IPNetwork network in source.TrustedNetworks)
        {
            target.KnownIPNetworks.Add(network);
        }
    }
}
