using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

using Homespool.Data;
using Homespool.Host.E2ETest;

using static Microsoft.Playwright.Assertions;

namespace Homespool.Host.BrowserTest;

/// <summary>
/// The polled still on a printer page, in a real browser - <c>camera.js</c>.
/// </summary>
public sealed class CameraStillTests(Browsers browsers)
{
    /// <summary>
    /// A camera that sends pictures shows one, decoded, with its age beside it and nothing over it. A
    /// fresh one is "just now", not "live": the live view's button sits on this picture, and "live" under
    /// it read as though its video were already playing.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task AWorkingCameraShowsAPicture(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(browsers, engine, "still-working", FakeCamera.Jpeg);

        await Expect(scenario.Image).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(scenario.Image).ToHaveJSPropertyAsync("naturalWidth", 32);
        await Expect(scenario.Page.Locator(".camera-status")).ToBeHiddenAsync();
        await Expect(scenario.Caption).ToHaveTextAsync(await scenario.CaptionLabelAsync("now"));
        await Expect(scenario.Caption).Not.ToHaveTextAsync(
            new Regex($"^{Regex.Escape(await scenario.LabelAsync("live"))}$", RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// A camera with nothing to show yet is said to be capturing, in the page's language - the script
    /// writes it again on every poll that comes back empty, and used to write it in English.
    /// </summary>
    /// <remarks>
    /// Every answer is an empty one with no word of failure, which is what a camera still being asked
    /// gets. A camera that does not answer at all is told apart by the server now, and reads as not
    /// answering instead - see <see cref="ACameraThatNeverAnswersSaysWhichAddressWasTried"/>.
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraWithNothingYetIsCapturingInThePagesLanguage(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-capturing", FakeCamera.Jpeg with { Producing = false },
            beforePage: AnswerEveryFrameEmpty, locale: "da-DK");

        await Expect(scenario.Page.Locator("html")).ToHaveAttributeAsync("lang", "da");

        // Two empty answers, so the script has certainly finished with the first: the page renders the
        // same words before any poll, and checking only those would prove nothing about the script.
        for (int answered = 0; answered < 2; answered++)
        {
            await scenario.Page.WaitForResponseAsync(
                response => response.Url.EndsWith("/frame", System.StringComparison.Ordinal) && response.Status == 204,
                new() { Timeout = 15_000 });
        }

        await Expect(scenario.Page.Locator(".camera-status-text")).ToHaveTextAsync(await scenario.StatusLabelAsync("capturing"));
        await Expect(scenario.Image).ToBeHiddenAsync();
    }

    /// <summary>
    /// A camera that has never sent a picture is given up on after the same silence as one that
    /// stopped, rather than said to be capturing for as long as the page stays open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every answer is an empty one with no word of failure, so this is the page's own rule alone:
    /// what a page gets when the server has nothing to say, a stream server it cannot use for one.
    /// Without an address it does not know to be the problem, it says nothing about one.
    /// </para>
    /// <para>
    /// Real time, fifteen seconds of it, for the reason <see cref="ACameraThatStopsAnsweringIsTakenDown"/>
    /// gives.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraThatNeverSendsAPictureIsGivenUpOn(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-never-sent", FakeCamera.Jpeg with { Producing = false },
            beforePage: AnswerEveryFrameEmpty, locale: "da-DK");

        ILocator status = scenario.Page.Locator(".camera-status-text");
        await Expect(status).ToHaveTextAsync(await scenario.StatusLabelAsync("capturing"));

