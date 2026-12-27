using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Homespool.Host.Http;

namespace Homespool.Host.E2ETest;

/// <summary>
/// Whether the running application believes a peer's forwarded headers, for a trusted network
/// written properly and for one written badly.
/// </summary>
/// <remarks>
/// <para>
/// The framework honours forwarded headers from every client when it is given no proxy to check
/// against, and an entry that does not parse is never given to it. So the question is not whether
/// the options are right but whether the middleware is in the pipeline at all, which only the
/// application's own pipeline can answer.
/// </para>
/// <para>
/// A test host binds no listener, so the refusal to start that a real one answers this setting with
/// is not what is being tested here.
/// </para>
/// </remarks>
public sealed class ForwardedHeaderTrustTests : IDisposable
{
    private const string Peer = "198.51.100.66";
    private const string ClaimedAddress = "203.0.113.9";

    private readonly ScratchDirectory _scratch = ScratchDirectory.Create("forwarded-trust");

    public void Dispose()
    {
        _scratch.Dispose();
    }

    /// <summary>
    /// A peer inside the trusted network is believed, which proves the test can see it happen; one
    /// outside it is not, and nor is anybody when the only entry is missing its prefix length.
    /// </summary>
    [Theory]
    [InlineData("198.51.100.0/24", true)]
    [InlineData("172.28.0.0/16", false)]
    [InlineData("172.28.0.0", false)]
    public async Task OnlyAPeerInsideAUsableTrustedNetworkIsBelieved(string knownNetwork, bool believed)
    {
        // Arrange
        AfterThePipeline seen = new(IPAddress.Parse(Peer));

        await using HomespoolFactory root = new(_scratch);
        root.ConfigurationOverrides["XForwarded:KnownNetworks:0"] = knownNetwork;

        await using WebApplicationFactory<Controllers.PrinterAppController> factory =
            root.WithWebHostBuilder(builder => builder.ConfigureTestServices(
                                        services => services.AddSingleton<IStartupFilter>(seen)));

        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(ForwardedHeadersDefaults.XForwardedProtoHeaderName, "https");
        client.DefaultRequestHeaders.Add(CustomHeaderNames.RealIp, ClaimedAddress);

        // Act
        using HttpResponseMessage answer = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);

        // Assert
        seen.Scheme.Should().Be(believed ? "https" : "http");
        seen.Address.Should().Be(believed ? ClaimedAddress : Peer);
    }

    /// <summary>
    /// Gives every request a peer address, which TestServer has none of, and records what the request
    /// said about its client once the application was done with it.
    /// </summary>
    private sealed class AfterThePipeline(IPAddress peer) : IStartupFilter
    {
        public string? Scheme { get; private set; }

        public string? Address { get; private set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = peer;

                    await nextMiddleware();

                    Scheme = context.Request.Scheme;
                    Address = context.Connection.RemoteIpAddress?.ToString();
                });

                next(app);
            };
        }
    }
}
