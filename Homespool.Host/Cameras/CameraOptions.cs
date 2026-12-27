using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;

namespace Homespool.Host.Cameras;

/// <summary>
/// How often a camera is asked for a frame, how long a frame stays usable, and what is refused,
/// bound from the <c>Cameras</c> configuration section.
/// </summary>
public class CameraOptions
{
    public const string SectionName = "Cameras";

    /// <summary>
    /// Base address of the go2rtc sidecar. Default <c>http://go2rtc:1984</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The service name on the Compose network, not a published port: 1984 is not published, so the
    /// API is reachable from inside the stack and from nowhere else. Homespool is the only thing
    /// that configures it.
    /// </para>
    /// <para>
    /// <b>That is the outer wall and never the only one.</b> The API carries a credential of its own
    /// — see <see cref="IsAuthenticated"/>, which is why an absent one stops cameras rather than
    /// merely omitting a header — and the sidecar is configured to apply it to requests reaching it
    /// from inside its own container too. Both matter because the sidecar fetches camera sources
    /// itself and follows redirects, so an address it is given can send it back to this API; an
    /// unpublished port is no answer to a request that originates in there.
    /// </para>
    /// </remarks>
    public string StreamServerBaseUrl { get; set; } = "http://go2rtc:1984";

    /// <summary>
    /// Port the sidecar's RTSP side listens on, on the host <see cref="StreamServerBaseUrl"/> names.
    /// Default 8554, go2rtc's own.
    /// </summary>
    /// <remarks>
    /// <b>Not in <c>.env</c> or <c>compose.yaml</c>, and nothing in a deployment should set it</b>:
    /// Homespool owns the sidecar's configuration, so the port never moves there. It is bindable so
    /// that a stand-in sidecar can listen on a port of its own - every test host on one machine
    /// shares the one loopback address, and a fixed port would let only one of them run at a time.
    /// </remarks>
    [Range(1, 65_535)]
    public int StreamServerRtspPort { get; set; } = 8554;

    /// <summary>
    /// Where <b>this</b> container reads udev's stable names for attached cameras. Default
    /// <c>/hostdev/v4l/by-id</c>: the host's <c>/dev</c> bind-mounted read-only beside our own, not
    /// over it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The host's <c>/dev</c> root, at a path of our own, and both halves of that are
    /// load-bearing (2026-08-29).</b> The root, because <c>udev</c> removes and recreates
    /// <c>/dev/v4l/by-id</c> whenever the device set changes while a bind mount pins the inode it
    /// found at container start - so mounting that subdirectory left this service reading a stale,
    /// orphaned, empty directory after any USB change, with no error and a blank camera picker. A
    /// filesystem root cannot be unlinked, so lookups beneath it always resolve live. At a path of
    /// our own, because mounting over <c>/dev</c> would replace the private one Docker builds for
    /// this container, taking <c>/dev/shm</c> and <c>/dev/pts</c> with it.
    /// </para>
    /// <para>
    /// <b>Not in <c>.env</c> or <c>compose.yaml</c>, and nothing in a deployment should set it</b>:
    /// the mount is part of the stack, so the path never moves there. It is bindable so that a test
    /// host can stand in a directory of symlinks of its own - the only way anything but a machine
    /// with a camera plugged in reaches the attached-camera path. It is only ever read here; the
    /// source strings the sidecar is given name its own view of the directory, which this does not
    /// change.
    /// </para>
    /// </remarks>
    [Required]
    public string LocalDeviceDirectory { get; set; } = "/hostdev/v4l/by-id";