        await Expect(status).ToHaveTextAsync(await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 30_000 });
        await Expect(scenario.Page.Locator(".camera-status-hint")).ToBeHiddenAsync();
        await Expect(scenario.Image).ToBeHiddenAsync();
    }

    /// <summary>
    /// A camera the server has asked, and which did not answer, is said to be not answering at once,
    /// with the address that was tried and the way to change it - which is what somebody whose camera
    /// moved to another address with its DHCP lease needs to see.
    /// </summary>
    /// <remarks>
    /// Inside ten seconds, which the page's own rule cannot manage: it waits fifteen. So this passes
    /// only on the server's word.
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraThatNeverAnswersSaysWhichAddressWasTried(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-moved", FakeCamera.Jpeg with { Producing = false }, locale: "da-DK");

        await Expect(scenario.Page.Locator("html")).ToHaveAttributeAsync("lang", "da");
        await Expect(scenario.Page.Locator(".camera-status-text")).ToHaveTextAsync(
            await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 10_000 });

        ILocator hint = scenario.Page.Locator(".camera-status-hint");
        await Expect(hint).ToBeVisibleAsync();
        await Expect(hint).ToContainTextAsync("rtsp://192.0.2.1");

        string frame = await scenario.View.GetAttributeAsync("data-camera-frame") ?? string.Empty;
        string uuid = frame.Split('/')[^2];
        await Expect(hint.Locator("a")).ToHaveAttributeAsync("href", new Regex($"/Cameras\\?edit={Regex.Escape(uuid)}$"));
        await Expect(scenario.Image).ToBeHiddenAsync();
    }

    /// <summary>
    /// A camera that stops answering while watched is taken down after the page's fifteen seconds with
    /// the address that was tried, not only once the server's last picture has aged out - a minute by
    /// default, which is what this runs with.
    /// </summary>
    /// <remarks>
    /// <see cref="ACameraThatStopsAnsweringIsTakenDown"/> shortens the maximum age to four seconds,
    /// which is why it could not see the address arrive late.
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraThatStopsAnsweringSaysWhichAddressWasTried(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-dying", FakeCamera.Jpeg, locale: "da-DK");

        await Expect(scenario.Image).ToBeVisibleAsync(new() { Timeout = 15_000 });

        scenario.Host.Sidecar.AddCamera(scenario.Source, FakeCamera.Jpeg with { Producing = false });

        // One failed attempt is not an unavailable camera: the picture stays a while, with its age.
        await Expect(scenario.Image).ToBeVisibleAsync();

        await Expect(scenario.Page.Locator(".camera-status-text")).ToHaveTextAsync(
            await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 30_000 });
        await Expect(scenario.Page.Locator(".camera-status-hint")).ToBeVisibleAsync();
        await Expect(scenario.Image).ToBeHiddenAsync();
    }

    /// <summary>
    /// A camera that comes back leaves nothing of its failure behind in the status, though the status
    /// is hidden: the live view shows that same element while it connects and when it hands the panel
    /// back, and a working camera would otherwise read "not answering" there, address and all.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraThatComesBackLeavesNoFailureInItsStatus(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-back", FakeCamera.Jpeg with { Producing = false }, locale: "da-DK");

        ILocator text = scenario.Page.Locator(".camera-status-text");
        ILocator hint = scenario.Page.Locator(".camera-status-hint");
        await Expect(text).ToHaveTextAsync(await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 10_000 });
        await Expect(hint).ToBeVisibleAsync();

        scenario.Host.Sidecar.AddCamera(scenario.Source, FakeCamera.Jpeg);

        await Expect(scenario.Image).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(text).ToHaveTextAsync(await scenario.StatusLabelAsync("capturing"));
        await Expect(hint).ToHaveClassAsync(new Regex(@"\bd-none\b"));
    }

    /// <summary>
    /// Live view starting on a camera that is not answering finds the status saying "capturing", which
    /// is what it shows while it connects - not the failure, and not its address.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task LiveViewStartingFindsTheStatusCapturing(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-live-reset", FakeCamera.Jpeg with { Producing = false }, locale: "da-DK");

        ILocator text = scenario.Page.Locator(".camera-status-text");
        await Expect(text).ToHaveTextAsync(await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 10_000 });

        // What camera-live.js tells the poller when it takes the panel over.
        await scenario.View.DispatchEventAsync("camera-live-started");

        await Expect(text).ToHaveTextAsync(await scenario.StatusLabelAsync("capturing"));
        await Expect(scenario.Page.Locator(".camera-status-hint")).ToHaveClassAsync(new Regex(@"\bd-none\b"));
    }

    /// <summary>
    /// A picture with no caption beside it keeps refreshing - the front page's drop dialog, whose view
    /// arrives after load. Writing its age to a caption that is not there threw at the end of the first
    /// poll, before the next was scheduled, and that picture never changed again.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task APictureWithNoCaptionKeepsRefreshing(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(browsers, engine, "still-uncaptioned", FakeCamera.Jpeg);

        // Bound the way the drop dialog's is, by the hook for views that arrive after load, and marked
        // up as that dialog's is: a view and its picture, with nothing beside them.
        await scenario.Page.EvaluateAsync("""
            () => {
                const frame = document.querySelector("[data-camera-frame]").dataset.cameraFrame;
                const host = document.createElement("div");
                host.id = "uncaptioned";
                host.innerHTML =
                    '<div class="camera-view" data-camera-frame="' + frame + '">' +
                    '<img class="camera-image d-none" alt="" /><div class="camera-status"></div></div>';
                document.body.appendChild(host);
                window.homespoolCameras.attachWithin(host);
            }
            """);

        ILocator picture = scenario.Page.Locator("#uncaptioned .camera-image");
        await Expect(picture).ToHaveAttributeAsync("src", new Regex("^blob:"), new() { Timeout = 15_000 });
        string? first = await picture.GetAttributeAsync("src");

        // Every frame fetched is a new blob, so a changed source is a poll that came back.
        await Expect(picture).Not.ToHaveAttributeAsync("src", first!, new() { Timeout = 10_000 });
    }

    /// <summary>
    /// The Set ready dialog has its own view of the camera, and asks for pictures only while it is
    /// open: closed, it kept the camera capturing underneath a live view of the same camera. Opened
    /// again it shows a new picture and not the one it closed on, which would answer "is the sheet
    /// clear?" with the past.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task TheSetReadyDialogAsksForPicturesOnlyWhileItIsOpen(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(browsers, engine, "still-dialog", FakeCamera.Jpeg);

        AllowRemoteReady(scenario);
        await scenario.Page.ReloadAsync();

        ILocator dialog = scenario.Page.Locator("#set-ready");
        ILocator picture = dialog.Locator(".camera-image");

        // Live, so the page's own view has stopped asking and only the dialog's could be.
        await scenario.WatchLiveAsync();
        (await FramesAskedForAsync(scenario)).Should().Be(0, "nobody can see the dialog's picture");

        await OpenAsync(scenario, dialog);
        await Expect(picture).ToBeVisibleAsync(new() { Timeout = 15_000 });
        string? closedOn = await picture.GetAttributeAsync("src");

        await dialog.Locator(".btn-close").ClickAsync();
        await Expect(dialog).ToBeHiddenAsync();
        (await FramesAskedForAsync(scenario)).Should().Be(0, "the dialog is closed again");
        (await picture.GetAttributeAsync("src")).Should().BeNull("an old frame kept anywhere is one that can come back");

        await OpenAsync(scenario, dialog);
        await Expect(picture).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Expect(picture).Not.ToHaveAttributeAsync("src", closedOn!);
    }

    /// <summary>
    /// The drop dialog's camera is asked for pictures only while its step is on show, and once at a
    /// time however often the step is come back to.
    /// </summary>
    /// <remarks>
    /// The dialog's content is written here, in the shape of <c>_TileDrop.cshtml</c>: the server offers
    /// the camera's step only for a printer that is connected.
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task TheDropDialogAsksForPicturesOnlyOnItsCameraStep(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(browsers, engine, "still-drop", FakeCamera.Jpeg);

        IPage page = scenario.Page;
        string? frame = await scenario.View.GetAttributeAsync("data-camera-frame");

        await page.RouteAsync("**/*handler=Conflicts*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = $"""
                <button type="button" class="btn-close" data-bs-dismiss="modal"></button>
                <div data-drop-step="action"><button type="button" data-drop-goto="ready">Ready</button></div>
                <div data-drop-step="ready" class="d-none">
                    <div class="camera-view" data-camera-frame="{frame}" data-label-capturing="Capturing">
                        <img class="camera-image d-none" alt="" /><div class="camera-status"></div>
                    </div>
                    <button type="button" data-drop-goto="action">Back</button>
                </div>
                """,
        }));

        await page.GotoAsync("/");

        int asked = 0;
        page.Request += (_, request) =>
        {
            if (request.Url.EndsWith("/frame", System.StringComparison.Ordinal))
            {
                Interlocked.Increment(ref asked);
            }
        };

        ILocator dialog = page.Locator("[data-drop-dialog]");
        ILocator picture = dialog.Locator(".camera-image");

        await DropAsync();
        (await AskedAsync()).Should().Be(0, "the camera's step has not been shown");

        await dialog.Locator("[data-drop-goto=ready]").ClickAsync();
        await Expect(picture).ToBeVisibleAsync(new() { Timeout = 15_000 });

        await dialog.Locator("[data-drop-goto=action]").ClickAsync();
        (await AskedAsync()).Should().Be(0, "the camera's step has been left");
        (await picture.GetAttributeAsync("src")).Should().BeNull("an old frame kept anywhere is one that can come back");

        await dialog.Locator("[data-drop-goto=ready]").ClickAsync();
        await Expect(picture).ToBeVisibleAsync(new() { Timeout = 15_000 });
        (await AskedAsync()).Should().BeInRange(1, 3, "one poll every two seconds is at most three");

        await dialog.Locator(".btn-close").ClickAsync();
        await Expect(dialog).ToBeHiddenAsync();
        (await AskedAsync()).Should().Be(0, "the dialog is closed");

        // The next drop brings a new view, and the one before it stays quiet.
        await DropAsync();
        (await AskedAsync()).Should().Be(0, "the new camera's step has not been shown");

        async Task DropAsync()
        {
            IJSHandle files = await page.EvaluateHandleAsync("""
                () => {
                    const transfer = new DataTransfer();
                    transfer.items.add(new File(["G28"], "part.gcode"));
                    return transfer;
                }
                """);

            await page.Locator("[data-drop-target]").First.DispatchEventAsync("drop", new { dataTransfer = files });
            await Expect(dialog.Locator("[data-drop-goto=ready]")).ToBeVisibleAsync();
        }

        // Over a little more than two polls' time, after a moment for one already on its way.
        async Task<int> AskedAsync()
        {
            await Task.Delay(500);
            int before = Volatile.Read(ref asked);
            await Task.Delay(4500);

            return Volatile.Read(ref asked) - before;
        }
    }

    /// <summary>
    /// A picture with no caption cannot say how old it is, so one the server has held for a while is
    /// not shown there: the dialog waits for the next.
    /// </summary>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ADialogDoesNotShowAnOldPicture(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(browsers, engine, "still-dialog-old", FakeCamera.Jpeg);

        AllowRemoteReady(scenario);

        // Every answer is a picture taken half a minute ago, which the server still serves.
        await scenario.Page.RouteAsync("**/frame", async route =>
        {
            System.DateTimeOffset now = System.DateTimeOffset.UtcNow;

            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "image/jpeg",
                BodyBytes = FakeCamera.FrameWithTables.ToArray(),
                Headers = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["Date"] = now.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    ["X-Frame-Captured-At"] = now.AddSeconds(-30).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                },
            });
        });
        await scenario.Page.ReloadAsync();

        ILocator dialog = scenario.Page.Locator("#set-ready");

        // The page's own view shows it, because its caption gives the age.
        await Expect(scenario.Page.Locator("[data-deck-camera] .camera-image")).ToBeVisibleAsync(new() { Timeout = 15_000 });

        await OpenAsync(scenario, dialog);

        for (int answered = 0; answered < 3; answered++)
        {
            await scenario.Page.WaitForResponseAsync(
                response => response.Url.EndsWith("/frame", System.StringComparison.Ordinal),
                new() { Timeout = 15_000 });
        }

        await Expect(dialog.Locator(".camera-image")).ToBeHiddenAsync();
        await Expect(dialog.Locator(".camera-status")).ToBeVisibleAsync();
    }

    /// <summary>
    /// A camera that stops answering has its picture taken down and is said to be not answering,
    /// rather than leaving its last frame on screen looking like now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In Danish, so that every word checked here proves it came from the page: in English the page's
    /// wording and a sentence written into the script are the same string.
    /// </para>
    /// <para>
    /// Real time, about twenty seconds of it: the server stops serving the old frame after its
    /// maximum age - four seconds here, which has to outlast the page's two-second poll or no frame is
    /// ever fresh enough to serve - and the page gives a silent camera fifteen before it calls it.
    /// The page's own clock cannot be run forward instead, because a jump longer than a few polls is
    /// read, correctly, as the page having stopped asking rather than the camera having stopped
    /// answering.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(Browsers.Chromium)]
    [InlineData(Browsers.WebKit)]
    public async Task ACameraThatStopsAnsweringIsTakenDown(string engine)
    {
        await using CameraScenario scenario = await CameraScenario.OpenAsync(
            browsers, engine, "still-silent", FakeCamera.Jpeg,
            configure: factory => factory.ConfigurationOverrides["Cameras:MaxAgeSeconds"] = "4",
            locale: "da-DK");

        await Expect(scenario.Page.Locator("html")).ToHaveAttributeAsync("lang", "da");
        await Expect(scenario.Image).ToBeVisibleAsync(new() { Timeout = 15_000 });

        scenario.Host.Sidecar.AddCamera(scenario.Source, FakeCamera.Jpeg with { Producing = false });

        // Aged in the page's own words on the way down.
        string secondsAgo = Regex.Escape(await scenario.CaptionLabelAsync("seconds-ago"))
                                 .Replace(@"\{0}", @"\d+", System.StringComparison.Ordinal);
        await Expect(scenario.Caption).ToHaveTextAsync(new Regex($"^{secondsAgo}$"), new() { Timeout = 20_000 });

        await Expect(scenario.Page.Locator(".camera-status-text")).ToHaveTextAsync(
            await scenario.StatusLabelAsync("not-answering"), new() { Timeout = 40_000 });
        await Expect(scenario.Image).ToBeHiddenAsync();
        (await scenario.Image.GetAttributeAsync("src")).Should().BeNull("an old frame kept anywhere is one that can come back");
        await Expect(scenario.Caption).ToBeEmptyAsync();
    }

    /// <summary>Lets the scenario's printer be readied from the page, which is what puts the dialog on it.</summary>
    private static void AllowRemoteReady(CameraScenario scenario)
    {
        using IServiceScope scope = scenario.Host.Factory.Services.CreateScope();
        HomespoolDbContext context = scope.ServiceProvider.GetRequiredService<HomespoolDbContext>();

        context.Printers.Single().RemoteReadyAllowed = true;
        context.SaveChanges();
    }

    /// <summary>
    /// How many pictures the sidecar is asked for over three polls' time, after a moment for one
    /// already on its way.
    /// </summary>
    private static async Task<int> FramesAskedForAsync(CameraScenario scenario)
    {
        await Task.Delay(1500);
        int before = Frames();
        await Task.Delay(6000);

        return Frames() - before;

        int Frames()
        {
            return scenario.Host.Sidecar.Requests.Count(
                request => request.Contains("/api/frame.jpeg", System.StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Opens the dialog as the page's button does. The button itself is offered only for a printer that
    /// is connected and could be readied, which this one is not.
    /// </summary>
    private static async Task OpenAsync(CameraScenario scenario, ILocator dialog)
    {
        await scenario.Page.EvaluateAsync("() => bootstrap.Modal.getOrCreateInstance('#set-ready').show()");
        await Expect(dialog).ToBeVisibleAsync();
    }

    /// <summary>
    /// Answers every poll for a picture with an empty one and no word of failure, whatever the server
    /// would have said.
    /// </summary>
    private static Task AnswerEveryFrameEmpty(IBrowserContext context)
    {
        return context.RouteAsync("**/frame", route => route.FulfillAsync(new() { Status = 204 }));
    }
}
