using System;
using System.Collections;
using System.Linq;

using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

using Homespool.Model;
using Homespool.Model.Entities;

namespace Homespool.Data;

/// <summary>
/// The application database context.
/// </summary>
/// <remarks>
/// Derives from <see cref="IdentityDbContext{TUser,TRole,TKey}"/> rather than plain
/// <c>DbContext</c>. <c>Program.cs</c> calls <c>AddEntityFrameworkStores&lt;HomespoolDbContext&gt;()</c>,
/// which requires the context to expose the Identity entity sets — with a plain
/// <c>DbContext</c> the Identity tables are never created and user store resolution fails at
/// startup. The key type is <see cref="long"/> to match <see cref="HSUser"/>.
/// </remarks>
public class HomespoolDbContext : IdentityDbContext<HSUser, IdentityRole<long>, long>, IDataProtectionKeyContext
{
    public DbSet<Printer> Printers { get; set; }

    /// <summary>Enrolled printers' standing credentials, one row per enrolled printer. Read on the
    /// hot path of every authenticated request. Both enrolment channels converge here.</summary>
    public DbSet<PrusaConnectAuthenticationData> PrusaConnectAuthentication { get; set; }

    /// <summary>Pending code-exchange enrolments, from POST /p/register until the token is redeemed.
    /// Transient — deleted once the enrolled credential is materialised.</summary>
    public DbSet<PrusaConnectRegistration> PrusaConnectRegistrations { get; set; }