    /// <summary>
    /// Where the record of a stream-server restart still owed is kept: relative to the content root
    /// unless rooted. Default <c>data/stream-server-restart-owed</c>, on the data volume.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A file, so that it outlives this process.</b> It exists while a WebRTC configuration has been
    /// written to the sidecar and no restart since has been confirmed. The sidecar's file then matches
    /// what was written while the running sidecar still holds what it held before, and nothing the
    /// API offers tells the two apart - so without this record, a Homespool restart in between would
    /// find the file agreeing and never restart the sidecar. See <see cref="WebRtcSidecarWriter"/>.
    /// </para>
    /// <para>
    /// <b>Not in <c>.env</c> or <c>compose.yaml</c>, and nothing in a deployment should set it</b>: it
    /// is bindable so that a test host can put it in a scratch directory.
    /// </para>
    /// </remarks>
    [Required]
    public string RestartOwedMarker { get; set; } = "data/stream-server-restart-owed";

    /// <summary>
    /// Username for the stream server's API, or empty for none. Default empty.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Required, not optional</b> — see <see cref="IsAuthenticated"/> for what changes without it,
    /// and why that reverses the earlier reading of this setting.
    /// </para>
    /// <para>
    /// <b>Not the access control, all the same.</b> go2rtc's authentication is a single credential
    /// for its whole API - it has no notion of which streams a caller may see - so it cannot express
    /// "this account may view the printer camera and not the workshop one". That remains
    /// <c>CameraAccessService</c>'s job, and every viewing path is still proxied by Homespool.
    /// </para>
    /// <para>
    /// <b>Passed to the sidecar in a file of its own, never written into <c>go2rtc.yaml</c></b>
    /// (<c>compose.yaml</c>). That matters twice: that file is rewritten by the stream registration
    /// path, so a credential living there would have to survive every merge; and writing it there in
    /// the first place would require authenticating to a server that is not yet configured.
    /// </para>
    /// </remarks>
    public string ApiUsername { get; set; } = string.Empty;

    /// <summary>
    /// Password for the stream server's API. Both halves must be set for cameras to work at all.
    /// </summary>
    public string ApiPassword { get; set; } = string.Empty;

    /// <summary>
    /// Whether the sidecar has a credential, and therefore whether cameras work at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Decided by configuration alone, never by asking the sidecar</b> — the same rule as
    /// <see cref="Mail.SmtpOptions.IsConfigured"/>, and for the same reason: a service being
    /// briefly unreachable must not quietly change what this deployment permits.
    /// </para>
    /// <para>
    /// <b>Both halves or neither.</b> A username with an empty password turns the sidecar's
    /// authentication <i>on</i> and refuses everything, Homespool included - the sidecar's image is
    /// patched to make it so, since go2rtc itself lets in anyone who sends that username and an
    /// empty password. So half a credential is worse than none, and this predicate is the one place
    /// that judgement is made.
    /// </para>
    /// <para>
    /// <b>Why an absent credential now stops cameras rather than merely omitting a header</b>
    /// (2026-08-17). It used to be defence in depth: the sidecar's port is not published, so an empty
    /// pair was the arrangement every deployment already had. That reasoning covered the outside and
    /// missed the inside. go2rtc's API takes an ad-hoc source in <c>src</c> and supports <c>exec:</c>,
    /// so a camera source naming the sidecar's own API is a way for a team member to run a command
    /// inside a container that mounts <c>/dev</c> and can reach the printer listener directly. Its
    /// own credential is what refuses that self-fetch — so with no credential there is nothing between
    /// the two, and the safe answer is to decline to use the sidecar at all rather than to use it
    /// unauthenticated. <see cref="CameraSourcePolicy"/> is the other half of that argument.
    /// </para>
    /// </remarks>
    public bool IsAuthenticated => !string.IsNullOrEmpty(ApiUsername) && !string.IsNullOrEmpty(ApiPassword);

