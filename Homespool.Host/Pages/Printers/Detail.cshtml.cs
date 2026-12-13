using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Authorisation;
using Homespool.Host.Cameras;
using Homespool.Host.Exceptions;
using Homespool.Host.Http;
using Homespool.Host.Localisation;
using Homespool.Host.PrintFiles.GCode;
using Homespool.Host.Printing;
using Homespool.Host.PrusaConnect;
using Homespool.Host.Queue;
using Homespool.Host.Services;
using Homespool.Host.Telemetry;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Printers;

/// <summary>
/// One printer's state, its queue, and the controls that change what it is doing.
/// </summary>
/// <remarks>
/// <para>
/// <b>The page is arranged around one question - what is this printer doing right now.</b> The
/// status card answers it; everything that is a record rather than a state (finished prints, the
/// event log) is behind a disclosure, because a page whose height is dominated by history buries the
/// thing somebody opened it for.
/// </para>
/// <para>
/// <b>The queue lives here rather than on a page of its own</b> because it belongs to one printer and
/// reads as part of its status: what it is doing, then what it will do next. Reordering and
/// cancelling are edits to a list, and the producer loop is what turns an entry into a transfer and
/// a print later.
/// </para>
/// <para>
/// <b>The queue's own buttons send nothing; the control strip does</b> - pause, resume, stop,
/// preheat, cool down and Set ready. The distinction worth keeping is not page-versus-service but
/// queue-versus-printer: an edit to the list changes what will happen, and the strip changes what the
/// machine is doing now.
/// </para>
/// <para>
/// <b><see cref="OnGetStatusAsync"/> is the same card, alone, for the poll that keeps it current</b> -
/// see its own remarks for why the answer is rendered HTML rather than JSON.
/// </para>
/// </remarks>
[Authorize]
public class DetailModel : PageModel
{
    private readonly PrinterQueryService _printerQueryService;
    private readonly PrinterRemovalService _removalService;
    private readonly DefaultPrinterService _defaults;
    private readonly RecentProof _proof;
    private readonly PrintQueueService _queueService;
    private readonly PrinterPreheatService _preheat;
    private readonly PrinterFilamentService _filament;
    private readonly PrinterLightingService _lighting;
    private readonly ToolTargetReader _tools;
    private readonly PrintHistoryService _historyService;
    private readonly UserNameLookup _names;
    private readonly QueueSnapshotReader _snapshots;
    private readonly PrinterAccessService _access;
    private readonly CameraAccessService _cameraAccess;
    private readonly CameraDisplayNames _cameraNames;
    private readonly PrinterConnectionRegistry _connectionRegistry;
    private readonly PrinterCommandService _commands;
    private readonly PrintStopService _stops;
    private readonly PrintObjectService _objects;
    private readonly PrinterPlateReader _plates;
    private readonly PrintThumbnails _thumbnails;
    private readonly PrinterStatusText _statusText;
    private readonly PrinterIntentText _intents;
    private readonly RelativeTimeText _ages;
    private readonly TimeProvider _timeProvider;
    private readonly IStringLocalizer<SharedResource> _localiser;
    private readonly ErrorText _errors;
    private readonly UserManager<HSUser> _userManager;

    public DetailModel(PrinterQueryService printerQueryService,
                       PrinterRemovalService removalService,
                       DefaultPrinterService defaults,
                       RecentProof proof,
                       PrintQueueService queueService,
                       PrinterPreheatService preheat,
                       PrinterFilamentService filament,
                       PrinterLightingService lighting,
                       ToolTargetReader tools,
                       PrintHistoryService historyService,
                       UserNameLookup names,
                       QueueSnapshotReader snapshots,
                       PrinterAccessService access,
                       CameraAccessService cameraAccess,
                       CameraDisplayNames cameraNames,
                       PrinterConnectionRegistry connectionRegistry,
                       PrinterCommandService commands,
                       PrintStopService stops,
                       PrintObjectService objects,
                       PrinterPlateReader plates,
                       PrintThumbnails thumbnails,
                       PrinterStatusText statusText,
                       PrinterIntentText intents,
                       RelativeTimeText ages,
                       TimeProvider timeProvider,
                       IStringLocalizer<SharedResource> localiser,
                       ErrorText errors,
                       UserManager<HSUser> userManager)
    {
        _printerQueryService = printerQueryService;
        _removalService = removalService;
        _defaults = defaults;
        _proof = proof;
        _queueService = queueService;
        _preheat = preheat;
        _filament = filament;
        _lighting = lighting;
        _tools = tools;
        _historyService = historyService;
        _names = names;
        _snapshots = snapshots;
        _access = access;
        _cameraAccess = cameraAccess;
        _cameraNames = cameraNames;
        _connectionRegistry = connectionRegistry;
        _commands = commands;
        _stops = stops;
        _objects = objects;
        _plates = plates;
        _thumbnails = thumbnails;
        _statusText = statusText;
        _intents = intents;
        _ages = ages;
        _timeProvider = timeProvider;
        _localiser = localiser;
        _errors = errors;
        _userManager = userManager;
    }

    public PrinterStatistics Statistics { get; private set; } = null!;

    public bool Connected { get; private set; }

    /// <summary>
    /// Whether this printer is connected right now over the legacy plaintext listener <b>and</b> its
    /// own firmware says it need not be.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Both halves, because either alone is not worth a warning.</b> A printer on the plaintext
    /// listener whose firmware genuinely cannot do TLS is doing the only thing available to it, and
    /// nagging about it would be nagging about a decision already taken deliberately. A capable
    /// printer on the TLS listener is simply fine. It is the pair that says somebody is paying for an
    /// escape hatch they have stopped needing.
    /// </para>
    /// <para>
    /// <b>False while the printer is disconnected, and that is not reassurance.</b> Which listener a
    /// printer uses lives in the ini on its own USB stick, so nothing here can know it until the
    /// printer connects and says so by the port it arrives on.
    /// </para>
    /// </remarks>
    public bool OnPlaintextAndCouldUseTls { get; private set; }

    /// <summary>The firmware this printer last reported, for the warning to name.</summary>
    public string? Firmware { get; private set; }

    /// <summary>What this printer will print, in order. Empty until somebody queues something.</summary>
    public IReadOnlyList<QueuedPrint> Queue { get; private set; } = [];

    /// <summary>The print running now, or null. A row still <c>Starting</c> counts - it has begun.</summary>
    public PrintJob? ActivePrint { get; private set; }

    /// <summary>
    /// Whether <see cref="ActivePrint"/>'s file carries a preview this page can show - see
    /// <see cref="PrintThumbnails"/> for where it comes from and when there is none.
    /// </summary>
    public bool HasThumbnail { get; private set; }

    /// <summary>Finished prints, newest first.</summary>
    public IReadOnlyList<PrintJob> History { get; private set; } = [];

    /// <summary>Usernames for whoever stopped any of <see cref="History"/>, keyed by user id.</summary>
    public IReadOnlyDictionary<long, string> StopperNames { get; private set; } = new Dictionary<long, string>();

    /// <summary>Usernames for whoever queued anything in <see cref="Queue"/>, keyed by user id.</summary>
    public IReadOnlyDictionary<long, string> QueuerNames { get; private set; } = new Dictionary<long, string>();

    /// <summary>
    /// Who queued a print, for the queue's own column.
    /// </summary>
    /// <remarks>
    /// <b>An unreadable id is said out loud rather than left blank.</b> An account is never hard
    /// deleted, so this is rare - but a blank cell reads as "nobody queued it", and somebody did.
    /// </remarks>
    public string QueuedByDescription(QueuedPrint job)
    {
        ArgumentNullException.ThrowIfNull(job);

        return QueuerNames.TryGetValue(job.QueuedByUserId, out string? name) ?
            name :
            _localiser["Common_SomebodyElse"];
    }

    /// <summary>What a queue entry's derived status is called, in the reader's language.</summary>
    public string QueueStatusText(QueueEntryStatus status)
    {
        return _localiser["QueueStatus_" + status];
    }

    /// <summary>
    /// What the queue is doing about one entry, derived rather than stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The entry itself carries no state, deliberately</b>: the
    /// printer runs a producer loop and the queue is just a list it pulls from, so "prepared, waiting
    /// for the printer" is the loop sitting in not-ready rather than a column on the row. This names
    /// that for a reader and still stores nothing.
    /// </para>
    /// <para>
    /// <b>Only the head is ever anything but waiting</b>, because the loop never looks past it - the
    /// spooler behaviour the design chose over skipping.
    /// </para>
    /// <para>
    /// <b>There is no "printing", and that is not an omission.</b> <c>QueueAdvancer</c> removes the
    /// entry in the same transaction that opens the <see cref="PrintJob"/> - seen on the appliance,
    /// where the row vanished as the job began - so a running print has no queue row left to label.
    /// </para>
    /// </remarks>
    public QueueEntryStatus QueueStatusOf(int index)
    {
        if (index != 0)
        {
            return QueueEntryStatus.Waiting;
        }

        if (HoldKind is not null ||
            WaitingReason is QueueWaitReason.IncompatibleWithPrinter or QueueWaitReason.QueuerLostAccess)
        {
            return QueueEntryStatus.Held;
        }

        return WaitingReason == QueueWaitReason.Transferring ?
            QueueEntryStatus.Sending :
            QueueEntryStatus.Waiting;
    }

