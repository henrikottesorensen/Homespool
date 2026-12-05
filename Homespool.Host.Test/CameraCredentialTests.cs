using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;

using Homespool.Data;
using Homespool.Host.Cameras;
using Homespool.Model.Entities;

namespace Homespool.Host.Test;

/// <summary>
/// What happens when the camera sidecar has no credential: nothing is sent to it, at all.
/// </summary>
/// <remarks>
/// <para>
/// The security property under test is not "a header is omitted" but "no request is made", so the
/// assertions are on the <see cref="IHttpClientFactory"/> never being asked for a client. A test that
/// checked the header instead would still pass if the call went out unauthenticated, which is the
/// arrangement this rule exists to end - see <see cref="CameraOptions.IsAuthenticated"/>.
/// </para>
/// </remarks>
public sealed class CameraCredentialTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"hs-camcred-{Guid.NewGuid():N}.db");

    /// <summary>
    /// Half a credential is worse than none - a username with an empty password turns the sidecar's
    /// authentication on and locks Homespool out with everyone else. So the predicate demands both
    /// halves rather than either.
    /// </summary>
    [Theory]
    [InlineData("", "", false)]
    [InlineData("homespool", "", false)]
    [InlineData("", "secret", false)]
    [InlineData("homespool", "secret", true)]
    public void BothHalvesAreNeededOrTheSidecarCountsAsUncredentialed(string user, string password, bool expected)
    {
        CameraOptions options = new() { ApiUsername = user, ApiPassword = password };

        options.IsAuthenticated.Should().Be(expected);
    }

    [Fact]
    public void NoFrameAddressIsOfferedWithoutACredential()
    {
        (Go2RtcClient client, IHttpClientFactory factory) = Build(credentialed: false);

        client.FrameUrl(Guid.NewGuid()).Should().BeNull("an address nobody may fetch is worse than none");

        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    [Fact]
    public void AFrameAddressIsOfferedOnceCredentialed()
    {
        (Go2RtcClient client, _) = Build(credentialed: true);

        Guid stream = Guid.NewGuid();

        client.FrameUrl(stream)!.ToString().Should().Contain(stream.ToString("D"));
    }

    /// <summary>
    /// go2rtc gives up on a frame after 15 s unless told otherwise, so a longer TimeoutSeconds
    /// only takes effect if the address carries it.
    /// </summary>
    [Fact]
    public void TheFrameAddressCarriesTheConfiguredTimeout()
    {
        CameraOptions options = OptionsFor(credentialed: true);
        options.TimeoutSeconds = 45;

        Go2RtcClient client = new(Substitute.For<IHttpClientFactory>(),
                                  TestOptions.Monitor(options),
                                  NullLogger<Go2RtcClient>.Instance);

        client.FrameUrl(Guid.NewGuid())!.Query.Should().EndWith("&timeout=45");
    }

    /// <summary>
    /// The one that closes the hole: registering a source is how a camera address reaches the
    /// sidecar, so refusing here is what stops an uncredentialed sidecar being handed one.
    /// </summary>
    [Fact]
    public async Task NoSourceIsRegisteredWithoutACredential()
    {
        (Go2RtcClient client, IHttpClientFactory factory) = Build(credentialed: false);

        StreamRegistration registration = await client.PutStreamAsync(
            Guid.NewGuid(), "http://go2rtc:1984/api/stream.mjpeg?src=exec:whoami", CancellationToken.None);

        registration.Should().Be(StreamRegistration.Unavailable);

        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    [Fact]
    public async Task NothingIsDeletedWithoutACredential()
    {
        (Go2RtcClient client, IHttpClientFactory factory) = Build(credentialed: false);

        (await client.DeleteStreamAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse(
            "a delete never sent is not one the sidecar confirmed");

        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    /// <summary>
    /// Null rather than an empty set, so the reconciler reads it as "could not be asked" and does
    /// nothing - an empty set would mean "every camera is missing" and start a re-registration sweep
    /// against a sidecar this deployment has decided not to talk to.
    /// </summary>
    [Fact]
    public async Task TheStreamListIsUnaskableWithoutACredential()
    {
        (Go2RtcClient client, IHttpClientFactory factory) = Build(credentialed: false);

        IReadOnlySet<string>? names = await client.ListStreamNamesAsync(CancellationToken.None);

        names.Should().BeNull();

        factory.DidNotReceive().CreateClient(Arg.Any<string>());
    }

    /// <summary>
    /// Each row was measured against the sidecar, given the credential as compose gives it: pasted into
    /// a YAML block scalar, the password read back from a file. The quotes and backslashes a quoted
    /// scalar could not hold arrive as written; what breaks is a line, a control character, white space
    /// the sidecar trims or takes for indentation, and what the username cannot hold for HTTP's sake or
    /// go2rtc's.
    /// </summary>
    [Theory]
    [InlineData("homespool", "Zm9vYmFyYmF6cXV4L4+9", true)]
    [InlineData("homespool", "sim=ple+/9", true)]
    [InlineData("contract\"user\\", "contract \"sidecar\" \\password: #1", true)]
    [InlineData("homespool", "a${GO2RTC_USERNAME}b", true)]
    [InlineData("homespool", "tab\tinside", true)]
    [InlineData("homespool", "no\u00a0break inside", true)]
    [InlineData("homespool ", "secret", true)]
    [InlineData("homespool", "line\nbreak", false)]
    [InlineData("homespool", "carriage\rreturn", false)]
    [InlineData("homespool", "next\u0085line", false)]
    [InlineData("homespool", "line\u2028separator", false)]
    [InlineData("homespool", "paragraph\u2029separator", false)]
    [InlineData("homespool", "escape\u001bcharacter", false)]
    [InlineData("homespool", "delete\u007fcharacter", false)]
    [InlineData("homespool", "non\ufffecharacter", false)]
    [InlineData("escape\u001bcharacter", "secret", false)]
    [InlineData("homespool", " leading", false)]
    [InlineData("homespool", "trailing ", false)]
    [InlineData("homespool", "trailing\u00a0", false)]
    [InlineData(" homespool", "secret", false)]
    [InlineData("\thomespool", "secret", false)]
    [InlineData("home:spool", "secret", false)]
    [InlineData("a${GO2RTC_PASSWORD}b", "secret", false)]
    public void OnlyACredentialThatReachesTheSidecarAsWrittenIsUsable(string user, string password, bool expected)
    {
        CameraOptions options = new() { ApiUsername = user, ApiPassword = password };

        options.CredentialSurvivesTransport.Should().Be(expected);
    }

    /// <summary>
    /// The state that looks healthiest and is not: set, held, and silently different at the far end.
    /// </summary>
    [Fact]
    public async Task TheHealthCheckReportsACredentialThatCannotSurviveTheTrip()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        await AddCameraAsync(context);

        CameraCredentialHealthCheck check = new(
            TestOptions.Monitor(new CameraOptions
            {
                ApiUsername = "homespool",
                ApiPassword = "trailing ", // betterleaks:allow - a test value whose trailing space is the point
            }),
            context);

        HealthCheckResult result = await check.CheckHealthAsync(
            new HealthCheckContext(), TestContext.Current.CancellationToken);

        result.Status.Should().Be(HealthStatus.Degraded,
                                  "every camera answers 401 while both halves look correctly configured");
        result.Description.Should().Contain("cannot reach the sidecar as written");
    }

    [Fact]
    public async Task TheHealthCheckWarnsWithNoCredentialEvenWithNoCamera()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();

        HealthCheckResult result = await CheckAsync(context, credentialed: false);

        result.Status.Should().Be(HealthStatus.Degraded,
                                  "a camera cannot be added without a credential, so waiting for a camera to " +
                                  "appear before saying so is waiting for something that cannot happen");
        result.Description.Should().Contain("GO2RTC_PASSWORD");
    }

    [Fact]
    public async Task TheHealthCheckReportsCamerasThatCannotWork()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        await AddCameraAsync(context);

        HealthCheckResult result = await CheckAsync(context, credentialed: false);

        result.Status.Should().Be(HealthStatus.Degraded,
                                  "a configured camera that will never produce a picture is the case an " +
                                  "administrator has to be told about");
        result.Description.Should().Contain("GO2RTC_PASSWORD");
    }

    [Fact]
    public async Task TheHealthCheckIsQuietOnceCredentialed()
    {
        await using HomespoolDbContext context = await MigratedContextAsync();
        await AddCameraAsync(context);

        HealthCheckResult result = await CheckAsync(context, credentialed: true);

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    private static async Task<HealthCheckResult> CheckAsync(HomespoolDbContext context, bool credentialed)
    {
        CameraCredentialHealthCheck check = new(TestOptions.Monitor(OptionsFor(credentialed)), context);

        return await check.CheckHealthAsync(
            new HealthCheckContext(), TestContext.Current.CancellationToken);
    }

    private static async Task AddCameraAsync(HomespoolDbContext context)
    {
        Team team = new() { Name = "Workshop", CreatedAt = DateTimeOffset.UtcNow };
        context.Teams.Add(team);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.Cameras.Add(new Camera
        {
            Uuid = Guid.NewGuid(),
            Name = "Bed",
            Source = "rtsp://192.0.2.1/live",
            TeamId = team.Id,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static CameraOptions OptionsFor(bool credentialed)
    {
        return new CameraOptions
        {
            ApiUsername = credentialed ? "homespool" : string.Empty,
            ApiPassword = credentialed ? "secret" : string.Empty,
        };
    }

    private static (Go2RtcClient client, IHttpClientFactory factory) Build(bool credentialed)
    {
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();

        Go2RtcClient client = new(factory,
                                  TestOptions.Monitor(OptionsFor(credentialed)),
                                  NullLogger<Go2RtcClient>.Instance);

        return (client, factory);
    }

    private async Task<HomespoolDbContext> MigratedContextAsync()
    {
        DbContextOptions<HomespoolDbContext> options = new DbContextOptionsBuilder<HomespoolDbContext>()
                                                       .UseSqlite($"Data Source={_databasePath}")
                                                       .Options;

        HomespoolDbContext context = new(options);
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        return context;
    }

    public void Dispose()
    {
        TestSqlitePool.Release(_databasePath);

        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }
}