    /// <summary>
    /// Whether this credential can reach the sidecar unchanged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The two halves travel by different roads and the roads disagree.</b> Compose writes the
    /// password into both containers as a file, which this process reads whole and unaltered, and
    /// gives this process the username as it stands in <c>.env</c>. The sidecar is given both pasted
    /// as text into a YAML block scalar in its configuration, and reads the password back from a file
    /// of its own. A block scalar takes quotes, backslashes, <c>#</c> and <c>: </c> as written; what
    /// it cannot take, measured against the sidecar:
    /// </para>
    /// <list type="bullet">
    /// <item>A line break or another control character but a tab, LS, PS, U+FFFE or U+FFFF. The
    /// sidecar skips the whole file and starts no API, so cameras do not work at all.</item>
    /// <item>White space at the start of either half, which is taken for indentation, or at the end
    /// of the password, which the sidecar trims. Every request then answers 401.</item>
    /// <item>A <c>${</c> in the username, which the sidecar resolves as its own placeholder after
    /// compose has pasted it in, and a colon, which HTTP Basic authentication splits the pair at.
    /// Every request answers 401 here too.</item>
    /// </list>
    /// <para>
    /// <b>Why it is checked rather than documented alone.</b> Each of these fails silently: both
    /// halves look configured, this deployment believes it has a credential, and cameras stop working
    /// with nothing saying why. Base64 output holds none of them, which is why <c>openssl rand -base64
    /// 24</c> is what the documentation recommends - but a hand-edited <c>.env</c> never passes
    /// through the wizard that would have said so.
    /// </para>
    /// <para>
    /// This is a judgement about configuration, not a refusal: a credential that cannot survive the
    /// trip leaves cameras as broken as no credential would, so refusing here would add nothing that
    /// the sidecar does not already do. What it buys is the diagnosis.
    /// </para>
    /// </remarks>
    public bool CredentialSurvivesTransport =>
        !ApiUsername.Any(BreaksTheCredentialFile) &&
        !ApiPassword.Any(BreaksTheCredentialFile) &&
        ApiUsername.TrimStart() == ApiUsername &&
        !ApiUsername.Contains(':', StringComparison.Ordinal) &&
        !ApiUsername.Contains("${", StringComparison.Ordinal) &&
        ApiPassword.Trim() == ApiPassword;

    /// <summary>
    /// Shortest gap between two fetches of the same camera, in seconds. Default 2.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A page asking for a frame is what triggers the next fetch, so without a floor a browser
    /// polling every second would drive the camera as fast as it can answer. Measured on a Pi 4:
    /// a USB camera served through go2rtc answers in about 0.55 s and an H.264 RTSP camera in
    /// 2.0-3.5 s, each costing CPU on a board that is also running the application.
    /// </para>
    /// <para>
    /// Two seconds is chosen to sit just under the slower of those, so an RTSP camera is limited by
    /// its own acquisition time rather than by this, and a fast camera is stopped from spending the
    /// board on frames nobody asked to be that fresh.
    /// </para>
    /// </remarks>
    [Range(0, 3_600)]
    public int RefreshFloorSeconds { get; set; } = 2;

    /// <summary>
    /// How old a frame may be and still be served, in seconds. Default 60.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Past this a frame is discarded rather than labelled.</b> Frames are only fetched while
    /// someone is looking, so a camera nobody has opened for a day would otherwise hold yesterday's
    /// image and hand it over instantly and confidently on the next request — and a day-old
    /// photograph of a clear print bed looks exactly like a current one (Henrik, 2026-08-08).
    /// </para>
    /// <para>
    /// An age caption is not protection: people look at the picture. So the cache answers "nothing
    /// current" and the page shows that it is capturing, which is honest about the one thing that
    /// matters — whether what you are seeing is now.
    /// </para>
    /// <para>
    /// The default is comfortably longer than any measured acquisition and far shorter than
    /// anything that could mislead.
    /// </para>
    /// </remarks>
    [Range(1, 86_400)]
    public int MaxAgeSeconds { get; set; } = 60;