    /// <summary>Who is reading the page, for the decisions that turn on whose work something is.</summary>
    private long _readerId;

    /// <summary>
    /// Whether this finished print may be run again from here.
    /// </summary>
    /// <remarks>
    /// <b>Your own prints only</b> - see <see cref="OnPostReprintAsync"/> for why that is about
    /// printing the right file rather than about permission. <see cref="CanPrint"/> as well, because
    /// reprinting is still queueing, and somebody who may only watch this printer may not.
    /// </remarks>
    public bool CanReprint(PrintJob job)
    {
        ArgumentNullException.ThrowIfNull(job);

        return CanPrint && job.QueuedByUserId == _readerId;
    }

    /// <summary>
    /// Whether the reader may take this entry out of the queue: their own with
    /// <see cref="Capability.Print"/>, anybody's with <see cref="Capability.ControlPrinter"/>.
    /// </summary>
    /// <remarks>
    /// The same rule as <see cref="PrinterAccessService.AllowsWithdrawingAsync"/>, which is what
    /// refuses the post; this only keeps the button off rows where pressing it could only fail.
    /// </remarks>
    public bool CanWithdraw(QueuedPrint entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return CanControlPrinter || (CanPrint && entry.QueuedByUserId == _readerId);
    }

    /// <summary>Whether any queue row has a control for this reader, and so whether the column is drawn.</summary>
    public bool QueueHasActions => CanControlPrinter || Queue.Any(CanWithdraw);

    /// <summary>
    /// Whether the reader may stop what this printer is running.
    /// </summary>
    /// <remarks>
    /// <b>The rule <see cref="PrintStopService"/> enforces</b>: stopping your own print is
    /// <see cref="Capability.Print"/>, and stopping anybody else's - or a print with no open row, which
    /// is nobody's to withdraw - is <see cref="Capability.ControlPrinter"/>. Read from
    /// <see cref="ActivePrint"/>, which is as old as the page; the service decides again on the post.
    /// </remarks>
    public bool CanStop => CanControlPrinter || (CanPrint && ActivePrint?.QueuedByUserId == _readerId);

    /// <summary>
    /// Whether Pause is offered: the printer is connected and its last reading says it is printing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Firmware's own rule, not one composed here.</b> <c>MarlinPrinter::job_control</c> accepts a
    /// pause only while the state it reports is <c>PRINTING</c>, and that is the state this reads - so
    /// the button is on screen exactly when the printer would take it, as of the reading.
    /// </para>
    /// <para>
    /// <b>Stop is deliberately not gated this way.</b> It is the control somebody reaches for when a
    /// print is failing, and a reading a few seconds behind a print that has just begun would hide it
    /// at the worst moment; a refused stop costs nothing. Not a permission check either: the view
    /// asks <see cref="CanControlPrinter"/>, and the service decides again on the post.
    /// </para>
    /// </remarks>
    public bool PauseShown => Connected && Statistics.LiveState?.Status == PrinterStatus.Printing;

    /// <summary>
    /// Whether Resume is offered: the printer is connected and its last reading says it is paused.
    /// </summary>
    /// <remarks>
    /// <b>Firmware accepts a resume only while it reports <c>PAUSED</c></b>, which also covers pausing
    /// and resuming - so the button stays for the moment a resume takes, where pressing it again is
    /// accepted and changes nothing. See <see cref="PauseShown"/>.
    /// </remarks>
    public bool ResumeShown => Connected && Statistics.LiveState?.Status == PrinterStatus.Paused;

    /// <summary>
    /// Whether the reader may cancel objects of the running print: it is theirs, and they hold
    /// <see cref="Capability.Print"/>.
    /// </summary>
    /// <remarks>
    /// <b>The rule <see cref="PrintObjectService"/> enforces</b>, and narrower than
    /// <see cref="CanStop"/>: <see cref="Capability.ControlPrinter"/> does not extend it to somebody
    /// else's print, and a print with no open row - started at the panel - is nobody's here. Read from
    /// <see cref="ActivePrint"/>; the service decides again on the post.
    /// </remarks>
    public bool CanCancelObjects => Connected && CanPrint && ActivePrintIsReaders;

    /// <summary>Whether the reader queued the print this printer has open.</summary>
    public bool ActivePrintIsReaders => ActivePrint is not null && ActivePrint.QueuedByUserId == _readerId;

    /// <summary>
    /// The running print's objects, or null when it has fewer than two that can be cancelled one at a
    /// time - which is also the answer outside a print.
    /// </summary>
    public PlateDrawing? Plate { get; private set; }

    /// <summary>
    /// Whether the plate's names and outlines are still being asked for, rather than absent from the
    /// file. The list is shown by number meanwhile.
    /// </summary>
    public bool PlatePending { get; private set; }

    /// <summary>The nozzle, and whether it is climbing towards a setpoint or sitting on one.</summary>
    public HeaterReading Nozzle { get; private set; } = new(null, null, HeaterState.Unknown);

    /// <summary>The bed, likewise.</summary>
    public HeaterReading Bed { get; private set; } = new(null, null, HeaterState.Unknown);

    /// <summary>The temperature graph, or null when the printer reported nothing in the window.</summary>
    public TemperatureChart? Chart { get; private set; }

    /// <summary>The window <see cref="Chart"/> covers, for the caption that says what is being shown.</summary>
    public TimeSpan ChartWindow { get; private set; }

    /// <summary>
    /// Whether <see cref="ChartWindow"/> is the running print's own length rather than the idle
    /// default, so the caption can say which.
    /// </summary>
    public bool ChartFollowsJob { get; private set; }

    /// <summary>
    /// How a stopped print says who stopped it - the qualifier after the outcome, never on its own.
    /// </summary>
    /// <remarks>
    /// <b>Three cases, and the middle one is why this is not a boolean.</b> A null
    /// <see cref="PrintJob.StoppedByUserId"/> means the panel; an id we can name means a person here;
    /// an id we cannot means a person here whose account is no longer readable, which is worth saying
    /// out loud rather than quietly rendering as the panel.
    /// </remarks>
    public string StoppedByDescription(PrintJob job)
    {
        if (job.StoppedByUserId is not long stopper)
        {
            return _localiser["Printers_StoppedAtPrinter"];
        }

        return StopperNames.TryGetValue(stopper, out string? name) ?
            _localiser["Printers_StoppedByPerson", name] :
            _localiser["Printers_StoppedFromHere"];
    }

    /// <summary>What the printer's status is called, in the reader's language.</summary>
    public string StatusWord(PrinterStatus? status)
    {
        return _statusText.For(status);
    }