    /// <summary>Pending USB-key enrolments: a token pre-provisioned for a printer, bound to a
    /// fingerprint on first contact and then promoted to an enrolled credential.</summary>
    public DbSet<PrusaConnectProvisioning> PrusaConnectProvisionings { get; set; }

    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }

    /// <summary>Last-known state, one row per printer. Upserted; never grows.</summary>
    public DbSet<PrinterLiveState> PrinterLiveStates { get; set; }

    /// <summary>Append-only dense telemetry history. Subject to retention.</summary>
    public DbSet<TelemetrySample> TelemetrySamples { get; set; }

    /// <summary>Discrete printer events. Swept by age and by a per-printer row cap.</summary>
    public DbSet<PrinterEvent> PrinterEvents { get; set; }

    /// <summary>Last-known drive listing, one row per printer, upserted.</summary>
    public DbSet<PrinterDriveListing> PrinterDriveListings { get; set; }

    /// <summary>Last-known per-slot state. Empty for single-tool printers.</summary>
    public DbSet<PrinterLiveSlotState> PrinterLiveSlotStates { get; set; }

    /// <summary>Per-slot telemetry history. Swept by cascade when its parent sample is deleted.</summary>
    public DbSet<TelemetrySlotSample> TelemetrySlotSamples { get; set; }

    /// <summary>
    /// Per-tool fitted hardware, from <c>INFO</c>. Capability rather than telemetry - see
    /// <see cref="PrinterTool"/> for why it is not the slot state above.
    /// </summary>
    public DbSet<PrinterTool> PrinterTools { get; set; }

    /// <summary>Ownership groups. Printers belong to a team; every user has a default one.</summary>
    public DbSet<Team> Teams { get; set; }

    /// <summary>Team membership with per-team permissions. One row per user per team.</summary>
    public DbSet<TeamMember> TeamMembers { get; set; }

    /// <summary>Outstanding and spent invitations. Single-use, email-bound, expiring.</summary>
    public DbSet<Invitation> Invitations { get; set; }

    /// <summary>Personal access tokens for the app API. Read on the hot path of every bearer-
    /// authenticated request; revoking one is deleting its row.</summary>
    public DbSet<ApiToken> ApiTokens { get; set; }

    /// <summary>Signed-in browsers, one row per application cookie. Read on every cookie-authenticated
    /// request; ending a session is deleting its row.</summary>
    public DbSet<UserSession> UserSessions { get; set; }

    /// <summary>Per-account failed-attempt counts and backoffs, one row per account per action a
    /// limiter guards. Absent for an account that has not got anything wrong.</summary>
    public DbSet<UserActionAttempt> UserActionAttempts { get; set; }

    /// <summary>Index over the uploaded print files on disk. The filesystem is the truth; this exists
    /// so a queue entry can point at something a rename does not move.</summary>
    public DbSet<HSFile> Files { get; set; }

    /// <summary>Per-printer print queues. One row per queued print; cancelling is deleting it.</summary>
    public DbSet<QueuedPrint> QueuedPrints { get; set; }

    /// <summary>What the loop believes each printer's drive holds of ours, and what the printer calls
    /// it. Keyed on (file, printer), so one file queued twice transfers once.</summary>
    public DbSet<FileOnPrinter> FilesOnPrinters { get; set; }

    /// <summary>Every print, running and finished - "print history" is the feature this backs. A row
    /// with no <c>EndedAt</c> is the print happening now.</summary>
    public DbSet<PrintJob> PrintJobs { get; set; }

    /// <summary>Cameras a still can be fetched from, optionally bound to a printer. Configuration
    /// only - no image is ever stored, here or anywhere.</summary>
    public DbSet<Camera> Cameras { get; set; }

    /// <summary>Where each person has asked to be notified - one row per browser, and later per
    /// webhook. Every kind in one table, told apart by <c>Kind</c>.</summary>
    public DbSet<NotificationDestination> NotificationDestinations { get; set; }

    /// <summary>The browser subscriptions among <see cref="NotificationDestinations"/>.</summary>
    public DbSet<WebPushDestination> WebPushDestinations { get; set; }

    /// <summary>The one key pair Web Push requests are signed with. A single row.</summary>
    public DbSet<VapidKey> VapidKeys { get; set; }

    public HomespoolDbContext(DbContextOptions<HomespoolDbContext> options)
        : base(options)
    {
    }

    /// <summary>
    /// Stores every <see cref="DateTimeOffset"/> as epoch milliseconds in an INTEGER column.
    /// </summary>
    /// <remarks>
    /// Applied as a convention rather than property by property, so a timestamp added later cannot
    /// silently fall back to the untranslatable TEXT mapping. See
    /// <see cref="DateTimeOffsetToUnixMillisecondsConverter"/> for why the default mapping — and EF's
    /// own <c>DateTimeOffsetToBinaryConverter</c> — are both unusable here. This also covers
    /// Identity's own <c>LockoutEnd</c>.
    /// </remarks>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        base.ConfigureConventions(configurationBuilder);

        configurationBuilder.Properties<DateTimeOffset>()
                            .HaveConversion<DateTimeOffsetToUnixMillisecondsConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<HSUser>(entity =>
        {
            // Bounded well below Identity's own 256 because it is rendered into every page header,
            // and because it is what a person types at a sign-in prompt. Uniqueness is not configured
            // here: Identity already indexes NormalizedUserName uniquely, and declaring it again would
            // be a second index over the same values.
            entity.Property(e => e.UserName)
                  .HasMaxLength(HSUser.UsernameMaxLength);

            entity.Property(e => e.NormalizedUserName)
                  .HasMaxLength(HSUser.UsernameMaxLength);

            // The address gets the constraint the username already had. RequireUniqueEmail is on, but a
            // validator is a read before a write: two invitation accepts, or two first-run setup
            // submissions, could each find no account for the address and each create one. Sign-in,
            // password reset, confirmation resend, invite reactivation and the recipient's language all
            // resolve an address to an account and take the first row, so a duplicate makes every one of
            // them pick arbitrarily - a reset mail delivered for the account it does not reset.
            //
            // Identity's own EmailIndex is redefined rather than joined by a second one: same name, same
            // column, uniqueness added. Naming it is what makes this replace the framework's index
            // instead of adding a duplicate beside it.
            //
            // SQLite counts NULLs as distinct, so this does not bound accounts holding no address at all.
            // RequireUniqueEmail refuses an empty one on every write, and that is what covers it; the
            // index is not what stops it.
            entity.HasIndex(e => e.NormalizedEmail)
                  .IsUnique()
                  .HasDatabaseName("EmailIndex");

            // Homespool has no use for a phone number and no channel that would send to one: there is
            // no SMS two-factor provider registered, and the notification design rejected even email
            // as a channel. The properties themselves are
            // IdentityUser's and cannot be removed short of not deriving from it; ignoring them keeps
            // the columns off the table, so the application never stores a number it cannot use.
            entity.Ignore(e => e.PhoneNumber);
            entity.Ignore(e => e.PhoneNumberConfirmed);

            // The public identifier, as on Printer: looked up by the administration pages and the
            // confirmation links, so it must be unique. Deliberately not the key - Id is what every
            // Identity table and every foreign key to an account carries.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();
        });

        builder.Entity<IdentityUserPasskey<long>>(entity =>
        {
            // The framework maps this entity only when IdentityOptions.Stores.SchemaVersion says so,
            // and it reads that option from the APPLICATION'S service provider while the model is
            // being built - so a context constructed without one, which is every unit test and the
            // design-time tool, would come out without the table and nothing would say so. Mapped
            // here explicitly instead, as the framework's own block would have mapped it, so the
            // model is the same however the context was constructed. The base class's Ignore of the
            // type is undone by naming it again.
            entity.ToTable("AspNetUserPasskeys");
            entity.HasKey(e => e.CredentialId);

            // WebAuthn bounds a credential id at 1023 bytes; the framework's own limit.
            entity.Property(e => e.CredentialId)
                  .HasMaxLength(1024);

            // One JSON column for everything about the credential: public key, sign count, name, the
            // backup flags, and the raw attestation object and client data from enrolment. Nothing
            // inside it is indexed, and at one-to-tens-of-users nothing needs to be: the two screens
            // that list passkeys find them by account, and leave the attestation object and client data
            // unread. A WHERE on any of it is a schema change.
            //
            // The public key is written into that JSON as hex text, which is how SQLite's provider
            // writes any byte array there. Read back with the record it comes out right; projected on
            // its own, as the store's GetPasskeysAsync does since 10.0.16, the provider takes the hex
            // text for the bytes. The framework's own block converts it explicitly on SQLite since
            // that release, and this does the same. What is stored does not change. The comparer is
            // the one a byte array has without a converter, by content, which the converter would
            // otherwise lose.
            entity.OwnsOne(e => e.Data, data =>
            {
                data.ToJson();
                data.Property(p => p.PublicKey)
                    .HasConversion(value => Convert.ToHexString(value),
                                   value => Convert.FromHexString(value),
                                   new ValueComparer<byte[]>(
                                       (left, right) => StructuralComparisons.StructuralEqualityComparer.Equals(left, right),
                                       value => StructuralComparisons.StructuralEqualityComparer.GetHashCode(value),
                                       value => value.ToArray()));
            });

            // A deleted account takes its passkeys with it, as it takes its API tokens: a credential
            // pointing at a user id that no longer resolves guards nothing. The index serves the one
            // read there is, "this account's passkeys".
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .IsRequired()
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.UserId);
        });

        builder.Entity<Printer>(entity =>
        {
            // The public identifier used in URLs, so it is looked up on every such request and
            // must be unique. Deliberately not the primary key — see Printer.Id.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // Listing printers is always scoped to their owning team.
            entity.HasIndex(e => e.TeamId);

            // Printers belong to a team. Restrict, not cascade: deleting a team that still owns
            // printers should fail loudly rather than silently take the printers (and their
            // telemetry) with it. Team lifecycle — reassigning or blocking deletion of a team with
            // printers — is a phase-1.5 open question, not resolved by a cascade here.
            entity.HasOne(e => e.Team)
                  .WithMany()
                  .HasForeignKey(e => e.TeamId)
                  .OnDelete(DeleteBehavior.Restrict);

            // Text, like every enum column here: legible in a raw SQLite session, and the enum's
            // declaration order stops being part of the schema. One row per printer, so nothing is
            // being traded away for it.
            entity.Property(e => e.Type)
                  .HasConversion<EnumNameConverter<PrinterType>>();

            entity.Property(e => e.Status)
                  .HasConversion<EnumNameConverter<PrinterStatus>>();

            // The two user-chosen strings on this table. SQLite ignores a length on TEXT, so these
            // buy nothing at runtime today and the four writers' [StringLength] attributes are what
            // actually refuse an over-long value. They are declared because the schema is the right
            // place to state the bound, and a provider that enforces it would find it stated.
            entity.Property(e => e.Name)
                  .HasMaxLength(Printer.NameMaxLength);

            entity.Property(e => e.Location)
                  .HasMaxLength(Printer.LocationMaxLength);
        });

        builder.Entity<Camera>(entity =>
        {
            // The public identifier used in URLs, as on Printer, and looked up on every frame
            // request.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // Listing cameras is scoped to their owning team, and a printer's page asks for the
            // cameras bound to it.
            entity.HasIndex(e => e.TeamId);
            entity.HasIndex(e => e.PrinterId);

            entity.Property(e => e.Name)
                  .HasMaxLength(Camera.NameMaxLength);

            entity.Property(e => e.Source)
                  .IsRequired()
                  .HasMaxLength(Camera.SourceMaxLength);

            // The address is stored in the clear and the password beside it as ciphertext. Both
            // nullable: most cameras need no credential at all.
            entity.Property(e => e.CredentialUser)
                  .HasMaxLength(Camera.CredentialUserMaxLength);

            entity.Property(e => e.CredentialSecret)
                  .HasMaxLength(Camera.CredentialSecretMaxLength);

            // Nullable on purpose: null is "whatever the camera offers", which is the default and a
            // real answer rather than a missing one. See Camera.Resolution.
            entity.Property(e => e.Resolution)
                  .HasMaxLength(Camera.ResolutionMaxLength);

            // Same reasoning as Printer: deleting a team that still owns cameras should fail
            // loudly rather than quietly take them.
            entity.HasOne(e => e.Team)
                  .WithMany()
                  .HasForeignKey(e => e.TeamId)
                  .OnDelete(DeleteBehavior.Restrict);

            // SetNull: removing a printer unbinds its cameras and deletes none of them. Cascade was
            // the first choice and went round the camera rules - the removal needs ManagePrinter,
            // and the cascade deleted cameras without ManageCamera and released an attached device
            // that CameraService.DeleteAsync keeps for an administrator. It also never told the
            // sidecar, which is what the stream sweep exists to mop up.
            // The cost is that null on PrinterId already means "not bound to a printer", so a camera
            // unbound by a removal is indistinguishable from one left unbound on purpose - accepted:
            // it is a team's camera either way, and the team's members may remove it themselves.
            // Restrict would block deleting a printer because a camera watches it.
            entity.HasOne(e => e.Printer)
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<PrusaConnectAuthenticationData>(entity =>
        {
            // A printer is identified on the wire by its fingerprint, on every request and on
            // the WebSocket upgrade. That lookup is the hot path for every
            // connection, and two rows sharing a fingerprint would make identity ambiguous.
            //
            // Keyed on the truncated 16-character form the headers carry, not the 50-character form
            // /p/register's body carries, so both enrolment channels agree on what "the same printer"
            // means - see PrinterFingerprint.
            entity.HasIndex(e => e.FingerPrintKey)
                  .IsUnique();

            // And one credential per printer. A second row would be a second token that authenticates
            // as the printer, which nothing that replaces a credential would know to retire - so
            // replacing one deletes the old row before the new one is written, and this makes a path
            // that forgets to fail rather than add.
            entity.HasIndex(e => e.PrinterId)
                  .IsUnique();

            // The enrolled credential belongs to the printer: deleting the printer takes it with
            // it. PrinterId is required now (enrolled means a printer exists), so this is a required
            // relationship — cascade is the natural, and EF's default, behaviour for one.
            entity.HasOne(e => e.Printer)
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PrusaConnectRegistration>(entity =>
        {
            // Deliberately NOT unique: every POST /p/register gets a row and a code of its own, so
            // several can be pending for one fingerprint at once - the printer's, an abandoned attempt
            // of its own, a stranger's. GetPrinterCode reads them by fingerprint to hold its cap, and
            // GetToken to clear the siblings of the one that was redeemed; the index serves both.
            // Distinct from the enrolled table's fingerprint index - a re-registering printer holds
            // pending rows here and an enrolled row there, in different tables.
            entity.HasIndex(e => e.FingerPrint);

            // The poll (GET /p/register) looks the row up by code. Deliberately NOT unique: a
            // collision should surface as SingleOrDefaultAsync throwing rather than being impossible.
            // At 10 Crockford base32 characters that is 2^50, against at most a handful of codes
            // pending at once, so it will not happen - but "will not" is the reason to let it throw
            // rather than the reason to make it unrepresentable.
            entity.HasIndex(e => e.TemporaryCode);

            // Nullable FK: the printer does not exist until a user claims the code. Cascade so a
            // deleted printer takes any pending registration referencing it along.
            entity.HasOne(e => e.Printer)
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PrusaConnectProvisioning>(entity =>
        {
            // One outstanding provisioning token per printer; regenerate overwrites it in place. A
            // row exists only while unbound — first contact promotes it into the enrolled table and
            // deletes it — so no fingerprint or status column is needed here.
            entity.HasIndex(e => e.PrinterId)
                  .IsUnique();

            entity.HasOne(e => e.Printer)
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // The five tables the telemetry stream writes. Shared with TelemetryDbContext, which is what
        // actually reads and writes them - this context keeps mapping them because it owns the schema
        // and the migration, whichever database the rows end up living in.
        TelemetryModel.Configure(builder, withPrinterForeignKeys: true);

        builder.Entity<PrinterDriveListing>(entity =>
        {
            // 1:1 with Printer sharing the primary key, on PrinterLiveState's precedent above and
            // for the same reason: this is a snapshot upserted per printer, not a history.
            entity.HasOne<Printer>()
                  .WithOne()
                  .HasForeignKey<PrinterDriveListing>(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PrinterTool>(entity =>
        {
            // Natural composite key, like the slot state above: one row per printer per tool, which
            // is what makes each INFO an upsert rather than a delete-and-reinsert.
            entity.HasKey(e => new { e.PrinterId, e.ToolNumber });

            // Hangs off the printer rather than off PrinterLiveState, because this is a fact about
            // the machine and outlives any particular connection - a printer that has never sent
            // telemetry can still have reported its tools.
            entity.HasOne<Printer>()
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Team>(entity =>
        {
            // The public identifier, as on Printer: the team pickers and the API name a team by it.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();
        });

        builder.Entity<TeamMember>(entity =>
        {
            // One row per user per team.
            entity.HasKey(e => new { e.TeamId, e.UserId });

            // Required with an empty default rather than nullable: "grants nothing" is a real and
            // frequent state, and having two spellings of it - "" and NULL - would mean every reader
            // handling both. CapabilitySet.Parse treats them alike anyway; this stops the second one
            // ever being written.
            entity.Property(e => e.Capabilities)
                  .IsRequired()
                  .HasMaxLength(TeamMember.CapabilitiesMaxLength)
                  .HasDefaultValue(string.Empty);

            entity.HasOne(e => e.Team)
                  .WithMany(e => e.Members)
                  .HasForeignKey(e => e.TeamId)
                  .OnDelete(DeleteBehavior.Cascade);

            // "A user must have exactly one default team" enforced in the database rather than in
            // application code, which cannot make it atomic. SQLite honours partial indexes, so the
            // uniqueness applies only to the rows where IsDefault is set: a user has any number of
            // non-default memberships but at most one default. EF emits the WHERE clause from
            // HasFilter; the column name is the raw SQL identifier, so it is "IsDefault", not the
            // CLR property path.
            entity.HasIndex(e => e.UserId)
                  .IsUnique()
                  .HasFilter("\"IsDefault\"");
        });

        builder.Entity<Invitation>(entity =>
        {
            // Accept looks the invite up by the hash of the presented token, so that lookup must be
            // indexed and cannot collide. Two invites sharing a hash would make acceptance ambiguous.
            entity.HasIndex(e => e.HashedToken)
                  .IsUnique();

            // The public identifier the accept link and the revoke button carry, as on Printer.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // Text, like every enum column here, and no default. Every invitation is written with
            // its type, so a default would only ever speak for a row nobody gave one - and EF would
            // write it in place of Undefined, making an unset type a signup. Rows in a table that
            // predates the column have no honest value either: a recovery among them is not one.
            entity.Property(e => e.Type)
                  .HasConversion<EnumNameConverter<InvitationType>>();

            // A nullable team target: null invites mint a new account with its own default team,
            // non-null ones join an existing team. Restrict so an invite cannot outlive its target
            // team silently — a dangling team id would send accept down the wrong branch.
            entity.HasOne(e => e.Team)
                  .WithMany()
                  .HasForeignKey(e => e.TeamId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ApiToken>(entity =>
        {
            // The whole scheme rests on this index: authentication hashes the presented secret and
            // looks the row up by it, so finding a row IS verifying the credential. Unique because two
            // rows sharing a hash would make "who is this" ambiguous — and, since the hash is
            // unsalted SHA-384 of 32 random bytes, a collision means the same secret was issued twice,
            // which the index turns into a failed insert rather than a silent ambiguity.
            entity.HasIndex(e => e.TokenHash)
                  .IsUnique();

            // The public identifier the revoke button carries, as on Printer. Names a token; the hash
            // above is what authenticates one.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // The management page lists a person's own tokens, and nothing ever lists them all.
            entity.HasIndex(e => e.UserId);

            entity.Property(e => e.Name)
                  .HasMaxLength(ApiToken.NameMaxLength);

            // Cascade: a deleted account takes its credentials with it. Leaving them would leave live
            // bearer tokens pointing at a user id that no longer resolves.
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<UserSession>(entity =>
        {
            // Every cookie-authenticated request looks its session up by this, and finding the row IS
            // verifying the cookie's secret, as for ApiTokens.TokenHash. Unique for the same reason.
            entity.HasIndex(e => e.SecretHash)
                  .IsUnique();

            // What a revoke names, since Id counts up.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // Listing and revoking an account's sessions.
            entity.HasIndex(e => e.UserId);

            // WebAuthn bounds a credential id at 1023 bytes; the passkey table's own limit.
            entity.Property(e => e.PasskeyCredentialId)
                  .HasMaxLength(1024);

            // Cascade: a session outliving its account would sign in a user id that no longer resolves.
            // Deliberately no foreign key to the passkey: a removed passkey ends its sessions through the
            // liveness check, which the sweep then tidies, rather than by the database deleting rows
            // underneath a request that has just read one.
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<UserActionAttempt>(entity =>
        {
            // The only read there is: this account's standing against this action. Unique, because
            // two rows for one pair would mean two disagreeing counters and a limiter that believes
            // whichever it happened to load.
            entity.HasIndex(e => new { e.UserId, e.Action })
                  .IsUnique();

            // Text, like every other enum column here: legible in a raw SQLite session, and the
            // enum's declaration order stops being part of the schema.
            entity.Property(e => e.Action)
                  .HasConversion<EnumNameConverter<LimitedAction>>();

            // Cascade: a counter that outlived its account guards nothing and would keep a name
            // attached to a row nobody can reach.
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<HSFile>(entity =>
        {
            // The natural key: a user's files are unique by name within each store, which is what
            // makes the name the identity and rename a first-class verb. The type is part of it
            // because the stores are separate namespaces - a .bbf copied by hand into somebody's
            // print directory is a different file from the firmware image of the same name, and
            // without the type here the reconciler's row for it would collide with the image's.
            entity.HasIndex(e => new { e.UserId, e.Type, e.Name })
                  .IsUnique();

            // NOCASE so the uniqueness leans the way UserFileStore resolves a name - it compares
            // case-insensitively on purpose, because macOS folds case, Linux does not, and the
            // printer's FAT32 would collide the two at /usb/ regardless.
            //
            // A backstop only, and never asked whether two names are the same. SQLite's NOCASE folds
            // ASCII only, while the store uses OrdinalIgnoreCase across all of Unicode, and no
            // collation SQLite offers agrees with it - so the code matches rows to files in .NET and
            // fetches a row by the exact spelling it holds. What this index refuses is a subset of
            // what the store refuses, so it can never refuse a pair the store allows.
            entity.Property(e => e.Name)
                  .UseCollation("NOCASE");

            // Text, like every other small vocabulary here: a row of this column is only ever read
            // by somebody working out why a file was or was not checked.
            entity.Property(e => e.MetadataState)
                  .HasConversion<EnumNameConverter<PrintFileMetadataState>>();

            // Text for the same reason, and because every query over a user's files filters on it:
            // somebody reading those queries' rows by hand should see the word they filter for.
            entity.Property(e => e.Type)
                  .HasConversion<EnumNameConverter<FileType>>();

            // A firmware image is its signed digest, whoever uploaded it - one row per image, shared by
            // every printer it fits. Unique here so two first uploads racing cannot both insert; the
            // store answers the one that lost with the row that won. Firmware rows only: two people may
            // each have the same print file, under one digest and two rows.
            entity.HasIndex(e => e.Digest, "IX_Files_FirmwareDigest")
                  .IsUnique()
                  .HasFilter("\"Type\" = 'PrusaFirmware'");

            // A deleted account takes its file index with it. The bytes on disk are a separate
            // question and nothing here deletes them - which is why the startup reconcile skips a
            // directory whose user no longer exists rather than re-inserting rows that cannot satisfy
            // this constraint.
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<QueuedPrint>(entity =>
        {
            // The queue read, and the only one there is: this printer's entries, in order.
            entity.HasIndex(e => new { e.PrinterId, e.Position });

            // The public handle, looked up on every move/cancel - the Printer.Uuid arrangement.
            // Unique here and deliberately NOT on PrintJobs: an entry is one intention, but one
            // intention can leave several history rows (a full-drive hold writes a Failed row while
            // the entry stays queued), so uniqueness holds only on this side of the handoff.
            entity.HasIndex(e => e.PrintUuid)
                  .IsUnique();

            // A deleted printer takes its queue with it. There is no meaning left in an entry whose
            // printer is gone, and unlike telemetry it is not history worth keeping.
            //
            // Navigation-less, like PrintJob and for the same reason - see QueuedPrint.PrinterId. The
            // relationship is unchanged; only the slot fix-up used to write into is gone.
            entity.HasOne<Printer>()
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Restrict, deliberately, and this is the one delete rule worth arguing for: cascading
            // here would let deleting a file silently cancel a print somebody else had queued.
            // The printer's own copy of a file follows the same rule - delete only when no queued
            // print still wants it - and the same instinct applies to ours.
            // PrintFileCatalog turns the resulting failure into a sentence rather than an exception.
            entity.HasOne(e => e.File)
                  .WithMany(e => e.QueuedPrints)
                  .HasForeignKey(e => e.FileId)
                  .OnDelete(DeleteBehavior.Restrict);

            // QueuedByUserId deliberately has no foreign key. It records who asked - the same
            // "a record, not a pointer" treatment history rows get - and an FK here
            // would add a second cascade path into a table HSFile already cascades from, for no
            // reader that needs the join.
        });

        builder.Entity<FileOnPrinter>(entity =>
        {
            // One row per (file, printer): the whole point is that a file queued twice on one printer
            // transfers once, which a second row would defeat.
            entity.HasIndex(e => new { e.PrinterId, e.FileId })
                  .IsUnique();

            // Navigation-less, as QueuedPrint above.
            entity.HasOne<Printer>()
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Cascade, unlike QueuedPrint's Restrict on the same table. This row is knowledge about
            // somebody else's drive rather than an intention of ours, so there is nothing here to
            // protect a person from losing - and the bytes it describes are findable again through
            // the printer's own storage listing, which the queue relies on for exactly this.
            entity.HasOne(e => e.File)
                  .WithMany()
                  .HasForeignKey(e => e.FileId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Stored as text, like PrintJob.State below. This column is null on nearly every row and
            // non-null only while something is wrong - so every value of it that anybody ever reads
            // is read while working out why a printer stopped, which is precisely when an integer is
            // worth least. Also immune to the enum being reordered, which matters more here than for
            // Events or PrinterStatus: nothing outside this repository pins the order.
            entity.Property(e => e.HoldReason)
                  .HasConversion<EnumNameConverter<PrintHoldReason>>();

            // SQLite does not enforce either length; the writer truncates to them, and these record
            // the bound where the schema is read.
            entity.Property(e => e.TransferRefusalCode)
                  .HasMaxLength(FileOnPrinter.TransferRefusalCodeMaxLength);
            entity.Property(e => e.TransferRefusalReason)
                  .HasMaxLength(FileOnPrinter.TransferRefusalReasonMaxLength);
            entity.Property(e => e.StartRefusalReason)
                  .HasMaxLength(FileOnPrinter.TransferRefusalReasonMaxLength);
        });

        builder.Entity<PrintJob>(entity =>
        {
            // "What did this printer print, most recently first" is the only question history asks.
            entity.HasIndex(e => new { e.PrinterId, e.StartedAt });

            // Non-unique on purpose - see QueuedPrint's PrintUuid index for why one handle may find
            // several rows here. "What became of my enqueue" is the lookup this serves.
            entity.HasIndex(e => e.PrintUuid);

            // "Which prints ended since I last looked", across every printer, asked every few seconds
            // by NotificationWatcher. History is never trimmed, so without this each look reads all of
            // it.
            entity.HasIndex(e => e.EndedAt);

            // At most one active print per printer, enforced in the database because application code
            // cannot make it atomic - the same partial-index trick TeamMember uses for "exactly one
            // default team per user". Worth having for a reason this branch demonstrated: the
            // overlapping-pass defect was found by a unique index doing precisely this job, so two
            // prints started on one printer should be a failed insert rather than two rows nobody
            // notices.
            //
            // The filter is raw SQL, so the column name is the database's rather than the CLR
            // property path.
            entity.HasIndex(e => e.PrinterId)
                  .IsUnique()
                  .HasFilter("\"EndedAt\" IS NULL");

            // Navigation-less, like PrinterEvent and TelemetrySample: see PrintJob.PrinterId.
            entity.HasOne<Printer>()
                  .WithMany()
                  .HasForeignKey(e => e.PrinterId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Stored as text, like PrinterEvent.EventType: readable in a raw SQLite session and immune
            // to the enum being reordered. History is low-volume, so the bytes saved do not matter.
            entity.Property(e => e.State)
                  .HasConversion<EnumNameConverter<PrintState>>();

            // By name, as FileOnPrinter.HoldReason is, and for the same reasons.
            entity.Property(e => e.HoldReason)
                  .HasConversion<EnumNameConverter<PrintHoldReason>>();

            // No foreign key to HSFile, deliberately: this records a name and a digest rather than
            // pointing at a row, so a renamed or deleted file leaves history intact. See PrintJob.

            // Nor to HSUser, for QueuedByUserId or StoppedByUserId - but for a different reason than
            // the one above, and the difference is worth keeping straight. Those two are genuinely
            // pointers rather than copied values, so "a record, not a pointer" does not carry here.
            // What carries is that an account is never hard deleted (Henrik, 2026-08-03: deactivate,
            // do not delete, or history starts losing its subjects), so neither column can dangle.
            //
            // And no delete behaviour would be right if one ever were: cascade erases the history,
            // restrict blocks the deletion, and set-null is the worst of the three on StoppedByUserId,
            // where null already means "stopped at the panel" and nulling it would rewrite what
            // happened rather than admit the account is gone.
        });

        builder.Entity<NotificationDestination>(entity =>
        {
            // Table-per-hierarchy on Kind, stored as text like every enum column here. A new kind of
            // destination is a subclass and a HasValue line; the rows already here are untouched.
            entity.Property(e => e.Kind)
                  .HasConversion<EnumNameConverter<NotificationChannelKind>>();

            entity.HasDiscriminator(e => e.Kind)
                  .HasValue<WebPushDestination>(NotificationChannelKind.WebPush);

            // What the remove and test buttons carry, as on ApiToken.
            entity.HasIndex(e => e.Uuid)
                  .IsUnique();

            // The settings page lists a person's own, and delivery reads a recipient's.
            entity.HasIndex(e => e.UserId);

            entity.Property(e => e.Name)
                  .HasMaxLength(NotificationDestination.NameMaxLength);

            // A default so the column can be added to a table already holding rows - ALTER TABLE
            // cannot add a NOT NULL column without one, and an appliance upgrades in place. Zero is
            // also the CLR default, so an insert that leaves it alone means the same either way.
            entity.Property(e => e.ConsecutiveRefusals)
                  .HasDefaultValue(0);

            // Cascade: a destination outliving its account would be somewhere to tell nobody.
            entity.HasOne<HSUser>()
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<WebPushDestination>(entity =>
        {
            // One row per subscription, because a subscription is one browser profile, and it stays with
            // the account that stored it: another posting the same endpoint is refused rather than
            // given it or a second row, since either would make us send to a browser that is not
            // theirs. SQLite counts NULLs as distinct, so the other kinds' rows, which have no
            // endpoint, do not collide here.
            entity.HasIndex(e => e.Endpoint)
                  .IsUnique();

            entity.Property(e => e.Endpoint)
                  .HasMaxLength(WebPushDestination.EndpointMaxLength);

            entity.Property(e => e.P256dh)
                  .HasMaxLength(WebPushDestination.P256dhMaxLength);

            entity.Property(e => e.Auth)
                  .HasMaxLength(WebPushDestination.AuthMaxLength);
        });

        builder.Entity<VapidKey>(entity =>
        {
            // A single row with a fixed key, so "mint it if it is missing" can race only into a failed
            // insert rather than into two keys, one of which every subscription was not made with.
            entity.Property(e => e.Id)
                  .ValueGeneratedNever();

            entity.Property(e => e.PublicKey)
                  .HasMaxLength(VapidKey.PublicKeyMaxLength);

            entity.Property(e => e.PrivateKeySecret)
                  .HasMaxLength(VapidKey.PrivateKeySecretMaxLength);
        });
    }
}