    /// <summary>
    /// How long to wait for a camera to answer, in seconds. Default 15.
    /// </summary>
    /// <remarks>
    /// Generous against the measured worst case — a cold RTSP grab took 4.6 s, because an H.264
    /// client cannot decode anything until the next keyframe and this camera's GOP is about 2.25 s.
    /// Bounded all the same: a camera that stops answering must not hold a connection open
    /// indefinitely.
    /// </remarks>
    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Largest response accepted from a camera, in bytes. Default 4 MiB.
    /// </summary>
    /// <remarks>
    /// The same argument as <c>PrusaConnect:MaxIncomingMessageBytes</c>: an unbounded read from
    /// something we do not control is a memory hazard, whatever it claims its length is. Measured
    /// frames are 40-190 KB, so this is roughly twenty times the largest seen — generous enough
    /// that a higher-resolution camera is not silently broken by it.
    /// </remarks>
    [Range(1_024, 1_073_741_824)]
    public long MaxFrameBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>
    /// How many live MJPEG streams one account may have open at once. Default 5.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Each open stream costs the board for as long as it stays open, and opening one costs the
    /// caller nothing.</b> A relayed stream holds a connection to the sidecar for as long as it is
    /// open, and a buffer that can grow to 8 MiB while it waits for the first frame
    /// (<see cref="MjpegFirstPartBuffer"/>). A tab left open, or a script looping on the URL, would
    /// otherwise hold as many as it liked.
    /// </para>
    /// <para>
    /// <b>Per account rather than for the whole deployment</b>, because the account is what a runaway
    /// belongs to: one ceiling for everybody would let a single account close live view for the rest.
    /// Five is several cameras across a couple of tabs, which is more than one person watches.
    /// </para>
    /// <para>
    /// <b>Only the MJPEG relay counts.</b> WebRTC media goes from the sidecar to the browser directly
    /// and never passes through this process, so what is open cannot be counted here. How often one may
    /// be asked for is bounded instead, by <see cref="WebRtcOfferLimiter"/>.
    /// </para>
    /// </remarks>
    [Range(1, 100)]
    public int MaxMjpegStreamsPerUser { get; set; } = 5;

    /// <summary>
    /// Whether to refuse camera sources pointing at loopback or link-local addresses. Default
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Homespool does not fetch a camera source itself - the sidecar does - but it decides what the
    /// sidecar is asked to reach, which is the same authority wearing a different hat. Without this,
    /// a camera address could name the application's own unpublished port, the container beside it,
    /// a router's admin page or a cloud metadata endpoint. Setting a camera needs
    /// <c>ManagePrinter</c>, so the actor is an authenticated team member rather than a stranger;
    /// the realistic case is a team member probing a network they cannot otherwise touch.
    /// </para>
    /// <para>
    /// Loopback and link-local are refused because nothing a real camera serves lives there, so the
    /// restriction costs nothing. Everything else is allowed deliberately: a private-range allowlist
    /// would be the right answer for a hosted service and the wrong one here, where reaching a LAN
    /// camera is the entire point.
    /// </para>
    /// <para>
    /// <b>Not offered on the settings page, and that follows from the paragraph above</b> (Henrik) -
    /// kept here so it is not proposed again. If the restriction costs nothing, being able to switch
    /// it off buys nothing, while turning an administrator's account into a way to reach the
    /// addresses this paragraph lists. A deployment is assumed to be internet-facing, so that is a
    /// real widening for no gain. It was never settable in <c>.env</c> either, so a control would
    /// have invented a surface rather than rehoused one. Still bindable for anyone editing the
    /// settings file, which is the escape hatch a developer occasionally wants.
    /// </para>
    /// <para>
    /// <b>Known and only narrowed: DNS rebinding.</b> This is checked when a camera is saved and the
    /// sidecar connects later, so a name that resolves past the check and then elsewhere defeats it.
    /// Closing that means pinning the resolved address for the life of the stream, and that
    /// connection is not ours to make - it is a limit of the check, not an oversight in it. What the
    /// check does do is refuse a name it cannot resolve at the save, so the lookup cannot be skipped
    /// by failing it, and ask again about every stored source at start-up, so a name that has since
    /// moved inside the deployment stops being handed over at the next start rather than never.
    /// </para>
    /// </remarks>
    public bool RefuseLoopbackAndLinkLocal { get; set; } = true;

