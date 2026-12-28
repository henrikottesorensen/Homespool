using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;

using Homespool.Data;
using Homespool.Host.Accounts;
using Homespool.Host.Authorisation;
using Homespool.Host.Exceptions;
using Homespool.Host.Telemetry;
using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Host.Services;

/// <summary>
/// Team-permission-checked reads and edits of <see cref="Printer"/>, for the app-facing
/// <c>GET/PATCH /api/v1/printers</c> surface. Kept separate from
/// <see cref="PrusaConnect.PrusaConnectService"/>, which owns the registration protocol and the
/// claim that creates a printer - this owns everything that happens to one afterwards.
/// </summary>
public class PrinterQueryService
{
    /// <summary>Rows shown on the printer detail page - a display choice, not a protocol knob, so a
    /// fixed constant rather than a config option.</summary>
    private const int RecentEventCount = 20;

    /// <summary>
    /// How many points the temperature graph is drawn from, whatever the window's length.
    /// </summary>
    /// <remarks>
    /// Chosen against the drawing rather than the data: the graph is ~720 units wide, so this puts a
    /// point every four units - finer than a line stroke, and past the point where more of them
    /// change the picture.
    /// </remarks>
    private const int TargetPointCount = 180;

    private readonly HomespoolDbContext _dbContext;

    /// <summary>
    /// Live state and history, which <see cref="StorageOptions.TelemetryInMemory"/> may hold in a
    /// database of its own. Every read of it here is by <c>PrinterId</c> alone, which is what lets it
    /// be a separate database at all - nothing filters, orders or aggregates a printer list by a
    /// telemetry column, so no query has to span the two.
    /// </summary>
    private readonly TelemetryDbContext _telemetry;
    private readonly PrinterAccessService _access;

    /// <summary>
    /// Which teams the caller may see printers on. <b>Listing cannot use
    /// <see cref="PrinterAccessService"/></b>, which answers about one printer at a time; and the
    /// capability column cannot be matched in SQL without a <c>LIKE</c> that is neither indexable nor
    /// exact. See <see cref="TeamCapabilityLookup"/>.
    /// </summary>
    private readonly TeamCapabilityLookup _teams;
    private readonly TimeProvider _timeProvider;

