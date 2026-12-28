using System;
using System.ComponentModel.DataAnnotations;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// Printer-protocol tuning, bound from the <c>PrusaConnect</c> configuration section.
/// </summary>
public class PrusaConnectOptions
{
    public const string SectionName = "PrusaConnect";

    /// <summary>
    /// The longest <see cref="PrinterHost"/> a printer can hold: 20 characters.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Firmware truncates silently, and the truncated name is what it connects to.</b> Buddy stores the
    /// Connect hostname in a fixed field of <c>connect_host_size</c> = 20 characters
    /// (<c>src/persistent_stores/store_instances/config_store/constants.hpp</c>), and the store's
    /// <c>set</c> is a <c>strlcpy</c> into it. The ini handler length-checks <c>token</c> and
    /// <c>proxy_hostname</c> against their fields and refuses; <c>hostname</c> alone goes through
    /// <c>compress_host</c> into a 36-byte runtime buffer instead, passes, and is cut to 20 on its way
    /// into the store. The ini loads "OK" and the printer connects to a name that does not exist — a
    /// 21-character name lost its last letter on both printers of one deployment. Read at
    /// <c>v6.8.1</c>.
    /// </para>
    /// <para>
    /// The sibling limit is <see cref="PrusaConnectConstants.PrinterTokenLength"/>, for the same
    /// reason — a different firmware buffer that happens to be the same size, not this one.
    /// Nothing here shortens a name to fit: a truncated name is exactly the failure, so a long one is
    /// refused where a person can still choose another — at startup, in the wizard, and at the
    /// bundle.
    /// </para>
    /// </remarks>
    public const int PrinterHostMaxLength = 20;

    /// <summary>
    /// How long a temporary registration code stays valid, in minutes. Default 30.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A printer that posts to <c>/p/register</c> gets a code, which a user then claims. An expired
    /// code is not renewed, and firmware does not ask for another on its own: it goes on polling the
    /// one it has until somebody restarts registration at the printer, which is a fresh POST and a
    /// fresh code. So this is how long a person has between starting registration and typing the
    /// code, and not a value to set carelessly short.
    /// </para>
    /// <para>
    /// <b>Prusa's own servers use 24 hours</b> - the captured <c>Expires</c> header is exactly one
    /// day after the response. 30 minutes is a deliberate divergence: a claim code is a credential
    /// for adopting a printer, and on a self-hosted deployment a shorter window is the safer
    /// default. It is also half the exposure the code's own entropy is sized against
    /// (<see cref="CodeGenerator"/>), since the window is what bounds an online guessing attempt.
    /// Claiming is something done while standing at the printer, so 30 minutes is generous for the
    /// real workflow; raise it if setup regularly spans longer than a sitting.
    /// </para>
    /// </remarks>
    [Range(1, 10_080)]
    public int RegistrationCodeLifetimeMinutes { get; set; } = 30;

