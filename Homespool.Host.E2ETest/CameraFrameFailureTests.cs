using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

using Serilog.Events;

using Homespool.Host.Accounts;
using Homespool.Model.Entities;

namespace Homespool.Host.E2ETest;

/// <summary>
/// The frame endpoint telling a camera that did not answer from one still being asked, against a
/// sidecar that answers as go2rtc does.
/// </summary>
/// <remarks>
/// A camera still being asked answers 204, a success with nothing in it yet; one that was asked and
/// did not answer is a 502, as the live stream already is. When both were 204 the only difference a
/// page could see was how long it had waited, and a camera that never answered at all - one whose DHCP
/// lease moved it, say - read "capturing" for as long as the page stayed open.
/// </remarks>
public sealed class CameraFrameFailureTests : IAsyncLifetime
{
    private const string Silent = "rtsp://192.0.2.1/silent";
    private const string Working = "rtsp://192.0.2.1/working";
    private const string Dying = "rtsp://192.0.2.1/dying";

    private readonly ScratchDirectory _scratch = ScratchDirectory.Create("camera-failure");
    private readonly CapturingSink _log = new();
    private FakeGo2Rtc _sidecar = null!;
    private HomespoolFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _sidecar = await FakeGo2Rtc.StartAsync();

        _sidecar.AddCamera(Silent, FakeCamera.Jpeg with { Producing = false });
        _sidecar.AddCamera(Working, FakeCamera.Jpeg);
        _sidecar.AddCamera(Dying, FakeCamera.Jpeg);

        _factory = new HomespoolFactory(_scratch, messageDispatcher: null, _log);
        _sidecar.ApplyTo(_factory);

        _ = _factory.Server;

        using IServiceScope scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SetupState>().MarkComplete();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _sidecar.DisposeAsync();

        _scratch.Dispose();
    }

    /// <summary>
    /// Once the camera has been asked and has not answered, the endpoint says so as a gateway would,
    /// with a problem body - and the request line is a Warning rather than an Error, because the page
    /// asks again every couple of seconds and the fault is the camera's.
    /// </summary>
    [Fact]
    public async Task ACameraThatDoesNotAnswerIsABadGatewayLoggedAsAWarning()
    {
        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "silent-watcher@example.com");

        using (client)
        {
            Camera camera = await CameraPage.AddNetworkCameraAsync(_factory, client, user, "silent", Silent);

            ProblemDetails? problem = null;

            for (int attempt = 0; attempt < 100 && problem is null; attempt++)
            {
                using HttpResponseMessage response = await client.GetAsync(
                    $"/api/v1/cameras/{camera.Uuid}/frame", TestContext.Current.CancellationToken);

                if (response.StatusCode == HttpStatusCode.BadGateway)
                {
                    problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(TestContext.Current.CancellationToken);
                }
                else
                {
                    response.StatusCode.Should().Be(HttpStatusCode.NoContent, "until it has been asked, the camera is only not ready yet");
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
            }

            problem.Should().NotBeNull("the camera was asked and answered with nothing");
            problem!.Status.Should().Be(StatusCodes.Status502BadGateway);
            problem.Detail.Should().NotBeNullOrEmpty();

            _log.LevelsOfEventsWith(("StatusCode", "502")).Should().NotBeEmpty("the request line is written")
                .And.AllBeEquivalentTo(LogEventLevel.Warning, "a polled camera's failure is not one of Homespool's");
        }
    }

    /// <summary>
    /// A camera that answers is never said to have failed, on the way to its first picture or after it.
    /// </summary>
    [Fact]
    public async Task AWorkingCameraIsNeverABadGateway()
    {
        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "working-watcher@example.com");

        using (client)
        {
            Camera camera = await CameraPage.AddNetworkCameraAsync(_factory, client, user, "working", Working);

            bool pictured = false;

            for (int attempt = 0; attempt < 100 && !pictured; attempt++)
            {
                using HttpResponseMessage response = await client.GetAsync(
                    $"/api/v1/cameras/{camera.Uuid}/frame", TestContext.Current.CancellationToken);

                response.StatusCode.Should().BeOneOf([HttpStatusCode.NoContent, HttpStatusCode.OK],
                                                     "the camera has answered every time it was asked");

                pictured = response.StatusCode == HttpStatusCode.OK;

                if (!pictured)
                {
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
            }

            pictured.Should().BeTrue("a working camera's picture arrives within a few polls");
        }
    }

    /// <summary>
    /// A camera that stops answering while watched is said to have failed as soon as an attempt after
    /// its last picture fails, rather than served that picture as current until its maximum age - a
    /// minute by default, which is what this runs with - is up.
    /// </summary>
    [Fact]
    public async Task ACameraThatStopsAnsweringIsABadGatewayBeforeItsLastPictureExpires()
    {
        (HSUser user, HttpClient client) = await EnrolmentFlowHelper.CreateAuthenticatedUserAsync(
            _factory, "dying-watcher@example.com");

        using (client)
        {
            Camera camera = await CameraPage.AddNetworkCameraAsync(_factory, client, user, "dying", Dying);

            (await PollUntilAsync(client, camera.Uuid, HttpStatusCode.OK)).Should().BeTrue("the camera works to begin with");

            _sidecar.AddCamera(Dying, FakeCamera.Jpeg with { Producing = false });

            (await PollUntilAsync(client, camera.Uuid, HttpStatusCode.BadGateway)).Should().BeTrue(
                "the attempt after the last picture failed, and that picture is not current any more");
        }
    }

    /// <summary>Polls the frame as the page does, about every 100 ms for up to 10 s, until it answers <paramref name="wanted"/>.</summary>
    private static async Task<bool> PollUntilAsync(HttpClient client, System.Guid uuid, HttpStatusCode wanted)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            using HttpResponseMessage response = await client.GetAsync(
                $"/api/v1/cameras/{uuid}/frame", TestContext.Current.CancellationToken);

            if (response.StatusCode == wanted)
            {
                return true;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }
}