    public PrinterQueryService(HomespoolDbContext dbContext,
                               TelemetryDbContext telemetry,
                               PrinterAccessService access,
                               TeamCapabilityLookup teams,
                               TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _telemetry = telemetry;
        _access = access;
        _teams = teams;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Every printer belonging to a team the caller may view, oldest first. Read-only,
    /// so untracked.
    /// </summary>
    public async Task<IReadOnlyList<Printer>> ListPrintersForUserAsync(Caller caller, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<int> teams = await _teams.TeamsAllowingAsync(caller, Capability.ViewPrinter, cancellationToken);

        return await _dbContext.Printers
                               .AsNoTracking()
                               .Where(p => teams.Contains(p.TeamId))
                               .OrderBy(p => p.Id)
                               .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// As <see cref="ListPrintersForUserAsync"/>, but pairs each printer with its
    /// <see cref="PrinterLiveState"/> - which is where a printer's <em>actual</em> status lives.
    /// </summary>
    /// <remarks>
    /// <b><see cref="Printer.Status"/> is not a live value and never has been.</b> It is written once,
    /// as <see cref="PrinterStatus.Unknown"/>, when the printer row is created, and nothing updates it
    /// afterwards; telemetry writes <see cref="PrinterLiveState.Status"/> instead, on a different
    /// entity. Anything reporting a printer's state to a caller has to join to that, which is what
    /// this exists for. Null live state means the printer has never connected.
    /// </remarks>
    public async Task<IReadOnlyList<PrinterWithState>> ListPrintersWithStateForUserAsync(
        Caller caller,
        CancellationToken cancellationToken)
    {
        IReadOnlyCollection<int> teams = await _teams.TeamsAllowingAsync(caller, Capability.ViewPrinter, cancellationToken);
        IQueryable<TeamMember> members = Memberships.Open(_dbContext);

        List<PrinterRow> rows = await _dbContext.Printers
                               .AsNoTracking()
                               .Where(p => teams.Contains(p.TeamId))
                               .OrderBy(p => p.Id)
                               .Select(p => new PrinterRow(
                                           p,
                                           members.SingleOrDefault(m => m.TeamId == p.TeamId && m.UserId == caller.UserId),
                                           _dbContext.Teams.SingleOrDefault(t => t.Id == p.TeamId)))
                               .ToListAsync(cancellationToken);

        return await PairWithLiveStateAsync(rows, caller, cancellationToken);
    }

    /// <summary>
    /// As <see cref="GetPrinterForUserAsync"/>, paired with its <see cref="PrinterLiveState"/>. See
    /// <see cref="ListPrintersWithStateForUserAsync"/> for why the join is necessary rather than
    /// convenient.
    /// </summary>
    /// <exception cref="CredentialScopeDeniedException">The credential's scope does not name <see cref="Capability.ViewPrinter"/>.</exception>
    public async Task<PrinterWithState?> GetPrinterWithStateForUserAsync(Guid uuid, Caller caller, CancellationToken cancellationToken)
    {
        // The credential's half first, and out loud, as PrinterAccessService.FindAsync asks it. Left to
        // the team filter below, a scope without ViewPrinter matches no teams and so no row - a 404 for
        // a refusal the caller can act on, since the token is theirs to replace.
        CredentialScope.Require(caller, Capability.ViewPrinter);

        IReadOnlyCollection<int> teams = await _teams.TeamsAllowingAsync(caller, Capability.ViewPrinter, cancellationToken);
        IQueryable<TeamMember> members = Memberships.Open(_dbContext);

        PrinterRow? row = await _dbContext.Printers
                         .AsNoTracking()
                         .Where(p => p.Uuid == uuid && teams.Contains(p.TeamId))
                         .Select(p => new PrinterRow(
                                     p,
                                     members.SingleOrDefault(m => m.TeamId == p.TeamId && m.UserId == caller.UserId),
                                     _dbContext.Teams.SingleOrDefault(t => t.Id == p.TeamId)))
                         .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        IReadOnlyList<PrinterWithState> paired = await PairWithLiveStateAsync([row], caller, cancellationToken);

        return paired[0];
    }

    /// <summary>
    /// Attaches each printer's <see cref="PrinterLiveState"/> to the rows read from the application
    /// database, and reduces each row's membership to what <paramref name="caller"/> may do.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A second query rather than the correlated subquery this used to be</b>, because live state
    /// may not be in the same database - see <see cref="TelemetryDbContext"/>. One query for the whole
    /// page either way, keyed on printer id, so a fleet costs two round trips rather than one plus
    /// one per printer.
    /// </para>
    /// <para>
    /// <b>Nothing is filtered or ordered by live state</b>, which is what makes the split safe: the
    /// printers are already selected and sorted by the query above, and this only fills a field in. A
    /// caller that wanted "every printer that is printing, most recent first" could not be served this
    /// way and would need the two brought back together.
    /// </para>
    /// <para>
    /// A printer with no row here has never connected, exactly as before.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<PrinterWithState>> PairWithLiveStateAsync(
        IReadOnlyList<PrinterRow> rows,
        Caller caller,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        List<int> printerIds = [.. rows.Select(row => row.Printer.Id)];

        Dictionary<int, PrinterLiveState> liveStates = await _telemetry.PrinterLiveStates
                                                                       .AsNoTracking()
                                                                       .Where(state => printerIds.Contains(state.PrinterId))
                                                                       .ToDictionaryAsync(state => state.PrinterId,
                                                                                          cancellationToken);

        return [.. rows.Select(row => new PrinterWithState(row.Printer,
                                                           liveStates.GetValueOrDefault(row.Printer.Id),
                                                           EffectiveCapabilities(row.Membership, caller),
                                                           row.Team))];
    }

    /// <summary>
    /// What <paramref name="caller"/> may do on a printer of <paramref name="membership"/>'s team: the
    /// membership's grant, narrowed by the credential's scope.
    /// </summary>
    /// <remarks>
    /// An intersection, because a scope may only narrow what the membership allows and never widen
    /// it. A cookie caller's scope is everything, so for the web session this is the membership as
    /// stored.
    /// </remarks>
    private static CapabilitySet EffectiveCapabilities(TeamMember? membership, Caller caller)
    {
        return CapabilitySet.Parse(membership?.Capabilities).Intersect(caller.Scope);
    }

    /// <summary>
    /// A printer with the two application-database rows that travel with it, before live state is
    /// paired on. Exists only to carry that projection between the query and
    /// <see cref="PairWithLiveStateAsync"/>.
    /// </summary>
    private sealed record PrinterRow(Printer Printer, TeamMember? Membership, Team? Team);

    /// <summary>
    /// A single printer by its public <see cref="Printer.Uuid"/>, or <c>null</c> if it doesn't
    /// exist <b>or</b> the caller lacks <see cref="Capability.ViewPrinter"/> on its team - the two cases are
    /// indistinguishable on purpose, so a 404 never confirms a UUID belongs to someone else's team.
    /// </summary>
    /// <remarks>
    /// Returns the printer alone, which is all a caller resolving one for a permission check needs -
    /// <c>PrinterController</c> is the example. A caller that reports state to a user wants
    /// <see cref="GetPrinterWithStateForUserAsync"/> instead.
    /// </remarks>
    public Task<Printer?> GetPrinterForUserAsync(Guid uuid, Caller caller, CancellationToken cancellationToken)
    {
        return _access.FindAsync(uuid, caller, Capability.ViewPrinter, cancellationToken);
    }

    /// <summary>
    /// Sets whether this printer may be marked ready from its page - see
    /// <see cref="Printer.RemoteReadyAllowed"/> for what the flag asserts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A method of its own rather than another parameter on <see cref="UpdatePrinterAsync"/></b>,
    /// which serves <c>PATCH /api/v1/printers</c>: name and location are labels, and this is a
    /// standing judgement about whether a safety prompt can be answered honestly from a screen.
    /// Folding it in would put it on that surface as one more editable field, and the two want
    /// different callers.
    /// </para>
    /// <para>
    /// Same two refusal shapes as its neighbour, in the same order and for the same reason: a caller
    /// who cannot read the printer gets <c>null</c>, because naming a refusal would confirm the UUID
    /// exists, and one who can read but not manage has already been shown it.
    /// </para>
    /// </remarks>
    public async Task<bool?> SetRemoteReadyAllowedAsync(Guid uuid,
                                                        Caller caller,
                                                        bool allowed,
                                                        CancellationToken cancellationToken)
    {
        if (await _access.FindAsync(uuid, caller, Capability.ViewPrinter, cancellationToken) is null)
        {
            return null;
        }

        Printer printer = await _dbContext.Printers.SingleAsync(p => p.Uuid == uuid, cancellationToken);

        await _access.RequireAsync(printer.Id, caller, Capability.ManagePrinter, cancellationToken);

        printer.RemoteReadyAllowed = allowed;
        printer.UpdatedAt = _timeProvider.GetUtcNow();

        await _dbContext.SaveChangesAsync(cancellationToken);

        return allowed;
    }

    /// <summary>
    /// Updates a printer's user-editable fields - name and location only; moving it between teams
    /// is deferred (needs a permission check on both the old and new team). Returns <c>null</c> under
    /// the same "doesn't exist or caller can't even read it" rule as <see cref="GetPrinterForUserAsync"/>.
    /// A caller who can read but not manage the printer's team gets <see cref="TeamAccessDeniedException"/>
    /// instead - safe to distinguish, since reaching that branch already proves they can see the printer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An absent <paramref name="name"/> or <paramref name="location"/> leaves the column alone</b>;
    /// a present null clears it. A plain nullable here made every partial PATCH wipe the field it left
    /// out. <see cref="Printer.UpdatedAt"/> moves only when a value actually changes.
    /// </para>
    /// <para>
    /// Returns the live state alongside, so the response to an edit describes the same resource the
    /// next <c>GET</c> will - a PATCH answering <c>UNKNOWN</c> while a GET one second later says
    /// <c>PRINTING</c> would look like the edit had reset something.
    /// </para>
    /// </remarks>
    public async Task<PrinterWithState?> UpdatePrinterAsync(Guid uuid,
                                                            Caller caller,
                                                            Field<string?> name,
                                                            Field<string?> location,
                                                            CancellationToken cancellationToken)
    {
        // Two questions, two refusal shapes, and the order matters: a caller who cannot even read
        // this printer gets null, because saying "forbidden" would confirm the UUID exists. One who
        // can read but not manage has already been shown it, so naming the refusal is safe.
        if (await _access.FindAsync(uuid, caller, Capability.ViewPrinter, cancellationToken) is null)
        {
            return null;
        }

        // Tracked, unlike the gate's copy - this one is about to be edited and saved.
        Printer printer = await _dbContext.Printers.SingleAsync(p => p.Uuid == uuid, cancellationToken);

        await _access.RequireAsync(printer.Id, caller, Capability.ManagePrinter, cancellationToken);

        bool changed = false;

        if (name.IsPresent && name.Value != printer.Name)
        {
            printer.Name = name.Value;
            changed = true;
        }

        if (location.IsPresent && location.Value != printer.Location)
        {
            printer.Location = location.Value;
            changed = true;
        }

        if (changed)
        {
            printer.UpdatedAt = _timeProvider.GetUtcNow();

            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        PrinterLiveState? liveState = await _telemetry.PrinterLiveStates
                                                      .AsNoTracking()
                                                      .SingleOrDefaultAsync(s => s.PrinterId == printer.Id, cancellationToken);

        Team? team = await _dbContext.Teams
                                     .AsNoTracking()
                                     .SingleOrDefaultAsync(t => t.Id == printer.TeamId, cancellationToken);

        // The DTO carries the caller's own permissions, so the membership is data here rather than a
        // check - the checks above have already run. Still the open-account read, so what the DTO
        // reports cannot differ from what those checks would answer.
        TeamMember? membership = await Memberships.Open(_dbContext)
                                                 .AsNoTracking()
                                                 .SingleOrDefaultAsync(m => m.TeamId == printer.TeamId && m.UserId == caller.UserId,
                                                                       cancellationToken);

        return new PrinterWithState(printer, liveState, EffectiveCapabilities(membership, caller), team);
    }

    /// <summary>
    /// A printer and its live state, for the detail page and every one of its polls. Same
    /// "doesn't exist or caller can't even read it" rule as <see cref="GetPrinterForUserAsync"/> -
    /// both cases return <c>null</c> so a 404 never confirms a UUID belongs to someone else's team.
    /// </summary>
    /// <remarks>
    /// No history comes with it: an open page asks for this about once a second, and only the page
    /// itself lists events. See <see cref="GetRecentEventsForUserAsync"/>.
    /// </remarks>
    /// <exception cref="CredentialScopeDeniedException">The credential's scope does not name <see cref="Capability.ViewPrinter"/>.</exception>
    public async Task<PrinterStatistics?> GetPrinterStatisticsForUserAsync(Guid uuid,
                                                                           Caller caller,
                                                                           CancellationToken cancellationToken)
    {
        // Ahead of the lookup for the reason GetPrinterWithStateForUserAsync gives.
        CredentialScope.Require(caller, Capability.ViewPrinter);

        IReadOnlyCollection<int> teams = await _teams.TeamsAllowingAsync(caller, Capability.ViewPrinter, cancellationToken);

        Printer? printer = await _dbContext.Printers
                                           .AsNoTracking()
                                           .Include(p => p.Team)
                                           .SingleOrDefaultAsync(p => p.Uuid == uuid && teams.Contains(p.TeamId),
                                                                 cancellationToken);

        if (printer is null)
        {
            return null;
        }

        PrinterLiveState? liveState = await _telemetry.PrinterLiveStates
                                                      .AsNoTracking()
                                                      .SingleOrDefaultAsync(s => s.PrinterId == printer.Id, cancellationToken);

        return new PrinterStatistics(printer, liveState);
    }

    /// <summary>
    /// The newest events a printer reported, newest first, for the detail page's list. Null for a
    /// printer that does not exist or that the caller cannot read, as everything else here answers.
    /// </summary>
    /// <exception cref="CredentialScopeDeniedException">The credential's scope does not name <see cref="Capability.ViewPrinter"/>.</exception>
    public async Task<IReadOnlyList<PrinterEvent>?> GetRecentEventsForUserAsync(Guid uuid,
                                                                                Caller caller,
                                                                                CancellationToken cancellationToken)
    {
        // Ahead of the lookup for the reason GetPrinterWithStateForUserAsync gives.
        CredentialScope.Require(caller, Capability.ViewPrinter);

        Printer? printer = await GetPrinterForUserAsync(uuid, caller, cancellationToken);

        if (printer is null)
        {
            return null;
        }

        return await _telemetry.PrinterEvents
                               .AsNoTracking()
                               .Where(e => e.PrinterId == printer.Id)
                               .OrderByDescending(e => e.Timestamp)
                               .Take(RecentEventCount)
                               .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Nozzle and bed temperatures over a window, bucketed for the detail page's graph. Same
    /// "doesn't exist or the caller can't read it" rule as everything else here - both answer null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The bucketing happens in SQLite, and that is the reason this is raw SQL.</b> The window can
    /// be a whole day, which at the default of storing every message is ~86 000 rows for one printer;
    /// this page refreshes its graph while somebody watches it. Grouping in the database returns
    /// <see cref="TargetPointCount"/> rows however long the print is, so what crosses into memory is
    /// bounded by the graph rather than by the print.
    /// </para>
    /// <para>
    /// <b>It works because <c>Timestamp</c> is stored as epoch milliseconds in an INTEGER column</b> -
    /// see <c>DateTimeOffsetToUnixMillisecondsConverter</c>. Integer division by the bucket width is
    /// the whole grouping key, and the index on <c>(PrinterId, Timestamp)</c> makes the range a
    /// contiguous scan. Against a TEXT date column none of that would hold.
    /// </para>
    /// <para>
    /// The two aggregates differ deliberately - see <see cref="TemperaturePoint"/> for why a measured
    /// temperature is averaged and a setpoint is not.
    /// </para>
    /// </remarks>
    /// <exception cref="CredentialScopeDeniedException">The credential's scope does not name <see cref="Capability.ViewPrinter"/>.</exception>
    public async Task<TemperatureSeries?> GetTemperatureSeriesAsync(Guid uuid,
                                                                    Caller caller,
                                                                    DateTimeOffset from,
                                                                    DateTimeOffset to,
                                                                    CancellationToken cancellationToken)
    {
        // Ahead of the lookup for the reason GetPrinterWithStateForUserAsync gives.
        CredentialScope.Require(caller, Capability.ViewPrinter);

        IReadOnlyCollection<int> teams = await _teams.TeamsAllowingAsync(caller, Capability.ViewPrinter, cancellationToken);

        int printerId = await _dbContext.Printers
                                        .AsNoTracking()
                                        .Where(p => p.Uuid == uuid && teams.Contains(p.TeamId))
                                        .Select(p => p.Id)
                                        .SingleOrDefaultAsync(cancellationToken);

        if (printerId == 0)
        {
            return null;
        }

        long fromMs = from.ToUnixTimeMilliseconds();
        long toMs = to.ToUnixTimeMilliseconds();

        // At least a second, so a short window does not ask for buckets finer than the stream that
        // fills them - the printer reports about once a second, and a 200 ms bucket would just draw
        // four empty points for every real one.
        long bucketMs = Math.Max(1000, (toMs - fromMs) / TargetPointCount);

        List<TemperatureBucketRow> rows = await _telemetry.Database
            .SqlQuery<TemperatureBucketRow>(
                $"""
                 SELECT MIN("Timestamp") AS "BucketStartMs",
                        AVG("NozzleTemperature") AS "Nozzle",
                        AVG("BedTemperature") AS "Bed",
                        MAX("TargetNozzleTemperature") AS "TargetNozzle",
                        MAX("TargetBedTemperature") AS "TargetBed",
                        AVG("ChamberTemperature") AS "Chamber",
                        MAX("ChamberTargetTemperature") AS "TargetChamber",
                        AVG("EnclosureTemperature") AS "Enclosure"
                 FROM "TelemetrySamples"
                 WHERE "PrinterId" = {printerId}
                   AND "Timestamp" >= {fromMs}
                   AND "Timestamp" <= {toMs}
                 GROUP BY "Timestamp" / {bucketMs}
                 ORDER BY "BucketStartMs"
                 """)
            .ToListAsync(cancellationToken);

        // The window reported back is the one actually covered, not the one asked for. A telemetry
        // store bounded by rows rather than by days may simply not reach back as far as the request -
        // TemperatureWindow follows the running job, and a long print can outlast the window a memory
        // store holds - and an axis drawn from a timestamp with no data behind it reads as telemetry
        // that went missing rather than history that was never kept. Costs nothing: the first bucket
        // already carries the oldest sample in range.
        DateTimeOffset covered = rows.Count > 0 ?
            DateTimeOffset.FromUnixTimeMilliseconds(rows[0].BucketStartMs) :
            from;

        return new TemperatureSeries(
            covered,
            to,
            rows.Select(row => new TemperaturePoint(DateTimeOffset.FromUnixTimeMilliseconds(row.BucketStartMs),
                                                    row.Nozzle,
                                                    row.Bed,
                                                    row.TargetNozzle,
                                                    row.TargetBed,
                                                    row.Chamber,
                                                    row.TargetChamber,
                                                    row.Enclosure))
                .ToList());
    }

    /// <summary>
    /// One row of <see cref="GetTemperatureSeriesAsync"/>'s aggregate, named for its columns.
    /// </summary>
    /// <remarks>
    /// Unmapped: EF matches these by name against the projection and nothing registers the type on
    /// the context, so it adds no entity, no snapshot entry and no migration. <c>double?</c>
    /// throughout because SQLite's <c>AVG</c> returns REAL whatever the column was, and null when the
    /// bucket held no reading at all.
    /// </remarks>
    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
                     Justification = "EF materialises this by name from the raw query above; nothing in this " +
                                     "assembly constructs one, which is exactly what the rule looks for.")]
    private sealed class TemperatureBucketRow
    {
        public long BucketStartMs { get; set; }

        public double? Nozzle { get; set; }

        public double? Bed { get; set; }

        public double? TargetNozzle { get; set; }

        public double? TargetBed { get; set; }

        public double? Chamber { get; set; }

        public double? TargetChamber { get; set; }

        public double? Enclosure { get; set; }
    }
}

/// <summary>A printer paired with its last-known state, which may be absent if it has never
/// connected. See <see cref="PrinterQueryService.ListPrintersWithStateForUserAsync"/>.</summary>
/// <remarks>
/// <see cref="Capabilities"/> is what the <em>caller</em> may do to this printer, not what the
/// printer allows - which is why this record is per-request rather than per-printer. It is the
/// membership narrowed by the credential's scope, the same pair <see cref="PrinterAccessService"/>
/// asks about one capability at a time, so a scoped token is never told it holds what the next
/// request would refuse it.
/// </remarks>
public sealed record PrinterWithState(
    Printer Printer,
    PrinterLiveState? LiveState,
    CapabilitySet Capabilities,
    Team? Team = null);

/// <summary>Result of <see cref="PrinterQueryService.GetPrinterStatisticsForUserAsync"/> - a
/// printer and its live state.</summary>
public sealed record PrinterStatistics(
    Printer Printer,
    PrinterLiveState? LiveState);