    /// <summary>
    /// Why the printer is waiting, in one sentence - or null when it is not waiting, or is waiting
    /// for something it did not explain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The printer's own words where it gives any, and Prusa's catalogue where it gives only a
    /// code</b> - which is the ordinary case, since an attention carries a code and nothing else.
    /// The catalogue is translated, from firmware's own <c>.po</c> files, so a reader sees what
    /// their printer's screen would show them; only the rare sentence the printer sends itself is
    /// passed through in whatever language it arrived in.
    /// </para>
    /// <para>
    /// The gate and the preference between the two sources are
    /// <see cref="AttentionRules.Reason"/>'s, where they can be tested against every state the wire
    /// reports rather than only through this page.
    /// </para>
    /// </remarks>
    public string? AttentionReason(PrinterLiveState? liveState)
    {
        return AttentionRules.Reason(liveState?.Status, liveState?.AttentionCode, liveState?.AttentionText,
                                     CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
    }

    /// <summary>
    /// How long ago the last telemetry landed, in words.
    /// </summary>
    /// <remarks>
    /// <b>The card's honesty check.</b> It refreshes itself, so without an age on it a printer that
    /// stopped answering four minutes ago is indistinguishable from one answering now - the exact
    /// confusion a live view is meant to remove.
    /// </remarks>
    public string LastSeenDescription(DateTimeOffset at)
    {
        return _ages.Since(at, _timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Why the queue is held, or null. <b>The reason this page needed history at all</b> - the loop
    /// can hold indefinitely on a full drive, and until something showed this, a hold was
    /// indistinguishable from a queue that had stopped for no reason.
    /// </summary>
    public string? HoldReason { get; private set; }

    /// <summary>
    /// Which hold it is, so the page can offer advice that fits it.
    /// </summary>
    /// <remarks>
    /// <b>The sentence alone is not enough to advise on.</b> "Free some space and it will carry on"
    /// is right for a full drive and actively misleading for a file whose nozzle does not match -
    /// deleting things would achieve nothing there. The holds that are not about space carry their
    /// own advice in their own sentence, so this only has to recognise the one that does not.
    /// </remarks>
    public PrintHoldReason? HoldKind { get; private set; }

    /// <summary>
    /// What the queue is waiting on, or null when nothing needs saying.
    /// </summary>
    /// <remarks>
    /// Computed rather than stored: the same snapshot the loop reads, put through the same rules, so
    /// the page cannot state something the loop does not believe. Null where another part of the page
    /// already covers it - see <see cref="QueueWaitDescription"/>.
    /// </remarks>
    public string? WaitingOn { get; private set; }

    /// <summary>
    /// Which wait it is, so the page can treat the one a person has to clear differently from the
    /// ones the loop clears by itself.
    /// </summary>
    /// <remarks>
    /// <b>The distinction the sentence alone could not make, and it cost somebody an evening</b>
    /// (Henrik, 2026-08-21, dogfooding): a queued print had not started, the printer was <c>Idle</c>
    /// rather than <c>Ready</c>, and the explanation was on the page as grey footnote text below the
    /// temperature tiles. <c>Transferring</c> and <c>AwaitingPrinterPath</c> are the loop working and
    /// deserve a footnote; <see cref="QueueWaitReason.PrinterNotAvailable"/> is the queue waiting on a
    /// person and needs to look like it.
    /// </remarks>
    public QueueWaitReason? WaitingReason { get; private set; }

    /// <summary>
    /// Whether the queue is stopped on something only a person can clear.
    /// </summary>
    /// <remarks>
    /// The knowledge lives with the sentences rather than here - see
    /// <see cref="QueueWaitDescription.NeedsAPerson"/>, which is where the reasons are already sorted
    /// into those the loop clears and those it does not.
    /// </remarks>
    public bool WaitingOnAPerson => QueueWaitDescription.NeedsAPerson(WaitingReason);

    /// <summary>
    /// Whether the person the queue is waiting on would clear it by making the printer ready - the
    /// one wait with a button beside it. See <see cref="QueueWaitDescription.ClearedByMakingReady"/>.
    /// </summary>
    public bool WaitingOnMakingReady => QueueWaitDescription.ClearedByMakingReady(WaitingReason);

    /// <summary>
    /// Whether the caller holds <see cref="Capability.Print"/>: queueing, reprinting, setting the
    /// printer ready, and withdrawing their own work.
    /// </summary>
    /// <remarks>
    /// Rendering is not the enforcement - the services are, and they check again on every post. The
    /// three capability flags only keep buttons off a page where pressing them could only fail.
    /// </remarks>
    public bool CanPrint { get; private set; }

    /// <summary>
    /// Whether the caller holds <see cref="Capability.ControlPrinter"/>: pause, resume, the heaters,
    /// unloading filament, reordering the queue, and stopping or withdrawing anybody's work.
    /// </summary>
    /// <remarks>
    /// <b>Not implied by <see cref="CanPrint"/>, nor the other way round.</b> A Contributor holds
    /// <see cref="Capability.Print"/> alone, so every control here is gated on the capability its
    /// service checks rather than on one flag for "may use the printer".
    /// </remarks>
    public bool CanControlPrinter { get; private set; }

    /// <summary>
    /// Whether the caller holds <see cref="Capability.ManagePrinter"/>: whether the printer can be
    /// marked ready from here, and removing it.
    /// </summary>
    /// <remarks>
    /// <b>Separate from <see cref="CanPrint"/>, which presses Set ready, and deliberately so.</b>
    /// Deciding that pressing it is honest for this machine is a standing judgement about the
    /// machine. So somebody who has stood in the garage decides once, and members who never have
    /// inherit that decision rather than being asked to make it about a printer they cannot see.
    /// </remarks>
    public bool CanManagePrinter { get; private set; }

    /// <summary>
    /// Whether the caller holds <see cref="Capability.ViewQueue"/>: the queue, what it is waiting
    /// on, and why it is held.
    /// </summary>
    /// <remarks>
    /// <b>Unlike the three above, this decides what is read, not only what is rendered.</b> The
    /// queue's services refuse a reader without it by throwing, so asking them anyway turns a page
    /// the member may see into a 500. Without it the queue card is absent rather than empty: an
    /// empty queue is a statement about the printer, and this reader has not been told one.
    /// </remarks>
    public bool CanViewQueue { get; private set; }

    /// <summary>
    /// Whether the caller holds <see cref="Capability.ViewHistory"/>: the print running now, its
    /// preview, and the prints before it.
    /// </summary>
    /// <remarks>
    /// Decides what is read, as <see cref="CanViewQueue"/> does. Without it the status card falls
    /// back on the printer's live progress, and Stop is offered only on
    /// <see cref="CanControlPrinter"/> - whose print is running is history, so the page cannot tell
    /// a <see cref="Capability.Print"/>-only reader that it is theirs.
    /// </remarks>
    public bool CanViewHistory { get; private set; }

    /// <summary>
    /// Whether this is the reader's default printer - the one pages pick when they have to pick one.
    /// </summary>
    /// <remarks>
    /// <b>A fact about the reader, not about the printer</b>, so it is not behind
    /// <see cref="CanManagePrinter"/> and two people looking at the same page can honestly disagree. Being
    /// able to see the printer at all is the whole permission it needs, which
    /// <c>[Authorize]</c> plus the 404 above have already established by the time this is read.
    /// </remarks>
    public bool IsDefaultPrinter { get; private set; }

    /// <summary>
    /// Whether the person has proved themselves recently, so the removal form is worth showing. False
    /// puts the way to prove in the dialog instead; the handler refuses the post either way.
    /// </summary>
    /// <remarks>
    /// A removal is destructive and takes the proof from every account, two-factor or not: the act is
    /// the same act whoever performs it, and the proof accepts whichever credential the account holds.
    /// </remarks>
    public bool RemovalProved { get; private set; }

    /// <summary>
    /// The address to paste into a slicer's print-host field for this printer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built from the live request rather than from configuration, so it is right behind a reverse
    /// proxy and on a non-standard port with nothing to keep in step. <c>Request.Host</c> carries a
    /// port because the proxy is configured to send one: the name the request asked for, with the
    /// port this deployment publishes rather than the port the client typed. A bare name here would
    /// hand out an address on the scheme's default port, which on this stack is a closed door.
    /// </para>
    /// <para>
    /// The trailing slash is deliberate: the slicer appends <c>api/version</c> to whatever it is
    /// given, and a value pasted without one still works only because <c>make_url</c> repairs it.
    /// Handing over the repaired form means never depending on that.
    /// </para>
    /// </remarks>
    public string SlicerUrl { get; private set; } = string.Empty;

    /// <summary>
    /// The filament presets this printer offers, for the preheat control.
    /// </summary>
    /// <remarks>
    /// Model-dependent, which is not cosmetic: a MINI's PA target differs because its maximum nozzle
    /// temperature is lower, and 285 is a target it would refuse.
    /// </remarks>
    public IReadOnlyList<FilamentPreset> Presets { get; private set; } = [];

    /// <summary>
    /// The filament the printer says is loaded, or null where it says it has none.
    /// </summary>
    /// <remarks>
    /// Through <see cref="LoadedFilament"/> rather than read straight off the column, because the
    /// wire's "nothing loaded" is the literal string <c>"---"</c> rather than an absence, and a null
    /// check alone renders a button offering to unload a material called <c>---</c>.
    /// </remarks>
    public string? LoadedMaterial { get; private set; }

    /// <summary>
    /// Every tool this printer reports, for the picker and for the single-tool button alike.
    /// </summary>
    /// <remarks>
    /// One tool on a single-tool printer, synthesised - see <see cref="ToolTargetReader.ReadToolsAsync"/>.
    /// </remarks>
    public IReadOnlyList<PrinterToolState> ToolStates { get; private set; } = [];

    /// <summary>
    /// Whether the per-tool table is worth showing at all.
    /// </summary>
    /// <remarks>
    /// One tool is not a table - the status card's own tiles already say everything there is to say
    /// about it, and a one-row table beside them would be a second answer to a question nobody asked
    /// twice.
    /// </remarks>
    public bool ToolTableShown => ToolStates.Count > 1;

    /// <summary>
    /// The one material every loaded tool is holding, or null when they disagree - or when nothing is
    /// loaded at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Keyed on the fact rather than on the hardware</b> (Henrik, 2026-08-24), and the difference
    /// is not academic. A toolchanger with PLA in three heads and nothing in the rest genuinely
    /// <em>is</em> a PLA printer, so the tile says something true; hiding it because the machine has
    /// several heads would suppress a fact for a reason that has nothing to do with it.
    /// </para>
    /// <para>
    /// <b>A single-tool printer reaches the same answer by the same rule</b>, which is why there is
    /// no branch on tool count here. Mixed loads and an empty machine both get no tile, and the table
    /// underneath is the honest answer for both.
    /// </para>
    /// <para>
    /// <b>Empty tools are not "a material they disagree about".</b> They are excluded before the
    /// count, or every toolchanger with one spare head would lose the tile.
    /// </para>
    /// </remarks>
    public string? SharedMaterial
    {
        get
        {
            // Take(2) rather than SingleOrDefault, which throws on more than one element rather than
            // answering null - it reads like "the single one, or nothing" and is not that. Two is all
            // this needs: a second distinct material is already disagreement.
            List<string?> distinct = ToolStates.Select(tool => tool.Material)
                                               .Where(material => material is not null)
                                               .Distinct(StringComparer.Ordinal)
                                               .Take(2)
                                               .ToList();

            return distinct.Count == 1 ? distinct[0] : null;
        }
    }

    /// <summary>The tools with something in them, which are the ones worth offering.</summary>
    public IReadOnlyList<PrinterToolState> UnloadableTools =>
        ToolStates.Where(tool => tool.CanUnload).ToList();

    /// <summary>
    /// Whether unloading is offered at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Absent rather than disabled, and absent rather than refusing.</b> A printer that reports its
    /// filament and has not named one almost always has nothing in it, so there is nothing to unload
    /// and no refusal worth reading. The one case this hides that is not that - a printer whose
    /// filament type was never set - is one where the command would block on a dialog at the panel
    /// anyway. A printer that never reports one at all is offered the unload whenever it is
    /// connected - see <see cref="UnloadAsksForFilament"/>.
    /// </para>
    /// <para>
    /// <b>Keyed on there being something to unload, not on which tool is picked.</b> <c>M702</c>
    /// carries an explicit <c>T</c> and firmware changes to the target tool itself, so a toolchanger
    /// resting with nothing on the carriage can still unload any of its heads.
    /// </para>
    /// <para>
    /// <b>Not a permission check.</b> The view also asks <see cref="CanControlPrinter"/>, and
    /// <see cref="PrinterFilamentService"/> re-establishes all of it, on this page's standing rule
    /// that a button which is not rendered is not a check.
    /// </para>
    /// </remarks>
    public bool UnloadShown => Connected && (UnloadAsksForFilament || UnloadableTools.Count > 0);

    /// <summary>
    /// Whether unloading asks which filament is loaded, because the printer cannot say.
    /// </summary>
    /// <remarks>
    /// The Python SDK's printers: PrusaLink never reports a material, so the unload is sent at the
    /// temperature of a filament somebody names - see <see cref="PrusaConnect.Commands.UnloadFilamentAt"/>.
    /// So the unload is offered whenever such a printer is connected, with the filament presets to
    /// choose from, rather than hidden for want of a material it will never report.
    /// </remarks>
    public bool UnloadAsksForFilament { get; private set; }

    /// <summary>Whether the choice is real, and therefore whether the picker is worth opening.</summary>
    public bool UnloadNeedsPicker => !UnloadAsksForFilament && ToolStates.Count > 1;

    /// <summary>
    /// Whether the lighting control is offered: the printer is connected and has lighting that can be
    /// set - see <see cref="PrinterLighting.Has"/>.
    /// </summary>
    /// <remarks>
    /// <b>Offered in any state, printing included</b>, because firmware takes it in any state. Not a
    /// permission check: the view also asks <see cref="CanControlPrinter"/>, and
    /// <see cref="PrinterLightingService"/> decides all of it again on the post.
    /// </remarks>
    public bool LightingShown => Connected && PrinterLighting.Has(Statistics.Printer.Model, Statistics.LiveState?.ChamberLedIntensity);

    /// <summary>
    /// The brightness the slider starts at: the printer's last word on it, or full - firmware's own
    /// default - when it has never said.
    /// </summary>
    public int LightingIntensity => Statistics.LiveState?.ChamberLedIntensity ?? PrinterLighting.MaxIntensity;

    /// <summary>
    /// Whether this printer never reports its brightness, so the slider shows at most the last value
    /// set from here - see <see cref="PrinterLighting.Unreported"/>.
    /// </summary>
    public bool LightingUnreported => PrinterLighting.Unreported(Statistics.Printer.Model);

    /// <summary>
    /// Which tool this printer's toolless gcode would act on.
    /// </summary>
    /// <remarks>
    /// <b>Not a permission check and not the guard</b> — the services re-establish it. This decides
    /// whether the heater and filament controls are offered at all, and what they are called: on a
    /// toolchanger with nothing picked they would reach no hotend, and <c>M140</c> would still heat
    /// the bed.
    /// </remarks>
    public ToolTarget Tools { get; private set; } = ToolTarget.SingleTool;

    [TempData]
    public string? StatusMessage { get; set; }

    [TempData]
    public bool StatusSuccess { get; set; }

    /// <summary>
    /// The print whose file has changed since it ran, while the page is asking whether to print the
    /// current version anyway - or null when it is asking nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Carried in TempData beside the status line that explains it, so the question lives for exactly
    /// the one redirect the answer to "print again" takes, as the Files page's replace question does.
    /// </para>
    /// <para>
    /// <b>Typed <see cref="Guid"/>, not <see cref="string"/>.</b> TempData's serializer reads back any
    /// string shaped like a guid as a <see cref="Guid"/>, and then cannot assign it to a string property:
    /// the page after the redirect fails with a cast error rather than showing the question.
    /// </para>
    /// </remarks>
    [TempData]
    public Guid? ReprintChanged { get; set; }

    /// <summary>
    /// The cameras watching this printer that the caller may see. Empty is the ordinary case.
    /// </summary>
    public IReadOnlyList<Camera> Cameras { get; private set; } = [];

    /// <summary>
    /// The caption under a picture — see <see cref="CameraDisplayNames"/>.
    /// </summary>
    /// <remarks>
    /// The position is offered as the last resort because a uuid reads badly under a photograph.
    /// It applies only to a network camera nobody has named, and is ambiguous only on a printer
    /// watched by several of them at once.
    /// </remarks>
    public string CameraName(Camera camera, int index)
    {
        return _cameraNames.For(camera, _localiser["Cameras_Numbered", index + 1]);
    }

    /// <summary>
    /// An unknown uuid and one the caller can't read both return <see cref="NotFoundResult"/> -
    /// matching <c>GetPrinterForUserAsync</c>'s "same 404 either way" rule.
    /// </summary>
    public async Task<IActionResult> OnGetAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            // [Authorize] should make this unreachable; fail closed rather than act on an invented id.
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);

        if (!await LoadStatusAsync(uuid, caller, cancellationToken))
        {
            return NotFound();
        }

        CanManagePrinter = await _access.AllowsAsync(Statistics.Printer.Id, caller, Capability.ManagePrinter, cancellationToken);

        // Only read when the control it gates would be rendered: an account that cannot manage the
        // printer never sees the removal disclosure.
        RemovalProved = CanManagePrinter && _proof.IsProved(HttpContext, user.Id);

        // Compared against what is stored, not resolved: the printer in front of us is one the caller
        // can see, so if the stored id names it the switch is on.
        IsDefaultPrinter = user.DefaultPrinterId == Statistics.Printer.Id;

        SlicerUrl = $"{Request.Scheme}://{Request.Host}/compat/octoprint/{Statistics.Printer.Uuid}/";

        if (CanViewQueue)
        {
            Queue = await _queueService.ListAsync(Statistics.Printer.Id, caller, cancellationToken);
            QueuerNames = await _names.ForAsync(Queue.Select(job => job.QueuedByUserId), cancellationToken);
        }

        if (CanViewHistory)
        {
            History = await _historyService.ListAsync(Statistics.Printer.Id, caller, cancellationToken);
            StopperNames = await _historyService.GetStopperNamesAsync(History, cancellationToken);
        }

        Cameras = await _cameraAccess.ListForPrinterAsync(Statistics.Printer.Id, caller, cancellationToken);

        await LoadThumbnailAsync(cancellationToken);
        await LoadChartAsync(uuid, caller, cancellationToken);

        // Without waiting on the printer: a plate not yet read renders by number, and the plate's own
        // poll fills in the names within seconds rather than the whole page stalling for them.
        await LoadPlateAsync(caller, TimeSpan.Zero, cancellationToken);

        return Page();
    }

    /// <summary>
    /// The unload dialog's tool rows, fetched when it opens.
    /// </summary>
    /// <remarks>
    /// <b>Because the page's copy is stale by the time anybody reads it.</b> A gcode command is
    /// answered when it is <em>queued</em>, so the post returns and the page re-renders within about
    /// a hundred milliseconds while the printer still has minutes of unloading to do - capturing the
    /// tool as still loaded, which was true at that instant and wrong by the time the dialog is
    /// reopened. The dialog sits outside every refreshed region, so nothing else corrects it.
    /// Fetching on open is the narrowest fix: fresh at the one moment somebody is choosing, and no
    /// markup replaced under an open dialog.
    /// </remarks>
    public async Task<IActionResult> OnGetToolsAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        if (!await LoadStatusAsync(uuid, CallerResolver.For(user, User), cancellationToken))
        {
            return NotFound();
        }

        return Partial("_UnloadTools", this);
    }