    /// <summary>
    /// How many bytes a printer may accumulate without completing a JSON message before the
    /// connection is closed. Default 1 MiB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Without a limit the receive buffer has no ceiling.</b> The read loop keeps a partial
    /// document and waits for the rest, which is correct - real messages arrive across many frames -
    /// but nothing ever declares a document absurd. A client that opens a value and never closes it
    /// grows that buffer until the process dies, taking every other printer and the web UI with it.
    /// <c>PipeReader.Create</c> over a stream is a <c>StreamPipeReader</c>, so there is no
    /// <c>PauseWriterThreshold</c> to fall back on.
    /// </para>
    /// <para>
    /// <b>It takes a valid fingerprint and token to reach this code</b>, so this is not a drive-by.
    /// It is a blast-radius limit: one leaked printer credential should not be able to stop the
    /// server for everyone - a compromised credential is a thing that happens.
    /// </para>
    /// <para>
    /// <b>1 MiB is roughly eleven times the largest message ever measured</b> - 92 831 bytes, a
    /// <c>FILE_INFO</c> carrying an 89 KB base64 preview and 21 KB of <c>objects_info</c>
    /// measured on the wire. That figure is a <em>sample, not a ceiling</em>, which is
    /// why the headroom is generous and why this is configurable at all: the preview is the thumbnail
    /// embedded in the gcode and its size is a slicer setting, while <c>SEND_FILE_INFO</c> on a
    /// directory enumerates it, so that response grows with the number of files on the drive. Neither
    /// is bounded by the protocol, and both are things a user may legitimately make larger.
    /// </para>
    /// <para>
    /// <b>Not offered on the settings page, and the paragraph below is why</b> (Henrik): the failure
    /// it produces when set wrong is a dropped connection that reads as bad wifi, so a wrong value
    /// is not merely wrong but misattributed - and the whole point of the default is that it is
    /// already clear of anything measured. It stays bindable in the settings file for the case this
    /// exists for, which is a preview or a drive listing outgrowing the headroom.
    /// </para>
    /// <para>
    /// <b>Set it well clear of real traffic.</b> Anything near the measured maximum breaks working
    /// printers, and the symptom - a dropped connection - looks exactly like bad wifi. That is why
    /// tripping it logs the printer and the byte count at warning level rather than closing quietly.
    /// </para>
    /// </remarks>
    [Range(1_024, 1_073_741_824)]
    public long MaxIncomingMessageBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// How many messages a second one printer's socket may carry, sustained. Default 5. Past it, and
    /// past <see cref="MessageBurst"/>, the server reads that socket more slowly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This protects the other printers.</b> Every printer's telemetry and events share one bounded
    /// queue into the database, which drops its oldest entry when full, so one connection sending as
    /// fast as it can would otherwise crowd out every other printer's messages. Any account that can
    /// add a printer holds a token that can do it. See <see cref="MessageBudget"/> for why a printer
    /// over its budget is slowed first, and <see cref="MessageFloodTimeoutSeconds"/> for when it is
    /// cut off.
    /// </para>
    /// <para>
    /// <b>Five a second with a burst of sixty is sized from a real printer at its busiest</b>: a
    /// Core One repeating an attention dialog sent a <c>STATE_CHANGED</c> and a telemetry message
    /// every half second or so - 11 messages in one second, 52 in ten, 107 in a minute. Replayed
    /// against this budget that stream is never slowed, and would not be until it ran four and a
    /// half times as fast. Three a second with a burst of thirty is right at its edge. An ordinary
    /// printer sends one message every two seconds.
    /// </para>
    /// <para>
    /// Not offered on the settings page, for the reason <see cref="MaxIncomingMessageBytes"/> is not:
    /// set too low it breaks working printers, and what it looks like - a printer whose state lags -
    /// does not point here. The warning a printer over budget produces is what does.
    /// </para>
    /// <para>
    /// The ceiling is high enough to take the budget out of play, which is what a comparison against
    /// no budget needs: a blasting fake on loopback sends well over ten thousand messages a second.
    /// </para>
    /// </remarks>
    [Range(1, 1_000_000)]
    public int MessagesPerSecond { get; set; } = 5;

    /// <summary>
    /// How many messages one printer's socket may send back to back before
    /// <see cref="MessagesPerSecond"/> applies. Default 60.
    /// </summary>
    [Range(1, 1_000_000)]
    public int MessageBurst { get; set; } = 60;

    /// <summary>
    /// How many seconds a printer's socket may stay over its message budget before the connection is
    /// closed, the first time. Default 120. <b>0 disables the close</b>, leaving only the per-message
    /// wait.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The wait alone is not enough.</b> A socket held open over budget for ever pins the printer's
    /// last state — an un-removable <c>Printing</c> — and, once its sender has died, leaves the server
    /// draining a buffered backlog at the budget rate for hours. Closing discards that backlog and
    /// frees the printer to be removed. The time runs until the sender has been quiet for long enough
    /// to refill the whole <see cref="MessageBurst"/>, twelve seconds at the defaults. The busiest
    /// real printer measured stays under half the timeout even replayed at ten times its speed.
    /// </para>
    /// <para>
    /// Each close doubles that printer's next timeout, up to an hour; see
    /// <see cref="PrinterFloodTimeouts"/>. Not on the settings page, for the reason
    /// <see cref="MessagesPerSecond"/> is not.
    /// </para>
    /// </remarks>
    [Range(0, 86_400)]
    public int MessageFloodTimeoutSeconds { get; set; } = 120;

    /// <summary><see cref="MessageFloodTimeoutSeconds"/> as a <see cref="TimeSpan"/>; <see cref="TimeSpan.Zero"/> disables the close.</summary>
    public TimeSpan MessageFloodTimeout => TimeSpan.FromSeconds(MessageFloodTimeoutSeconds);

    /// <summary><see cref="RegistrationCodeLifetimeMinutes"/> as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan RegistrationCodeLifetime => TimeSpan.FromMinutes(RegistrationCodeLifetimeMinutes);