    /// <summary>
    /// The address a browser should send WebRTC media to, or empty to work it out. Default empty.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the setting that decides whether live view works at all, and it fails silently
    /// when it is wrong.</b> WebRTC media travels from the sidecar to the browser directly, so the
    /// browser has to be told an address it can actually reach. Told a wrong one, it negotiates
    /// successfully, reports no error and delivers nothing — a black rectangle with no explanation.
    /// Left to itself the sidecar advertises its own container address, which is exactly that case,
    /// so something must name a better one.
    /// </para>
    /// <para>
    /// <b>Empty means derive, and derived is the ordinary case.</b>
    /// <see cref="WebRtcConfigurer"/> resolves <c>PrusaConnect:PrinterHost</c> and writes the answer
    /// to the sidecar at startup. That indirection is not laziness: inside a container every
    /// interface this process can see belongs to the container network, so resolving a configured
    /// name is the only route to the machine's real address from in here — the same reasoning
    /// <see cref="Certificates.PrinterCertificateNames"/> records for the printer certificate.
    /// Deriving it each time also means a moved DHCP lease repairs itself, where a stored address
    /// would not.
    /// </para>
    /// <para>
    /// <b>Set it when the derivation cannot be right</b> — a forwarded port, a tunnel, a VPN — where
    /// the address a browser must use is not one this machine holds. Host and port, no scheme.
    /// </para>
    /// </remarks>
    public string WebRtcCandidate { get; set; } = string.Empty;

    /// <summary>
    /// Port the sidecar's media port is published on. Default 8555.
    /// </summary>
    /// <remarks>
    /// The host side of the mapping rather than the container side, because it is the number a
    /// browser connects to and therefore the one that belongs in a candidate. Unused when
    /// <see cref="WebRtcCandidate"/> names a port of its own.
    /// </remarks>
    public int WebRtcPort { get; set; } = 8555;

    /// <summary>
    /// Whether the stream server may contact a public STUN server to discover this deployment's own
    /// public address. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Off is the decision, not the absence of one.</b> Left to itself go2rtc contacts a
    /// third-party STUN server unprompted and puts the resulting public address into every WebRTC
    /// offer it makes. For a project whose premise is that nothing about what you print leaves your
    /// network, reaching out to somebody else's server should be something a person chose.
    /// </para>
    /// <para>
    /// <b>What turning it on buys is watching from outside your own network</b> without naming a
    /// forwarded address by hand. LAN viewing does not need it and is unaffected either way, which is
    /// why the default costs nothing.
    /// </para>
    /// <para>
    /// <b>It was a database column until 2026-08-29</b>, because the choice has to be explained before
    /// it is made and a file cannot ask a question. The settings page can, so the column and the table
    /// holding it are gone and this is an ordinary option like the rest.
    /// </para>
    /// </remarks>
    public bool WebRtcStunEnabled { get; set; }

    /// <summary>
    /// The STUN server contacted when an administrator turns that on. Default Google's public one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nothing contacts this unless somebody switched it on</b>, in the live-view settings, having
    /// been told what it does. Off is the default and the decision:
    /// <see cref="WebRtcStunEnabled"/> has the argument.
    /// </para>
    /// <para>
    /// <b>One address rather than a list</b>, and that is a real constraint accepted for a real
    /// reason: whether the sidecar is already configured is decided by looking for this exact string
    /// in its configuration document, which stays honest with one value and would need a parser with
    /// several. A deployment that wants a different provider — or its own <c>coturn</c> — sets this;
    /// a deployment that wants two is asking for redundancy in the one feature that is optional by
    /// design.
    /// </para>
    /// <para>
    /// The default is go2rtc's own, so switching this on changes who is contacted only if somebody
    /// deliberately changed it here.
    /// </para>
    /// </remarks>
    public string WebRtcStunServer { get; set; } = "stun:stun.l.google.com:19302";

    /// <summary>
    /// Whether the sidecar's YAML reader refuses a character, or reads it as the end of a line.
    /// </summary>
    private static bool BreaksTheCredentialFile(char character)
    {
        return (char.IsControl(character) && character != '\t') ||
               character is '\u2028' or '\u2029' or '\uFFFE' or '\uFFFF';
    }
}