    /// <summary>
    /// The status card on its own, for the poll that keeps it current.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It answers with rendered HTML rather than JSON, and that is the load-bearing choice.</b>
    /// Every word on the card is localised and every number is culture-formatted - a comma decimal
    /// separator in <c>da</c>, a temperature widened by SQLite that has to be narrowed before it is
    /// printed. Answering with JSON would mean a second
    /// implementation of all of that in JavaScript, kept in step by hand, with the resource files
    /// unable to see it. Rendering it here means the poll costs one partial and no vocabulary at all
    /// on the client.
    /// </para>
    /// <para>
    /// <b>The control strip rides along, but is not replaced with the card.</b> It carries a filament
    /// <c>select</c>, and replacing that under somebody every two seconds would reset their choice
    /// mid-press. So the card carries a copy in a <c>template</c>, and the page puts it in place only
    /// when it differs from the strip on screen - which is when the printer connects, drops, starts or
    /// pauses, or reports other filament. A strip rendered once at load would go on offering what was
    /// true then: opened while a printer was reconnecting, it showed no Stop for the whole print that
    /// followed.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnGetStatusAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        if (!await LoadStatusAsync(uuid, CallerResolver.For(user, User), cancellationToken))
        {
            return NotFound();
        }

        // The card carries the preview for the picture beside the camera, so a print that starts or
        // ends while the page is open changes the picture with it.
        await LoadThumbnailAsync(cancellationToken);