    /// <summary>
    /// The hostname a <b>printer</b> should be pointed at to reach this server — the <c>hostname</c>
    /// value in the <c>[service::connect]</c> section of a USB-key <c>prusa_printer_settings.ini</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Empty by default: there is no way to infer a self-hosted server's externally-reachable name from
    /// inside the process (it sits behind whatever DNS, reverse proxy or LAN address the operator
    /// chose). The provisioning UI cannot produce a usable snippet until this is set, and says so.
    /// This is the server's own address, deliberately separate from any Prusa host.
    /// </para>
    /// <para>
    /// <b>Printer-facing only, and named so since 2026-07-29.</b> It was <c>PublicHost</c>, which read
    /// as "the address of this deployment" and is not what it is: every consumer is the printer's ini
    /// (<see cref="ConnectIni"/> and the page that renders it). Nothing user-facing reads it —
    /// absolute URLs in mail come from <c>Url.Page(..., protocol: Request.Scheme)</c>, i.e. from the
    /// incoming request, so the user-facing address is never configured at all. The rename matters
    /// because the printer address is about to stop being the same thing as the user address: they get
    /// separate listeners and separate certificates.
    /// </para>
    /// </remarks>
    public string PrinterHost { get; set; } = string.Empty;

    /// <summary>
    /// The port a <b>printer</b> is told to use — the <c>port</c> line in a provisioning snippet's
    /// <c>[service::connect]</c> section.
    /// </summary>
    /// <remarks>
    /// Prusa's firmware defaults <c>connect_port</c> to 443, and this deployment deliberately does
    /// not: 443 belongs to the people-facing proxy, and the two audiences are kept on separate ports
    /// with separate certificates. This is the host side of the printer port mapping — what a printer
    /// connects to from outside — not <see cref="Listeners.ListenerOptions.PrinterPort"/>, which is the
    /// plaintext port nginx forwards to inside the deployment. The two happen to share a number in
    /// <c>compose.yaml</c>; nothing requires them to.
    /// </remarks>
    public int PrinterPort { get; set; } = 15443;

    /// <summary>
    /// The port a printer on the pre-websocket transport fetches an encrypted download from - the
    /// <c>port</c> kwarg of <c>START_ENCRYPTED_DOWNLOAD</c>, and the host side of the mapping onto
    /// <see cref="Listeners.ListenerOptions.TransferPort"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Sent explicitly, always.</b> Firmware resolves the fetch address from the printer's own
    /// enrolled config, and rewrites 443-with-TLS to 80 (<c>host_and_port</c>, planner.cpp:176-189
    /// at v6.2.6). A deployment whose printers are told 443 - the default - would therefore aim a
    /// plain GET at whatever answers on 80. Naming the port in the command is the only way to say
    /// where the transfer listener actually is. The <b>host</b> is not ours to name: it is always the
    /// server the printer is enrolled against.
    /// </para>
    /// <para>
    /// Plain HTTP, and published directly - the body is ciphertext by construction and the proxy
    /// has no business in front of it. Not <see cref="PrinterPort"/>: that one is TLS-terminated
    /// in the shipped stack, and a plain GET at a TLS door fails.
    /// </para>
    /// </remarks>
    public int TransferPort { get; set; } = 15080;

    /// <summary>
    /// The port a printer that cannot load a custom certificate is told to use, written into a legacy
    /// provisioning bundle's <c>[service::connect]</c> section instead of <see cref="PrinterPort"/>.
    /// Null — the default — means this deployment offers no such bundle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host side of the mapping onto <see cref="Listeners.ListenerOptions.LegacyPrinterPort"/>,
    /// exactly as <see cref="PrinterPort"/> is for the TLS listener, and set from the same one variable in
    /// <c>compose.yaml</c> so a deployment cannot open a listener nobody is told about or advertise a
    /// port nothing serves.
    /// </para>
    /// <para>
    /// <b>A bundle naming this port also writes <c>tls = False</c> and <c>custom_cert = 0</c>, and
    /// carries no <c>connect.der</c></b> — there is nothing for the printer to verify, which is the
    /// whole point of it. Whether a given printer is offered one is a decision made per printer
    /// on the bundle page, where somebody is present to be warned; this setting only says whether the
    /// deployment has such a listener at all.
    /// </para>
    /// </remarks>
    public int? LegacyPrinterPort { get; set; }

