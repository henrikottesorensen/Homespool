using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

using Homespool.Host.Authorisation;
using Homespool.Host.Cameras;
using Homespool.Host.DTO;
using Homespool.Host.Http;
using Homespool.Host.Middleware;
using Homespool.Model;
using Homespool.Model.Entities;

// Its two statuses share an arm because a union holds six and this action answers with seven. They are
// the two that are about the stream server: it was not asked, or it did not answer.
using OfferNotAnswered = Microsoft.AspNetCore.Http.HttpResults.Results<
    Homespool.Host.Controllers.TooManyRequestsProblem,
    Homespool.Host.Controllers.BadGatewayProblem>;

namespace Homespool.Host.Controllers;

/// <summary>
/// Serving camera pictures. <c>/api/v1/cameras</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing may reach the stream server except through here.</b> Its API has no authorisation of
/// its own - the credential added 2026-08-09 is one password for everything, with no notion of which
/// cameras a caller may see - and <c>frame.jpeg</c> takes a stream name as a query parameter. So a
/// browser is never pointed at the sidecar: knowing a camera's identifier would otherwise be the
/// whole of the access control.
/// </para>
/// <para>
/// <b>A request is also what schedules the next capture.</b> Frames are fetched only while somebody
/// is looking, so this endpoint being called is the signal that somebody is - see
/// <see cref="CameraFrameCache"/>. Nothing polls in the background, and a camera nobody has open
/// costs nothing.
/// </para>
/// </remarks>
[ApiController]
[Route("/api/v1/cameras")]
[Authorize(Policy = Policies.Api)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
public class CameraController : ControllerBase
{
    private readonly CameraAccessService _access;
    private readonly CameraFrameCache _frames;
    private readonly Go2RtcClient _streamServer;
    private readonly CameraStreamRelay _relay;
    private readonly CameraLiveAvailability _liveView;
    private readonly MjpegStreamLimiter _streamLimiter;
    private readonly WebRtcOfferLimiter _offerLimiter;
    private readonly UserManager<HSUser> _userManager;

    public CameraController(CameraAccessService access,
                            CameraFrameCache frames,
                            Go2RtcClient streamServer,
                            CameraStreamRelay relay,
                            CameraLiveAvailability liveView,
                            MjpegStreamLimiter streamLimiter,
                            WebRtcOfferLimiter offerLimiter,
                            UserManager<HSUser> userManager)
    {
        _access = access;
        _frames = frames;
        _streamServer = streamServer;
        _relay = relay;
        _liveView = liveView;
        _streamLimiter = streamLimiter;
        _offerLimiter = offerLimiter;
        _userManager = userManager;
    }

    /// <summary>
    /// Every camera the caller may watch. <c>GET /api/v1/cameras</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Opens no camera.</b> Codecs come from what is already known - see
    /// <see cref="CameraLiveAvailability.Remembered"/> - because asking every camera would wait out the
    /// probe deadline of each one that is off, on every call.
    /// </para>
    /// <para>
    /// <b>A bound printer is named only to a caller who may see it</b> - the listing decides that, see
    /// <see cref="CameraAccessService.ListAsync"/>.
    /// </para>
    /// </remarks>
    [HttpGet]
    public async Task<Results<Ok<IReadOnlyList<CameraReadDTO>>, ForbiddenProblem>> List(CancellationToken cancellationToken)
    {
        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        Caller caller = CallerResolver.For(userId.Value, User);

        IReadOnlyList<ListedCamera> cameras = await _access.ListAsync(caller, cancellationToken).ConfigureAwait(false);

        List<CameraReadDTO> listed = new(cameras.Count);

        foreach ((Camera camera, Printer? printer) in cameras)
        {
            KnownCodecs? known = _liveView.Remembered(camera.Uuid);

            listed.Add(new CameraReadDTO
            {
                Uuid = camera.Uuid,
                Name = camera.Name,
                TeamUuid = camera.Team!.Uuid,
                PrinterUuid = printer?.Uuid,
                Codecs = known is null ? null : [.. known.Codecs.Order(StringComparer.Ordinal)],
                Transport = known?.Transport,
            });
        }

        return TypedResults.Ok<IReadOnlyList<CameraReadDTO>>(listed);
    }

    /// <summary>
    /// The camera's current picture. <c>GET /api/v1/cameras/{uuid}/frame</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Answers 204 rather than a stale picture.</b> A frame past its maximum age is discarded by
    /// the cache, so "nothing current" is a real answer and the caller shows that it is capturing. A
    /// day-old photograph of a clear print bed looks exactly like a current one, which is the whole
    /// reason this is not allowed to serve one.
    /// </para>
    /// <para>
    /// The first request after a quiet period will usually be a 204: it starts the capture rather
    /// than waiting for it, so a slow camera cannot make a page slow. The next poll has the picture.
    /// </para>
    /// <para>
    /// <b>A camera that was asked and did not answer is a 502</b>, as it is for the live stream: this
    /// is a gateway, and what failed is behind it. A 204 is a success, and kept for a camera still
    /// being asked; answering a failed one with it too left a caller nothing to stop waiting on, which
    /// is how a camera whose DHCP lease moved it read "capturing" for as long as a page stayed open.
    /// The failure counts until a frame arrives or it is older than a frame may be - see
    /// <see cref="CameraFrameCache.FailedAt"/>.
    /// </para>
    /// <para>
    /// <b>The 502 wins over a frame still within its maximum age.</b> A camera that dies while watched
    /// would otherwise go on being served its last picture for up to a minute, and a caller would learn
    /// why it stopped changing only when that ran out. A page already showing the picture keeps it,
    /// with its age, until its own silence rule takes it down.
    /// </para>
    /// <para>
    /// The page polls this every couple of seconds, so that 502 is logged at Warning rather than as
    /// an error on every poll: the camera's fault, already logged once per attempt by the fetcher.
    /// </para>
    /// </remarks>
    [HttpGet]
    [Route("{uuid:guid}/frame")]

    // The 200 is said here because a file result carries no metadata of its own; the rest of the
    // answers say theirs through the union.
    [Produces(MediaTypeNames.Image.Jpeg)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [LogBadGatewayAsWarning]
    public async Task<Results<FileContentHttpResult, NoContent, ForbiddenProblem, NotFoundProblem, BadGatewayProblem>> Frame(
        Guid uuid,
        CancellationToken cancellationToken)
    {
        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        Camera? camera = await _access
                               .FindAsync(uuid, CallerResolver.For(userId.Value, User), Capability.ViewCamera, cancellationToken)
                               .ConfigureAwait(false);

        // Not found and not permitted are deliberately the same answer, following
        // PrinterAccessService: a UUID that answers differently is a way to learn which exist.
        if (camera is null)
        {
            return this.NotFoundProblem("No such camera.");
        }

        // Asking is what schedules the next capture. Ordered before the read so that the very first
        // request on a cold camera starts the work rather than only discovering there is none.
        //
        // No address means the sidecar has no credential and is not used, so there is nothing to
        // schedule. The read below then finds no frame and answers 204 - the same answer a camera
        // that is switched off gives, which is honest: there is no current picture either way.
        if (_streamServer.FrameUrl(camera.Uuid) is Uri frameUrl)
        {
            _frames.RequestRefresh(camera.Id, frameUrl);
        }

        // Asked, and it did not answer: said now, so the page need not wait to give up on it. Ahead
        // of the frame, which a failure is always newer than - a frame arriving clears it - so the
        // picture taken before a camera died is not handed out as current for the rest of its
        // maximum age.
        if (_frames.FailedAt(camera.Id) is not null)
        {
            return this.BadGatewayProblem("The camera did not answer.");
        }

        CameraFrame? frame = _frames.Current(camera.Id);
        if (frame is null)
        {
            return TypedResults.NoContent();
        }

        // No caching anywhere: this resource is different every couple of seconds, and a cached
        // frame is the stale picture the age rule exists to prevent - reintroduced by a proxy.
        Response.Headers.CacheControl = CacheControlValues.NoStoreNoCacheMustRevalidate;
        Response.Headers[CustomHeaderNames.FrameCapturedAt] =
            frame.CapturedAt.ToString("O", CultureInfo.InvariantCulture);

        // Said here rather than repeated from the frame: what this origin serves is decided by this
        // origin, whatever was stored.
        return TypedResults.File(frame.Bytes, MediaTypeNames.Image.Jpeg);
    }

    /// <summary>
    /// Whether this camera can be watched live. <c>GET /api/v1/cameras/{uuid}/live</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Asked by the page rather than decided while it renders, and that is the whole point of it
    /// being an endpoint.</b> The answer depends on the codec the sidecar reports, and a stream it
    /// has not yet connected to reports none — so a page rendered a moment after the stack came up
    /// would decide "no" for a camera that can, and go on saying so until somebody reloaded. Asking
    /// separately means the button appears when it becomes true.
    /// </para>
    /// <para>
    /// <b>The first ask may open the camera briefly.</b> The codec is probed over RTSP the first
    /// time it is needed and remembered for the life of the process - see
    /// <see cref="CameraLiveAvailability"/> for how, and for why a camera that does not answer gets
    /// no button rather than a hopeful one.
    /// </para>
    /// </remarks>
    [HttpGet]
    [Route("{uuid:guid}/live")]
    public async Task<Results<Ok<CameraLiveOption>, ForbiddenProblem, NotFoundProblem>> Live(
        Guid uuid,
        CancellationToken cancellationToken)
    {
        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        Camera? camera = await _access
                               .FindAsync(uuid, CallerResolver.For(userId.Value, User), Capability.ViewCamera, cancellationToken)
                               .ConfigureAwait(false);

        if (camera is null)
        {
            return this.NotFoundProblem("No such camera.");
        }

        LiveTransport transport = await _liveView.HowToWatchAsync(camera.Uuid, cancellationToken)
                                                 .ConfigureAwait(false);

        return TypedResults.Ok(transport == LiveTransport.None ?
            new CameraLiveOption(false) :
            new CameraLiveOption(true, transport));
    }

    /// <summary>
    /// The camera's continuous MJPEG stream, relayed from the stream server.
    /// <c>GET /api/v1/cameras/{uuid}/stream.mjpeg</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>How a JPEG camera is watched live</b>: WebRTC does not carry JPEG, and every frame of this
    /// stream is complete, so it starts instantly where H.264 waits for a keyframe. The browser side
    /// is a plain <c>&lt;img&gt;</c>, which every engine tested renders - the same mechanism Home
    /// Assistant's camera proxy relies on.
    /// </para>
    /// <para>
    /// Relayed rather than linked for the reason at the top of this class: the browser is never
    /// pointed at the sidecar. The body is copied through as it arrives and ends when the viewer
    /// goes away (<see cref="HttpContext.RequestAborted"/>), which is also what releases the
    /// sidecar's consumer and lets the camera go idle again.
    /// </para>
    /// <para>
    /// <b>An account may hold only <see cref="CameraOptions.MaxMjpegStreamsPerUser"/> of these at
    /// once</b>, and one more is answered 429 before the sidecar is asked for anything. A browser shows that
    /// the way it shows any stream that did not start, since an <c>&lt;img&gt;</c> cannot read a status.
    /// </para>
    /// <para>
    /// <c>EmptyHttpResult</c> stands for success in the union because the streaming has already
    /// happened by the time anything is returned: the body is written as it is read, and the result
    /// object's only job is to not touch what was streamed.
    /// </para>
    /// <para>
    /// <b><paramref name="view"/> is the page's name for this live view</b>, so that
    /// <see cref="StopStream"/> can end it. Optional: a script without one ends its stream by leaving.
    /// </para>
    /// </remarks>
    [HttpGet]
    [Route("{uuid:guid}/stream.mjpeg")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    public async Task<Results<EmptyHttpResult, ForbiddenProblem, NotFoundProblem, ConflictProblem, TooManyRequestsProblem, BadGatewayProblem>> Stream(
        Guid uuid,
        [FromQuery] Guid? view,
        CancellationToken cancellationToken)
    {
        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        Camera? camera = await _access
                               .FindAsync(uuid, CallerResolver.For(userId.Value, User), Capability.ViewCamera, cancellationToken)
                               .ConfigureAwait(false);

        if (camera is null)
        {
            return this.NotFoundProblem("No such camera.");
        }

        // Re-checked rather than trusted, following WebRtc below: this endpoint is reachable on its
        // own, and relaying a camera whose codec the stream cannot carry would tie up the first-frame
        // wait for an answer that is already known.
        if (await _liveView.HowToWatchAsync(camera.Uuid, cancellationToken).ConfigureAwait(false) !=
            LiveTransport.Mjpeg)
        {
            return this.ConflictProblem("This camera is not watched over MJPEG.");
        }

        // Taken before the relay opens its sidecar connection and held until the copy below ends,
        // so what is counted is exactly what costs: the connection and its buffer. After the two
        // checks above, so a camera the caller cannot see or cannot watch never uses one up.
        using MjpegStreamLease? slot = _streamLimiter.TryAcquire(userId.Value, camera.Uuid, view);

        if (slot is null)
        {
            return this.TooManyRequestsProblem("This account already has as many live streams open as it may. Close one and try again.");
        }

        // Ended by whichever comes first: the viewer leaving, or the page asking for it to stop.
        using CancellationTokenSource watching =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, slot.Stopped);

        // Nothing is answered until a whole frame has arrived - the relay proves the camera is
        // producing pictures before 200 is committed, because the stream server cannot (it answers
        // success before it knows). See CameraStreamRelay.
        using LiveMjpegStream? live = await _relay.OpenAsync(camera.Uuid, watching.Token)
                                                  .ConfigureAwait(false);

        if (live is null)
        {
            return this.BadGatewayProblem("The camera produced no pictures.");
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = live.ContentType;
        Response.Headers.CacheControl = CacheControlValues.NoStoreNoCacheMustRevalidate;
        Response.Headers.Pragma = CacheControlValues.NoCache;

        // The front proxy buffers upstream responses by default, which would hold every frame back;
        // nginx honours this header per response, so the compose deployment needs no config change.
        Response.Headers[CustomHeaderNames.AccelBuffering] = "no";

        // Response buffering would hold frames back until some threshold, which for a stream that
        // never ends means never. Kestrel flushes on each write once buffering is off.
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            await live.CopyToAsync(Response.Body, watching.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or
                                                       IOException or
                                                       HttpRequestException)
        {
            // The viewer left, the page stopped the view, or the sidecar closed the stream. Either
            // way the answer has already started and there is nobody to tell.
        }

        // The viewer is still here, so the stream ended at the sidecar's end - a restart, or the
        // camera going away - or was stopped by the page. Ending the response cleanly would leave the
        // browser showing the last frame with nothing to say it stopped: no error event, and the
        // picture's size unchanged, measured in Chromium and WebKit. A connection that breaks instead
        // drops the picture's size to zero, which is what the page watches for, and which a Homespool
        // restart does anyway; and it is the one end of a stopped view Safari cannot ignore.
        if (!cancellationToken.IsCancellationRequested)
        {
            HttpContext.Abort();
        }

        return TypedResults.Empty;
    }

    /// <summary>
    /// Ends the caller's own live MJPEG view of a camera, by the name the page gave it when it opened
    /// the stream.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Safari is why this exists.</b> A page stops watching by taking the picture's source away, and
    /// Chromium closes the connection when it does. Safari does not - measured on the appliance, the
    /// stream went on for as long as the tab stayed open, the sidecar holding the camera and the relay
    /// copying frames to a picture that showed a still - and nothing a page can do to an
    /// <c>&lt;img&gt;</c> changes that. A connection the server breaks, it has to give up.
    /// </para>
    /// <para>
    /// <b>Only the caller's own views are found</b>, and anything else - another account's view, a name
    /// never used, a view already ended - is the same 404, so the names are not a way to learn what
    /// anybody else is watching. No permission on the camera is asked for: ending one's own stream
    /// takes nothing from anybody.
    /// </para>
    /// <para>
    /// A write on <c>/api/v1</c> with a named caller, the printer page's live view, and no entity: a
    /// live view is not stored anywhere.
    /// </para>
    /// </remarks>
    [HttpDelete]
    [Route("{uuid:guid}/stream/{view:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Results<NoContent, ForbiddenProblem, NotFoundProblem> StopStream(Guid uuid, Guid view)
    {
        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        return _streamLimiter.Stop(userId.Value, uuid, view) ?
            TypedResults.NoContent() :
            this.NotFoundProblem("No such live view.");
    }

    /// <summary>
    /// Exchanges a browser's WebRTC offer for the stream server's answer.
    /// <c>POST /api/v1/cameras/{uuid}/webrtc</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is where the permission is spent, and it is the only place it can be.</b> The pictures
    /// do not come through here — media goes straight from the sidecar to the browser over its own
    /// port, which is the one thing about WebRTC that cannot be proxied. What passes through is the
    /// handshake that hands over the ICE credentials, so refusing here is refusing the stream, and a
    /// published media port on its own gives out nothing.
    /// </para>
    /// <para>
    /// <b>Availability is re-checked rather than trusted</b>, even though the page has asked already:
    /// this endpoint is reachable on its own, and an offer for a camera whose codec cannot be carried
    /// would otherwise be forwarded for the sidecar to refuse — which answers, correctly but
    /// unhelpfully, that the gateway is at fault.
    /// </para>
    /// <para>
    /// <b>The offer is read for its directions and nothing else.</b> The sidecar takes its role from
    /// them, so an offer that sends would make a viewer a source of the camera's stream, or put a
    /// microphone on its speaker; <see cref="WebRtcOfferDirection"/> has why. The codecs and
    /// addresses in it are a negotiation between the browser and the sidecar, and are left to them.
    /// The check comes last, after the camera and its transport, so a refusal for those still
    /// answers as it would for any offer.
    /// </para>
    /// <para>
    /// <b>An account may have only <see cref="WebRtcOfferLimiter.PermitLimit"/> offers forwarded in a
    /// <see cref="WebRtcOfferLimiter.Window"/></b>, and one more is answered 429 without the sidecar being
    /// asked. An offer refused for any other reason here costs the sidecar nothing and is not counted.
    /// </para>
    /// </remarks>
    [HttpPost]
    [Route("{uuid:guid}/webrtc")]

    // The body is read whole, copied as text and parsed again by the sidecar, so without a cap a few
    // requests of Kestrel's thirty-odd megabytes are hundreds of megabytes on the board. Browsers send
    // four to seven kilobytes, more with every network address the machine has; this leaves room for
    // several hundred of those.
    [RequestSizeLimit(64 * 1024)]
    public async Task<Results<Ok<WebRtcDescription>, BadRequestProblem, ForbiddenProblem, NotFoundProblem,
        ConflictProblem, OfferNotAnswered>> WebRtc(
        Guid uuid,
        [FromBody] WebRtcDescription offer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);

        long? userId = UserId();
        if (userId is null)
        {
            return this.NoAccount();
        }

        if (string.IsNullOrWhiteSpace(offer.Sdp))
        {
            return this.BadRequestProblem("An offer with no session description cannot be answered.");
        }

        Camera? camera = await _access
                               .FindAsync(uuid, CallerResolver.For(userId.Value, User), Capability.ViewCamera, cancellationToken)
                               .ConfigureAwait(false);

        // The same answer for absent and forbidden, following Frame above and PrinterAccessService:
        // a UUID that answers differently is a way to learn which ones exist.
        if (camera is null)
        {
            return this.NotFoundProblem("No such camera.");
        }

        if (await _liveView.HowToWatchAsync(camera.Uuid, cancellationToken).ConfigureAwait(false) !=
            LiveTransport.Webrtc)
        {
            return this.ConflictProblem("This camera cannot be watched over WebRTC.");
        }

        if (!WebRtcOfferDirection.OnlyReceives(offer.Sdp))
        {
            return this.BadRequestProblem("An offer to watch a camera may only receive.");
        }

        if (!_offerLimiter.TryAcquire(userId.Value))
        {
            return (OfferNotAnswered)this.TooManyRequestsProblem("This account has asked for live view too often. Wait a minute and try again.");
        }

        WebRtcOffer answer = await _streamServer.OfferAsync(camera.Uuid, offer.Sdp, cancellationToken)
                                                .ConfigureAwait(false);

        // Still possible despite the codec check above: the probe answers for the camera, and this
        // refusal is per-session - a browser whose offer carries none of the codecs the camera
        // produces (H.265 in Firefox) is refused here, visibly, after one press.
        if (answer.Outcome == WebRtcOfferOutcome.CodecUnsupported)
        {
            return this.ConflictProblem("This camera cannot be watched over WebRTC.");
        }

        if (answer.Outcome != WebRtcOfferOutcome.Answered || answer.Sdp is null)
        {
            return (OfferNotAnswered)this.BadGatewayProblem("The stream server did not answer the offer.");
        }

        return TypedResults.Ok(new WebRtcDescription("answer", answer.Sdp));
    }

    private long? UserId()
    {
        return long.TryParse(_userManager.GetUserId(User), CultureInfo.InvariantCulture, out long id) ? id : null;
    }
}