        return Partial("_PrinterStatus", this);
    }

    /// <summary>
    /// The slicer's preview of one print on this printer, as the PNG it is stored as.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Addressed by the print rather than "whatever is printing now"</b>, so the address names one
    /// picture for good and the browser may keep it: a preview is of one print and does not change.
    /// </para>
    /// <para>
    /// <b>Readable by whoever may read this printer's history</b>, the same as the file name beside it.
    /// The picture comes out of the file of whoever queued the print, which nobody else can otherwise
    /// open - but it shows what the camera above it shows being built, and nothing else of the file.
    /// </para>
    /// <para>
    /// <b>Always answered as <c>image/png</c></b>, because <see cref="GCodeThumbnailReader"/> refuses
    /// anything that does not start as one; nothing the file says decides the type.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnGetThumbnailAsync(Guid uuid, Guid printUuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);

        Printer? printer = await _printerQueryService.GetPrinterForUserAsync(uuid, caller, cancellationToken);

        if (printer is null ||
            !await _access.AllowsAsync(printer.Id, caller, Capability.ViewHistory, cancellationToken))
        {
            return NotFound();
        }

        PrintJob? job = await _historyService.FindAsync(printer.Id, printUuid, caller, cancellationToken);

        if (job is null)
        {
            return NotFound();
        }

        byte[]? image = await _thumbnails.ForAsync(job, cancellationToken);

        if (image is null)
        {
            return NotFound();
        }

        // Private because it came through a sign-in; a day because the address never names another
        // picture, and a print rarely runs longer.
        Response.Headers.CacheControl = CacheControlValues.PrivateOneDay;

        return File(image, MediaTypeNames.Image.Png);
    }

    /// <summary>
    /// The queue on its own, for the poll that keeps it current.
    /// </summary>
    /// <remarks>
    /// <b>The list empties itself while somebody watches it.</b> The loop deletes an entry as it opens
    /// the print, so a queue rendered once at page load goes on showing work that has already started -
    /// which reads as a stuck queue, beside a status card that is live. Slower than the card because
    /// these rows carry buttons; see the view for that.
    /// </remarks>
    public async Task<IActionResult> OnGetQueueAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);

        if (!await LoadStatusAsync(uuid, caller, cancellationToken))
        {
            return NotFound();
        }

        if (!CanViewQueue)
        {
            return Forbid();
        }

        Queue = await _queueService.ListAsync(Statistics.Printer.Id, caller, cancellationToken);
        QueuerNames = await _names.ForAsync(Queue.Select(job => job.QueuedByUserId), cancellationToken);

        return Partial("_PrintQueue", this);
    }

    /// <summary>
    /// The temperature graph on its own, on a slower poll than the card above it.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="OnGetStatusAsync"/> because it is a different cost and a different
    /// rate: a day-long window aggregates a lot of rows, and a graph of a print redrawn every two
    /// seconds would look identical each time.
    /// </remarks>
    public async Task<IActionResult> OnGetGraphAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);

        if (!await LoadStatusAsync(uuid, caller, cancellationToken))
        {
            return NotFound();
        }

        await LoadChartAsync(uuid, caller, cancellationToken);

        return Partial("_TemperatureGraph", this);
    }

    /// <summary>
    /// The plate on its own, for the poll that keeps it current.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Its own region rather than part of the status card</b>, because its rows carry buttons: the
    /// card is replaced every two seconds, and a button replaced under a finger is the mis-press
    /// <c>live-region.js</c>'s unchanged-skip exists to prevent. This region's markup changes only when
    /// an object is cancelled or the print changes, so almost every poll is skipped.
    /// </para>
    /// <para>
    /// <b>It may wait a few seconds for the printer</b>, the first time a print is looked at: the names
    /// and outlines are asked of the printer once per print, and this is where that is paid. Every
    /// later poll is answered from what was read.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnGetPlateAsync(Guid uuid, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);

        if (!await LoadStatusAsync(uuid, caller, cancellationToken))
        {
            return NotFound();
        }

        await LoadPlateAsync(caller, PrinterPlateReader.RenderWait, cancellationToken);

        return Partial("_PrintPlate", this);
    }

    /// <summary>Whether the running print has a preview, for the picture beside the camera.</summary>
    private async Task LoadThumbnailAsync(CancellationToken cancellationToken)
    {
        HasThumbnail = ActivePrint is not null && await _thumbnails.ForAsync(ActivePrint, cancellationToken) is not null;
    }

    /// <summary>Everything the status card shows. Shared by the page and its poll.</summary>
    /// <returns>False when there is no such printer, or none this caller may read.</returns>
    private async Task<bool> LoadStatusAsync(Guid uuid, Caller caller, CancellationToken cancellationToken)
    {
        PrinterStatistics? statistics =
            await _printerQueryService.GetPrinterStatisticsForUserAsync(uuid, caller, cancellationToken);

        if (statistics is null)
        {
            return false;
        }

        Statistics = statistics;
        Connected = _connectionRegistry.IsConnected(statistics.Printer.Id);
        UnloadAsksForFilament = Connected &&
                                _connectionRegistry.TryGet(statistics.Printer.Id, out IPrinterLink? link) &&
                                link is IPrinterConnectionActor { Dialect.KnowsItsFilament: false };

        // Advisory only: the version is a header the printer writes about itself, so this decides
        // what a page says and never what a connection is allowed to do.
        Firmware = statistics.Printer.Firmware;
        OnPlaintextAndCouldUseTls = _connectionRegistry.IsOnPlaintextListener(statistics.Printer.Id) &&
                                    PrusaConnect.PrinterFirmwareVersion.CanLoadCustomCertificate(Firmware);

        // Set here rather than in OnGetAsync because the queue's poll renders per-row controls too,
        // and whose entry a row is decides which of them it gets.
        _readerId = caller.UserId;

        CanPrint = await _access.AllowsAsync(statistics.Printer.Id, caller, Capability.Print, cancellationToken);
        CanControlPrinter = await _access.AllowsAsync(statistics.Printer.Id, caller, Capability.ControlPrinter, cancellationToken);
        CanViewQueue = await _access.AllowsAsync(statistics.Printer.Id, caller, Capability.ViewQueue, cancellationToken);
        CanViewHistory = await _access.AllowsAsync(statistics.Printer.Id, caller, Capability.ViewHistory, cancellationToken);

        Nozzle = HeaterReading.For(statistics.LiveState?.NozzleTemperature, statistics.LiveState?.TargetNozzleTemperature);
        Bed = HeaterReading.For(statistics.LiveState?.BedTemperature, statistics.LiveState?.TargetBedTemperature);

        LoadedMaterial = LoadedFilament.Of(statistics.LiveState?.Material);
        Tools = await _tools.ReadAsync(statistics.Printer.Id, cancellationToken);
        ToolStates = await _tools.ReadToolsAsync(statistics.Printer.Id, cancellationToken);

        // Here rather than on the full load only: the card carries the control strip, and a strip
        // rendered without them would offer preheating with an empty list.
        Presets = FilamentPreset.For(statistics.Printer.Model);

        ActivePrint = CanViewHistory ? await _historyService.GetActiveAsync(statistics.Printer.Id, caller, cancellationToken) : null;

        if (!CanViewQueue)
        {
            // The snapshot below names the queue's head file and why it waits, which is the queue's
            // to tell; and the hold reason is refused outright without it.
            return true;
        }

        // Both of these arrive as keys and are said here, which is the only place that knows who is
        // reading. The loop that recorded the hold had no request to take a culture from.
        MessageKey? hold = await _historyService.GetHoldReasonAsync(statistics.Printer.Id, caller, cancellationToken);

        HoldReason = hold is null ? null : _errors.For(hold);

        QueueSnapshot snapshot = await _snapshots.ReadAsync(statistics.Printer.Id, cancellationToken);
        QueueAction decision = QueueRules.Decide(snapshot);
        MessageKey? waiting = QueueWaitDescription.For(decision, snapshot.Head?.FileName);

        HoldKind = snapshot.HoldReason;

        WaitingReason = decision.Kind == QueueActionKind.Wait ? decision.Reason : null;
        WaitingOn = waiting is null ? null : _errors.For(waiting);

        return true;
    }

    /// <summary>
    /// Works out the plate from the live state <see cref="LoadStatusAsync"/> read, and the slicer's
    /// description of it where the printer has given one.
    /// </summary>
    /// <param name="caller">Who is looking; a first read of the plate is asked under their permission.</param>
    /// <param name="wait">How long to wait for a read still in flight.</param>
    /// <param name="cancellationToken">The request's own.</param>
    private async Task LoadPlateAsync(Caller caller, TimeSpan wait, CancellationToken cancellationToken)
    {
        PrinterLiveState? live = Statistics.LiveState;

        // Only inside a print. The printer sends an empty set when one ends, but a count stored before a
        // restart would otherwise outlive a print that ended while nobody was listening.
        //
        // And only with two objects or more. The slicer labels a lone object too, but cancelling it does
        // not stop the print: firmware skips that object's moves and still runs everything outside it -
        // purge, wipe tower, end gcode - so the job goes on printing nothing and ends as finished. Stop
        // is the control for one object, and the card would only offer a worse one beside it.
        if (live is not { CancellableObjectCount: > 1 and int count } ||
            live.Status is not (PrinterStatus.Printing or PrinterStatus.Paused or PrinterStatus.Attention))
        {
            Plate = null;
            PlatePending = false;

            return;
        }

        PlateReading reading = live.JobId is int jobId && Connected ?
            await _plates.ReadAsync(Statistics.Printer.Id, jobId, caller, wait, cancellationToken) :
            new PlateReading(null, Settled: false);

        Plate = PlateDrawing.For(count, CancelledObjects.Parse(live.CancelledObjectIds), reading.Layout,
                                 PrusaBedShapes.For(Statistics.Printer.Model));
        PlatePending = !reading.Settled;
    }

    /// <summary>Reads the temperature window and works out its drawing.</summary>
    private async Task LoadChartAsync(Guid uuid, Caller caller, CancellationToken cancellationToken)
    {
        (DateTimeOffset from, DateTimeOffset to) = TemperatureWindow.For(Statistics.LiveState, _timeProvider.GetUtcNow());

        ChartFollowsJob = Statistics.LiveState?.TimePrinting is > 0;

        TemperatureSeries? series =
            await _printerQueryService.GetTemperatureSeriesAsync(uuid, caller, from, to, cancellationToken);

        // The series' own window, not the one asked for. They differ when the store does not reach
        // back as far as the request - a bounded telemetry window against a long print - and the
        // label has to describe the graph beside it rather than the intention behind it.
        ChartWindow = series is null ? to - from : series.To - series.From;

        Chart = series is null ? null : TemperatureChart.For(series);
    }

    /// <summary>Moves a queued print to a new position.</summary>
    /// <remarks>
    /// Takes the target index rather than a direction, because that is what the service takes and
    /// where the clamping lives - the page only does the arithmetic its two buttons imply.
    /// </remarks>
    public Task<IActionResult> OnPostMoveAsync(Guid uuid,
                                               Guid printUuid,
                                               int position,
                                               CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            bool moved = await _queueService.MoveAsync(printer.Id, printUuid, caller, position, cancellationToken);

            return moved ?
                (_localiser["Printers_QueueReordered"].Value, true) :
                (_localiser["Printers_JobGone"].Value, false);
        }, cancellationToken);
    }

    /// <summary>
    /// Cancels a queued print. Never stops a print the printer has confirmed, and stops one it was
    /// still being asked to start - see <see cref="PrintQueueService.CancelAsync"/>.
    /// </summary>
    public Task<IActionResult> OnPostCancelAsync(Guid uuid, Guid printUuid, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            return await _queueService.CancelAsync(printer.Id, printUuid, caller, cancellationToken) switch
            {
                QueueCancellation.Removed => (_localiser["Printers_JobRemoved"].Value, true),
                QueueCancellation.StopRequested => (_localiser["Printers_JobRemovedWhileStarting"].Value, true),
                _ => (_localiser["Printers_JobGone"].Value, false),
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Queues one of your own finished prints again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The post carries the history row's handle, not a filename.</b> So this means "print that row
    /// again" rather than "queue this name", which is what the button says, and the ownership check
    /// has a row to make it against. The check itself, and why it is a correctness rule rather than a
    /// permission one, is <see cref="PrintQueueService.ReprintAsync"/>'s, shared with the API.
    /// </para>
    /// <para>
    /// It queues rather than prints. The producer loop is what turns the head of the queue into a
    /// transfer and a print, and it advances only when the printer is ready - so a reprint takes the
    /// same route as every other way a file reaches a printer.
    /// </para>
    /// <para>
    /// <b>A file overwritten since that print is asked about, not printed.</b> The page comes back with
    /// the sentence and a second button that posts here again with <paramref name="changed"/> set.
    /// </para>
    /// </remarks>
    /// <param name="uuid">The printer.</param>
    /// <param name="printUuid">The history row's handle.</param>
    /// <param name="changed">Print the file as it is now, even if it has changed since that print.</param>
    /// <param name="cancellationToken">Aborted with the request.</param>
    public Task<IActionResult> OnPostReprintAsync(Guid uuid, Guid printUuid, bool changed, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            try
            {
                EnqueueOutcome? outcome = await _queueService.ReprintAsync(printer.Id, printUuid, caller, changed, cancellationToken);

                if (outcome is null)
                {
                    return (_localiser["Printers_JobGone"].Value, false);
                }

                // Queued, warnings and all - what would not have been queued has already thrown, and
                // the rest is said here while somebody is still looking at the screen. Files_Queued
                // rather than a printer-prefixed twin of it: the sentence is the same one, and a
                // second key holding it would be a second thing to translate and to let drift.
                return outcome.Warnings.Count == 0 ?
                    (_localiser["Files_Queued", outcome.File.Name].Value, true) :
                    (string.Join(' ', outcome.Warnings.Select(_errors.For)),
                     outcome.Severity != PrintCompatibilitySeverity.Hold);
            }
            catch (PrintFileChangedException e)
            {
                ReprintChanged = printUuid;

                return (_errors.For(e), false);
            }
            catch (Exception e) when (e is PrintNotYoursException or PrintFileNotFoundException)
            {
                return (_errors.For(e), false);
            }
            catch (IncompatiblePrinterModelException e)
            {
                // Reachable from a reprint of a job whose printer has since been upgraded into a
                // different machine, or whose file has been replaced by one sliced for another.
                return (_errors.For(e), false);
            }
        }, cancellationToken);
    }

    /// <summary>Pauses the running print.</summary>
    /// <remarks>
    /// <b>Gated on being connected, not on whether a print is actually running.</b> The firmware's own
    /// refusal - "No print to pause" - is the real guard and is a better sentence than any this page
    /// could compose from a status that is a second old.
    /// </remarks>
    public Task<IActionResult> OnPostPauseAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return SendIntentAsync(uuid, new PausePrint(), cancellationToken);
    }

    /// <summary>Resumes a paused print.</summary>
    public Task<IActionResult> OnPostResumeAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return SendIntentAsync(uuid, new ResumePrint(), cancellationToken);
    }

    /// <summary>Stops whatever this printer is running.</summary>
    /// <remarks>
    /// Through <see cref="PrintStopService"/> rather than straight to
    /// <see cref="PrinterCommandService"/>, unlike the two above it: a stop is the one whose cause the
    /// printer cannot report afterwards, so who pressed it is noted as it is sent.
    /// </remarks>
    public Task<IActionResult> OnPostStopAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return SendIntentAsync(uuid, new StopPrint(), cancellationToken, _stops.StopAsync);
    }

    /// <summary>Stops printing one object of the running print.</summary>
    /// <param name="uuid">The printer.</param>
    /// <param name="objectId">The object, <b>0-based</b> as the printer reports it - what the form posts, never the number shown beside it.</param>
    /// <param name="cancellationToken">The request's own.</param>
    public Task<IActionResult> OnPostCancelObjectAsync(Guid uuid, int objectId, CancellationToken cancellationToken)
    {
        return SendObjectAsync(uuid, objectId, new CancelObject(objectId), _objects.CancelAsync, "Printers_ObjectCancelled", cancellationToken);
    }

    /// <summary>Takes back a cancel, so the object prints again from the current layer.</summary>
    /// <param name="uuid">The printer.</param>
    /// <param name="objectId">The object, 0-based, as <see cref="OnPostCancelObjectAsync"/>.</param>
    /// <param name="cancellationToken">The request's own.</param>
    public Task<IActionResult> OnPostUncancelObjectAsync(Guid uuid, int objectId, CancellationToken cancellationToken)
    {
        return SendObjectAsync(uuid, objectId, new UncancelObject(objectId), _objects.UncancelAsync, "Printers_ObjectUncancelled", cancellationToken);
    }

    /// <summary>
    /// The half the two object handlers share: send through <see cref="PrintObjectService"/>, which
    /// decides whether the print is the caller's, and report the printer's answer.
    /// </summary>
    /// <remarks>
    /// The success sentence names the object by the number the page shows beside it, 1-based, so it
    /// can be matched to the drawing; the refusal is the shared one, with the printer's own words.
    /// </remarks>
    private Task<IActionResult> SendObjectAsync(Guid uuid,
                                                int objectId,
                                                IPrinterIntent intent,
                                                Func<int, int, Caller, CancellationToken, Task<CommandOutcome?>> send,
                                                string successKey,
                                                CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            CommandOutcome? outcome = await send(printer.Id, objectId, caller, cancellationToken);

            return outcome?.EventType switch
            {
                PrinterEventType.Rejected or PrinterEventType.Failed =>
                    (_localiser["Printers_CommandRejected", _intents.For(intent), outcome!.Reason ?? string.Empty].Value, false),
                _ => (_localiser[successKey, (objectId + 1).ToString(CultureInfo.CurrentCulture)].Value, true),
            };
        }, cancellationToken);
    }

    /// <summary>
    /// Heats nozzle and bed to the chosen filament's preset.
    /// </summary>
    /// <remarks>
    /// <b>The form posts a filament name, never a temperature.</b> The name selects a row in
    /// <see cref="FilamentPreset"/> and the row carries the numbers - which come from firmware's own
    /// table - so the page cannot ask for an arbitrary target even if the select is tampered with.
    /// An unrecognised name is a refusal rather than a fallback.
    /// </remarks>
    public Task<IActionResult> OnPostPreheatAsync(Guid uuid, string filament, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            FilamentPreset? preset = FilamentPreset.Find(printer.Model, filament);

            if (preset is null)
            {
                return (_localiser["Printers_NoSuchFilament", filament].Value, false);
            }

            await _preheat.PreheatAsync(printer.Id, caller, preset, cancellationToken);

            return (
                _localiser["Printers_HeatingTo", preset.NozzleTemperature, preset.BedTemperature, preset.Name].Value,
                true);
        }, cancellationToken);
    }

    /// <summary>
    /// Marks the printer ready, on the assertion made in the confirm dialog that its print sheet is
    /// clear.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The flag is re-checked here, not merely consulted when rendering.</b> A button that is not
    /// rendered is not a permission check - the same rule <see cref="ActAsync"/> states for
    /// a caller who may only view the printer - and this one guards a physical outcome rather than a
    /// page.
    /// </para>
    /// <para>
    /// <b>Nothing in the post carries the answer to the prompt.</b> There is no "I confirmed"
    /// parameter to forge, because a caller able to forge it is a caller posting directly, and for
    /// them the dialog was never the control - <see cref="Printer.RemoteReadyAllowed"/> is. The
    /// prompt's job is to make a person look, and only a person can be made to.
    /// </para>
    /// </remarks>
    public Task<IActionResult> OnPostReadyAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            if (!printer.RemoteReadyAllowed)
            {
                return (_localiser["Printers_ReadyNotAllowed"].Value, false);
            }

            SetPrinterReady intent = new();
            CommandOutcome? outcome =
                await _commands.SendCommandAsync(printer.Id, intent, caller, cancellationToken);

            // The printer's verdict, not ours. Firmware takes the flag only from the states
            // remote_print_ready names and answers "Can't set ready now" otherwise, which is what a
            // busy machine says - and this handler used to report that as success, telling somebody
            // their printer was ready for the next job while it declined to be. The same shape as
            // SendIntentAsync, which every other button on this page already goes through.
            return outcome?.EventType switch
            {
                PrinterEventType.Rejected or PrinterEventType.Failed =>
                    (_localiser["Printers_CommandRejected", _intents.For(intent), outcome!.Reason ?? string.Empty].Value, false),
                _ => (_localiser["Printers_ReadySent"].Value, true),
            };
        }, cancellationToken);
    }

    /// <summary>Turns setting-ready-from-this-page on or off for this printer.</summary>
    /// <remarks>
    /// Through <see cref="PrinterQueryService"/> rather than writing the column here, so the
    /// <c>ManagePrinter</c> check cannot be skipped by a later caller: the gate lives in the
    /// service, not in its callers.
    /// </remarks>
    public Task<IActionResult> OnPostRemoteReadyAsync(Guid uuid, bool allowed, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            await _printerQueryService.SetRemoteReadyAllowedAsync(printer.Uuid, caller, allowed, cancellationToken);

            return (_localiser[allowed ? "Printers_RemoteReadySaved" : "Printers_RemoteReadyCleared"].Value, true);
        }, cancellationToken);
    }

    /// <summary>
    /// Makes this the reader's default printer, or stops it being one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not through <see cref="ActAsync"/>, because it needs the account and not the printer.</b>
    /// Every refusal that helper catches is a printer answering back, and nothing here reaches a
    /// printer at all - this writes one column on the reader's own row.
    /// </para>
    /// <para>
    /// <b>Clearing is conditional on this printer being the one stored.</b> Unchecking the switch on
    /// a printer that is not the default would otherwise throw away a default pointing somewhere
    /// else, which no rendered control can ask for but a posted form can.
    /// </para>
    /// </remarks>
    public async Task<IActionResult> OnPostDefaultAsync(Guid uuid, bool isDefault, CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);
        Printer? printer = await _printerQueryService.GetPrinterForUserAsync(uuid, caller, cancellationToken);

        if (printer is null)
        {
            return NotFound();
        }

        if (isDefault)
        {
            (StatusMessage, StatusSuccess) =
                await _defaults.SetAsync(user, caller, printer.Id, cancellationToken) ?
                    (_localiser["Printers_DefaultSaved"].Value, true) :
                    (_localiser["Printers_DefaultNotSaved"].Value, false);
        }
        else if (user.DefaultPrinterId == printer.Id)
        {
            (StatusMessage, StatusSuccess) =
                await _defaults.ClearAsync(user) ?
                    (_localiser["Printers_DefaultCleared"].Value, true) :
                    (_localiser["Printers_DefaultNotSaved"].Value, false);
        }

        return RedirectToPage(new { uuid });
    }

    /// <summary>Turns both heaters off.</summary>
    public Task<IActionResult> OnPostCooldownAsync(Guid uuid, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            await _preheat.CooldownAsync(printer.Id, caller, cancellationToken);

            return (_localiser["Printers_HeatersOff"].Value, true);
        }, cancellationToken);
    }

    /// <summary>
    /// Removes the printer and everything this deployment knows about it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not through <see cref="ActAsync"/>, and the reason is the redirect.</b> Every other handler
    /// comes back to this page; this one has just removed the thing the page is about, so a success
    /// goes to the listing and only a refusal returns here. The exception arms are otherwise the
    /// same deliberately - the shapes a printer operation can fail in did not change.
    /// </para>
    /// <para>
    /// <b>The typed name is checked here rather than in the browser.</b> A confirmation the server
    /// never sees is a decoration; this one costs a forged post the trouble of knowing which printer
    /// it is removing. Compared ordinally and case-insensitively: the point is to make somebody read
    /// the name, not to test their shift key, and an ordinal comparison keeps a Turkish locale from
    /// deciding what two names mean.
    /// </para>
    /// <para>
    /// <b>And a recent proof, from every account.</b> Removing a printer destroys what this deployment
    /// knows about it, which is the kind of act a session somebody else got hold of must not be able
    /// to perform; the filter behind <see cref="RequireRecentProofAttribute"/> sends an unproved post
    /// to prove first and never replays it. The name is still asked for, because the proof says who is
    /// at the keyboard and the name says they read which printer this is.
    /// </para>
    /// </remarks>
    [RequireRecentProof]
    public async Task<IActionResult> OnPostRemoveAsync(Guid uuid,
                                                       string? confirmation,
                                                       CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        Caller caller = CallerResolver.For(user, User);
        Printer? printer = await _printerQueryService.GetPrinterForUserAsync(uuid, caller, cancellationToken);

        if (printer is null)
        {
            return NotFound();
        }

        string name = DisplayNameFor(printer);

        if (!string.Equals(confirmation?.Trim(), name, StringComparison.OrdinalIgnoreCase))
        {
            (StatusMessage, StatusSuccess) = (_localiser["Printers_RemoveNameMismatch", name].Value, false);

            return RedirectToPage(new { uuid });
        }

        try
        {
            await _removalService.RemovePrinterAsync(uuid, caller, cancellationToken);
        }
        catch (TeamAccessDeniedException)
        {
            return Forbid();
        }
        catch (PrinterBusyException e)
        {
            (StatusMessage, StatusSuccess) = (_errors.For(e), false);

            return RedirectToPage(new { uuid });
        }
        catch (PrinterInstallingFirmwareException)
        {
            // Not the exception's own sentence, which is about sending the printer files.
            (StatusMessage, StatusSuccess) = (_localiser["Printers_RemoveWhileInstalling", name].Value, false);

            return RedirectToPage(new { uuid });
        }

        (StatusMessage, StatusSuccess) = (_localiser["Printers_Removed", name].Value, true);

        return RedirectToPage("Index");
    }

    /// <summary>
    /// What the page calls this printer, and what the removal confirmation asks to be typed.
    /// </summary>
    /// <remarks>
    /// <b>The shared chain, and the view uses it too</b> - for its heading and for the name it asks
    /// to be typed. The two have to agree to the character, or a confirmation typed exactly as shown
    /// is refused.
    /// </remarks>
    private static string DisplayNameFor(Printer printer)
    {
        return PrinterDisplayName.For(printer);
    }

    /// <summary>
    /// Unloads the filament the printer says is loaded - or, on a printer that cannot say, the one the
    /// post names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>On a printer that names its filament the post carries no filament and no temperature</b>:
    /// it heats to its own stored filament type, which is the whole reason that unload is one command
    /// rather than a heat-and-wait composed here. The service re-reads the material rather than being
    /// told it, and the confirmation names what the service found. The button is hidden when the
    /// printer has not said what is loaded, and hiding it is not the check - see
    /// <see cref="UnloadShown"/>.
    /// </para>
    /// <para>
    /// <b>On one that cannot</b> - see <see cref="UnloadAsksForFilament"/> - the post names the
    /// filament, and the name selects a row of this application's own preset table, exactly as
    /// preheating's does: a name, never a temperature, and an unknown one is refused. A posted name is
    /// ignored for a printer that names its own.
    /// </para>
    /// <para>
    /// <b>It reports the unload as begun, not done.</b> The printer answers when it takes the
    /// command, so the minutes of heating and unloading happen after this returns.
    /// </para>
    /// </remarks>
    public Task<IActionResult> OnPostUnloadAsync(Guid uuid, int? tool, string? filament, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            FilamentPreset? preset = filament is null ? null : FilamentPreset.Find(printer.Model, filament);

            if (filament is not null && preset is null)
            {
                return (_localiser["Printers_NoSuchFilament", filament].Value, false);
            }

            UnloadOutcome outcome = await _filament.UnloadAsync(printer.Id, caller, tool, preset, cancellationToken);

            if (outcome.NozzleTemperature is int nozzle)
            {
                return (_localiser["Printers_UnloadStartedAt", outcome.Material, nozzle].Value, true);
            }

            // Names the tool when there is one to name. The service reports which head it acted on
            // rather than the page inferring it, so the confirmation cannot disagree with the guard.
            return outcome.NamedByTool ?
                (_localiser["Printers_UnloadStartedOnTool", outcome.Material, outcome.Tool].Value, true) :
                (_localiser["Printers_UnloadStarted", outcome.Material].Value, true);
        }, cancellationToken);
    }

    /// <summary>Sets how bright the printer's lighting is, in percent.</summary>
    /// <remarks>
    /// The slider bounds the value and the service checks it again: a post is not bounded by the
    /// control that usually sends it, and firmware would wrap 101 into nearly off rather than refuse it.
    /// </remarks>
    /// <param name="uuid">The printer.</param>
    /// <param name="intensity">Brightness in percent, 0 to <see cref="PrinterLighting.MaxIntensity"/>.</param>
    /// <param name="cancellationToken">The request's own.</param>
    public Task<IActionResult> OnPostLightingAsync(Guid uuid, int intensity, CancellationToken cancellationToken)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            await _lighting.SetAsync(printer.Id, caller, intensity, cancellationToken);

            return (_localiser["Printers_LightingSet", intensity].Value, true);
        }, cancellationToken);
    }

    /// <summary>
    /// Sends one of the three print-control intents and reports what the printer said back.
    /// </summary>
    /// <remarks>
    /// <b>The printer's own answer is reported, not merely the fact that a command left.</b> A
    /// refusal comes back as <c>Rejected</c> or <c>Failed</c> carrying firmware's wording, and
    /// swallowing it would have the page claim a stop succeeded when the printer declined it. The
    /// <paramref name="send"/> override exists for the one intent that needs more than
    /// <see cref="PrinterCommandService"/>: a stop records who asked for it as it goes.
    /// </remarks>
    private Task<IActionResult> SendIntentAsync(Guid uuid,
                                                IPrinterIntent intent,
                                                CancellationToken cancellationToken,
                                                Func<int, Caller, CancellationToken, Task<CommandOutcome?>>? send = null)
    {
        return ActAsync(uuid, async (caller, printer) =>
        {
            CommandOutcome? outcome = send is null ?
                await _commands.SendCommandAsync(printer.Id, intent, caller, cancellationToken) :
                await send(printer.Id, caller, cancellationToken);

            // Null means the command was written and no answer is expected of it. All three of these
            // are answered, so this is a guard rather than a live case.
            return outcome?.EventType switch
            {
                PrinterEventType.Rejected or PrinterEventType.Failed =>
                    (_localiser["Printers_CommandRejected", _intents.For(intent), outcome!.Reason ?? string.Empty].Value, false),
                _ => (_localiser["Printers_CommandSent", _intents.For(intent)].Value, true),
            };
        }, cancellationToken);
    }

    /// <summary>
    /// The half every handler shares: resolve the caller and the printer, run the action, and come
    /// back to the page with something to say.
    /// </summary>
    /// <remarks>
    /// The <see cref="TeamAccessDeniedException"/> arm is what a caller holding <see cref="Capability.ViewPrinter"/> alone
    /// gets if they post anyway. The buttons are not rendered for them - but a button that is not
    /// rendered is not a permission check.
    /// </remarks>
    private async Task<IActionResult> ActAsync(Guid uuid,
                                               Func<Caller, Printer, Task<(string message, bool success)>> action,
                                               CancellationToken cancellationToken)
    {
        HSUser? user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Forbid();
        }

        // Resolved rather than trusted: this is what makes a uuid the caller cannot read a 404 here
        // as much as on the GET, instead of an id going straight to the queue service.
        Caller caller = CallerResolver.For(user, User);
        Printer? printer = await _printerQueryService.GetPrinterForUserAsync(uuid, caller, cancellationToken);

        if (printer is null)
        {
            return NotFound();
        }

        try
        {
            (StatusMessage, StatusSuccess) = await action(caller, printer);
        }
        catch (TeamAccessDeniedException)
        {
            return Forbid();
        }
        catch (PrinterBusyException e)
        {
            // Not an error page: the printer is doing something, which is an answer rather than a
            // fault, and the page is where the person already is.
            (StatusMessage, StatusSuccess) = (_errors.For(e), false);
        }
        catch (PrinterRefusedException e)
        {
            // The printer's own words. Without this the page reported success for a command the
            // printer had declined, which is worse than reporting nothing.
            (StatusMessage, StatusSuccess) = (_errors.For(e), false);
        }
        catch (Exception e) when (e is PrinterNotConnectedException or CommandAlreadyInFlightException or
                                      CommandResponseTimedOutException or CommandSendTimedOutException or
                                      NoToolPickedException or FilamentTypeUnknownException or
                                      PrinterHasQueuedWorkException or NoSuchToolException or
                                      ToolNotSpecifiedException or NoSuchObjectException or
                                      NoLightingException or LightingIntensityOutOfRangeException)
        {
            // These are refusals about what the printer is holding rather than what it is doing, and
            // every one is reachable from a rendered control: the queued-work case
            // needs only a Ready printer with something in its queue. Uncaught they would be a 500
            // where a sentence was written for them.
            (StatusMessage, StatusSuccess) = (_errors.For(e), false);
        }

        return RedirectToPage(new { uuid });
    }
}