    /// <summary>
    /// Whether printers reach this server over TLS. On by default, as the firmware is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One setting, both ends.</b> It is the <c>tls</c> key written into a printer's ini
    /// (<see cref="ConnectIni"/>) <i>and</i> whether a leaf is minted for nginx to present
    /// (<c>PrinterCertificateStartup.EnsurePrinterCertificate</c>), so the two cannot disagree about whether the
    /// printer path is encrypted.
    /// </para>
    /// <para>
    /// <b>It does not decide what this process binds.</b> <c>Listeners/Registration.cs</c> listens on
    /// <c>Listeners:PrinterPort</c> as plain HTTP unconditionally, with no branch on this flag: nginx
    /// terminates the printer's TLS in front of it, because the record size the firmware needs is not
    /// something <c>SslStream</c> can be made to emit. What this switches is therefore what sits in
    /// front of that port — the proxy with a certificate, or nothing — which is
    /// <c>compose.yaml</c>'s business rather than this process's.
    /// </para>
    /// <para>
    /// <b>Turning it off is a testing tool, not a deployment option.</b> The printer's token then
    /// crosses the network in clear in both directions: the one on the USB stick and the one issued at
    /// claim. That is precisely what reading the protocol on the wire requires — a capture of the TLS
    /// listener is ciphertext — and precisely what a household network does not want. Startup says so
    /// every time, and no certificate is issued while it is off.
    /// </para>
    /// <para>
    /// It still says nothing about whether the web UI is served over TLS: that is
    /// <c>Listeners:UserHttpsPort</c>, or the proxy in front of <c>Listeners:UserPort</c>.
    /// </para>
    /// </remarks>
    public bool PrinterTls { get; set; } = true;

    /// <summary>True once <see cref="PrinterHost"/> has been set, i.e. a provisioning snippet can be produced.</summary>
    public bool IsPrinterAddressConfigured => !string.IsNullOrWhiteSpace(PrinterHost);

    /// <summary>
    /// How long <see cref="PrinterConnectionActor"/> waits for a printer's reply (a
    /// <c>Finished</c>/<c>Rejected</c>/<c>StateChanged</c> event echoing the command's id) before
    /// giving up. Default 30 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Reply latency is bimodal, and the second mode is the one to size for.</b> An idle printer
    /// answers in about a second; one that is mid-transfer or holding a print-preview dialog takes
    /// around ten. Measured on a Core One at 6.8.1: 1.0 s and 2.3 s idle against 10.0 s and 10.6 s
    /// busy. A ten-second limit therefore sits directly on top of the busy mode and expires on
    /// commands the printer has already accepted and acted on.
    /// </para>
    /// <para>
    /// <b>This bounds a printer that has gone quiet, not one that is thinking.</b> Being generous
    /// costs a stalled command slot on a machine that is genuinely unreachable, which the connection
    /// teardown resolves anyway; being tight costs a command that worked being treated as one that
    /// did not - and the caller cannot tell those apart from a timeout alone.
    /// </para>
    /// </remarks>
    [Range(0.1, 600)]
    public double CommandResponseTimeoutSeconds { get; set; } = 30;

    /// <summary><see cref="CommandResponseTimeoutSeconds"/> as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan CommandResponseTimeout => TimeSpan.FromSeconds(CommandResponseTimeoutSeconds);

    /// <summary>
    /// How long after a print's objects are first seen Homespool waits before asking the printer for
    /// their names and outlines. Default 10 seconds.
    /// </summary>
    /// <remarks>
    /// The objects are reported the moment the file opens, which is exactly when the queue may be
    /// asking the printer which job it started. The plate's answer is large and holds the printer's one
    /// command slot for over a second, so it waits for that to be over rather than have the queue's
    /// question refused and asked again on its next pass.
    /// </remarks>
    [Range(0, 600)]
    public double PlateReadDelaySeconds { get; set; } = 10;

    /// <summary><see cref="PlateReadDelaySeconds"/> as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan PlateReadDelay => TimeSpan.FromSeconds(PlateReadDelaySeconds);

    /// <summary>
    /// The longest a file offered to a printer stays fetchable, in minutes, however much the
    /// printer is still using it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A ceiling on one transfer's whole duration, measured between requests.</b> A request in
    /// progress is never cut, but a printer's download is more than one request - firmware jumps
    /// between ranges, and reconnects after a drop - and each new request past this is answered 404.
    /// An offer nobody is using is closed far sooner than this by limits of its own
    /// (<see cref="Transfers.TransferOfferStore"/>); this is what stops one that <i>is</i> being used
    /// from living for ever, because on the encrypted path the token that keeps it alive travels in
    /// a plain-HTTP URL, and every fetch by whoever saw it would otherwise renew it.
    /// </para>
    /// <para>
    /// <b>Raise it for big files over a slow link.</b> An hour is 1 GB at the 280 KB/s measured
    /// through the proxy, and a third of that on a printer whose Wi-Fi manages 100 KB/s. Being
    /// tight costs more than a failed transfer: firmware treats the 404 as a network fault and,
    /// while it is printing, retries it every second for as long as the print runs.
    /// </para>
    /// </remarks>
    [Range(5, 10_080)]
    public int TransferOfferMaxLifetimeMinutes { get; set; } = 60;

    /// <summary><see cref="TransferOfferMaxLifetimeMinutes"/> as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan TransferOfferMaxLifetime => TimeSpan.FromMinutes(TransferOfferMaxLifetimeMinutes);
}
