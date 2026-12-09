using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Homespool.Host.PrusaConnect.DTO;
using Homespool.Host.PrusaConnect.DTO.App;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.Telemetry;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// The Prusa Connect edge's conversion into the neutral telemetry currency - the merge-policy
/// sibling of <see cref="PrusaEventWireMapping"/>, and the one place this protocol's presence
/// semantics are stated. What used to be spread between the merger and the writer is three rules,
/// each now a visible choice of <see cref="Field{T}"/> spelling: most fields <b>coalesce</b> (the
/// wire omits what has not changed, so null maps to absent); the <b>job block clears as a unit</b>
/// when wholly absent, because firmware guards it with <c>if (params.has_job)</c> and absence is
/// its own boolean on the wire (the 99%-forever fix); and the
/// <b>chamber/enclosure/slot blocks are atomic</b> - firmware renders each whole or not at all, so
/// a present block overwrites every field in it.
/// </summary>
public static class PrusaTelemetryMapping
{
    private const string RedactedMarker = "[redacted]";

    /// <summary>
    /// Every field a <c>FILE_INFO</c>'s <c>data</c> carries that <b>firmware itself renders</b>. Read
    /// straight off render.cpp:466-498 at the pinned ref, where the branch is six fixed fields plus
    /// one variant chunk - and the variant's only non-gcode alternative is the directory listing,
    /// hence <c>children</c> and <c>file_count</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An allowlist, not a blacklist, and the asymmetry is the whole argument - see
    /// <see cref="FormatPayload"/>. Note <c>preview</c> is firmware-rendered and still absent: it is
    /// the one field firmware produces that is pure gcode content.
    /// </para>
    /// <para>
    /// <b><c>children</c> is the second such exclusion, since 2026-08-26</b>, on different grounds:
    /// it is a <i>snapshot</i>, wholly superseded by the next listing, and an append-only table
    /// cannot express that. It is lifted out to <c>PrinterDriveListing</c> by
    /// <see cref="ToDriveListing"/> instead. Being firmware-rendered was never sufficient reason to
    /// store something here; <c>preview</c> settled that first. <c>file_count</c> stays, so the event
    /// still records that a listing arrived and how big it was.
    /// </para>
    /// </remarks>
    private static readonly string[] FirmwareRenderedFileInfoFields =
        ["size", "m_timestamp", "read_only", "display_name", "type", "path", "file_count"];

    /// <summary>
    /// What one stored payload may cost. Nothing firmware sends comes close: the largest payload in
    /// Prusa's own <c>render-fixtures.json</c> is 450 bytes, and both <c>FILE_INFO</c> shapes reduce
    /// to about 175 once <c>children</c> is lifted out.
    /// </summary>
    /// <remarks>
    /// <b>A flat cap is only correct because no event type has a legitimately large payload any
    /// more</b> - which is what removing <c>children</c> bought, and why the two changes arrived
    /// together. The bound that matters is the rate: a printer is authenticated but not trusted, and
    /// at the transport's 1200/min a megabyte apiece is a disk-fill primitive no retention window
    /// survives.
    /// </remarks>
    internal const int MaxPayloadBytes = 4096;

    /// <summary>
    /// Every <c>INFO</c> field masked before the payload reaches a row, as a dotted path from the
    /// object's root. See <see cref="RedactCredentials"/> for why this is a blacklist where its
    /// neighbour above is an allowlist.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Paths, not bare names</b>, so a same-named field elsewhere in the object is not redacted by
    /// accident - and because two of these are nested and a flat match would never have reached them.
    /// </para>
    /// <para>
    /// <b><c>api_key</c> is the credential</b>: the printer's PrusaLink password, which with the
    /// address beside it grants full authenticated access to its HTTP API. That one is the security
    /// fix. Two are privacy: <b>an SSID can leak where someone lives</b> - user-authored free text
    /// naming a home, searchable in public wardriving databases in a way a printer serial is not.
    /// </para>
    /// <para>
    /// <b><c>fingerprint</c> is this server's own key</b> - corrected 2026-09-03, having been kept
    /// until then on the reasoning that it is not a bearer credential. It is not, but it is the one
    /// value <c>POST /p/register</c> accepts anonymously to hand back an enrolled printer's pending
    /// code, and it cannot be derived from anything visible off the printer: firmware hashes the
    /// SoC's unique id into it along with the MAC and the serial. So the only way anyone but the
    /// printer learns it is from somewhere it was written down, and this row was that place, readable
    /// by anyone who could view the printer's events. Nothing renders it; the auth handler reads its
    /// own column. <c>sn</c> stays: it is printed on the machine, and it is what a support
    /// conversation quotes.
    /// </para>
    /// <para>
    /// <b>Limit worth knowing:</b> matching descends into nested <i>objects</i> but not into arrays,
    /// so a field inside <c>storages[]</c> could not be named here today. Nothing in <c>INFO</c> needs
    /// it; if that changes, <see cref="RedactCredentials"/> is where it changes.
    /// </para>
    /// </remarks>
    private static readonly string[] RedactedInfoFields =
        ["api_key", "fingerprint", "network_info.wifi_ssid", "network_info.wifi_mac"];

    /// <summary>
    /// The neutral update one wire telemetry message amounts to - every presence decision this
    /// protocol makes, made here and nowhere downstream.
    /// </summary>
    public static TelemetryUpdate ToUpdate(TelemetryDTO telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        // Firmware guards the whole block with if (params.has_job): the five fields arrive together
        // or not at all, and absence is firmware's own statement that there is no job. Keyed on the
        // whole block rather than any one field, so nothing depends on which firmware renders first.
        bool hasJob = telemetry.JobId is not null ||
                      telemetry.Progress is not null ||
                      telemetry.TimePrinting is not null ||
                      telemetry.TimeRemaining is not null ||
                      telemetry.TimeToFilamentChange is not null;

        TelemetryUpdate update = new()
        {
            Status = PrinterStatusExtensions.ParseWireState(telemetry.Status),

            JobId = hasJob ? telemetry.JobId : Field<int?>.Null,
            Progress = hasJob ? telemetry.Progress : Field<int?>.Null,
            TimePrinting = hasJob ? telemetry.TimePrinting : Field<int?>.Null,
            TimeRemaining = hasJob ? telemetry.TimeRemaining : Field<int?>.Null,
            TimeToFilamentChange = hasJob ? telemetry.TimeToFilamentChange : Field<int?>.Null,

            ExtruderFan = telemetry.ExtruderFan,
            PrintFan = telemetry.PrintFan,
            FilamentUsed = telemetry.FilamentUsed,
            NozzleTemperature = telemetry.NozzleTemperature,
            BedTemperature = telemetry.BedTemperature,
            TargetNozzleTemperature = telemetry.TargetNozzleTemperature,
            TargetBedTemperature = telemetry.TargetBedTemperature,
            Speed = telemetry.Speed,
            Flow = telemetry.Flow,
            Material = MaterialField(telemetry.Material),
            XAxis = telemetry.XAxis,
            YAxis = telemetry.YAxis,
            ZAxis = telemetry.ZAxis,
            HeatbreakTemperature = telemetry.HeatbreakTemperature,
            PsuTemperature = telemetry.PsuTemperature,
            AmbientTemperature = telemetry.AmbientTemperature,
            ExtruderFilamentSensorStatus = Reported(telemetry.ExtruderFilamentSensorStatus,
                                                    PrusaConnectConstants.FilamentSensorStatusMaxLength),
            RemoteFilamentSensorStatus = Reported(telemetry.RemoteFilamentSensorStatus,
                                                  PrusaConnectConstants.FilamentSensorStatusMaxLength),
        };

        ChamberTelemetryDTO? chamber = telemetry.Chamber;

        if (chamber is not null)
        {
            update = update with
            {
                ChamberTemperature = Field<float?>.Of(chamber.Temperature),
                ChamberTargetTemperature = Field<int?>.Of(chamber.TargetTemperature),
                ChamberFan1Rpm = Field<int?>.Of(chamber.Fan1Speed),
                ChamberFan2Rpm = Field<int?>.Of(chamber.Fan2Speed),
                ChamberFanPwmTarget = Field<int?>.Of(chamber.FanPwmTarget),
                ChamberLedIntensity = Field<int?>.Of(chamber.LedIntensity),
            };
        }

        EnclosureTelemetryDTO? enclosure = telemetry.Enclosure;

        if (enclosure is not null)
        {
            update = update with
            {
                EnclosureTemperature = Field<int?>.Of(enclosure.Temperature),
                EnclosureFanRpm = Field<int?>.Of(enclosure.FanSpeed),
                EnclosureTimeInUse = Field<int?>.Of(enclosure.TimeIsUse),
            };
        }

        SlotsTelemetryDTO? slot = telemetry.Slot;

        if (slot is not null)
        {
            // Active is always present when the block is, but MmuState/MmuCommand are MMU-only - an
            // XL sends the block (tool changer, >1 tool) without ever populating those two, so they
            // coalesce rather than overwrite.
            update = update with
            {
                ActiveSlot = Field<int?>.Of(slot.Active),
                MmuState = slot.MmuState,
                MmuCommand = Reported(slot.MmuCommand, PrusaConnectConstants.MmuCommandMaxLength),
                Slots = ToSlotUpdates(slot),
            };
        }

        return update;
    }

    /// <summary>
    /// The neutral record one wire event amounts to. <paramref name="identity"/> is the parsed
    /// <c>INFO</c> data where the dispatcher extracted one - parsed there rather than here because
    /// unknown-field accounting and the malformed-data log belong to the component that owns them.
    /// </summary>
    public static PrinterEventRecord ToRecord(EventDTO eventDto, PrinterIdentityUpdate? identity)
    {
        ArgumentNullException.ThrowIfNull(eventDto);

        return new PrinterEventRecord
        {
            EventType = eventDto.EventType,

            // Byte-identical to what arrived, because the table is bijective and an event with an
            // unknown word was dropped before it was parsed - see PrusaEventWireMapping's remarks.
            WireType = PrusaEventWireMapping.Format(eventDto.EventType),
            Status = PrinterStatusExtensions.ParseWireState(eventDto.Status),
            JobId = eventDto.JobId,
            CommandId = eventDto.CommandId,
            Reason = Reported(eventDto.Reason, PrusaConnectConstants.ReasonMaxLength),
            Payload = FormatPayload(eventDto),
            Identity = identity,
            DriveListing = ToDriveListing(eventDto),
            Attention = ToAttention(eventDto),
            Cancellable = ToCancellable(eventDto),
        };
    }

    /// <summary>
    /// The plate's cancellable objects a <c>CANCELABLE_CHANGED</c> reports, or null when the event is
    /// another kind or its <c>data</c> cannot be read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Firmware renders one entry per object, ids ascending from zero</b>
    /// (<c>render.cpp:580-590</c> at <c>v6.10.1</c>), so the entry count is the object count and an id
    /// outside it is not something firmware sends.
    /// </para>
    /// <para>
    /// <b>All or nothing</b>, unlike <c>ToAttention</c>'s per-field leniency. The update replaces the
    /// stored set, so reading the parts that parse would store a set the printer never reported -
    /// and it could read an object as not cancelled when it is. A null keeps whatever was stored,
    /// which is at worst out of date rather than invented.
    /// </para>
    /// </remarks>
    private static PrinterCancellableUpdate? ToCancellable(EventDTO dto)
    {
        if (dto.EventType != Model.PrinterEventType.CancelableChanged ||
            dto.Data is not { ValueKind: JsonValueKind.Object } element ||
            !element.TryGetProperty("objects", out JsonElement objects) ||
            objects.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int count = objects.GetArrayLength();

        if (count > PrusaConnectConstants.MaxCancellableObjects)
        {
            return null;
        }

        List<int> cancelled = [];

        foreach (JsonElement entry in objects.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("id", out JsonElement idElement) ||
                idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt32(out int id) ||
                id < 0 || id >= count ||
                !entry.TryGetProperty("canceled", out JsonElement cancelledElement) ||
                cancelledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            if (cancelledElement.GetBoolean())
            {
                cancelled.Add(id);
            }
        }

        return new PrinterCancellableUpdate(count, cancelled);
    }

    /// <summary>
    /// The reason a <c>STATE_CHANGED</c> gives for the printer waiting - the code it reported, and
    /// its own words where it volunteered any.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only for state changes, and for every state change.</b> Returning null on a state change
    /// that carries no dialog is what clears a stored reason: firmware re-sends this event
    /// throughout an attention and again when it ends, so "the latest state change" is a reliable
    /// account of whether the printer is still waiting and why.
    /// </para>
    /// <para>
    /// <b>The code is parsed rather than kept as text</b>, because it is a number that firmware
    /// zero-pads to five digits. A code that will not parse is dropped rather than stored as
    /// something unreadable - the event's payload keeps the original either way.
    /// </para>
    /// </remarks>
    private static PrinterAttentionUpdate? ToAttention(EventDTO dto)
    {
        if (dto.EventType != Model.PrinterEventType.StateChanged ||
            dto.Data is not { ValueKind: JsonValueKind.Object } element)
        {
            return null;
        }

        int? code = null;

        if (element.TryGetProperty("code", out JsonElement codeElement) &&
            codeElement.ValueKind == JsonValueKind.String &&
            int.TryParse(codeElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out int parsed))
        {
            code = parsed;
        }

        string? text = Trimmed(element, "text") ?? Trimmed(element, "title");

        return code is null && text is null ? null : new PrinterAttentionUpdate(code, text);
    }

    /// <summary>
    /// A string property with whitespace treated as absence, this wire's usual rule - and one longer
    /// than <see cref="PrusaConnectConstants.AttentionTextMaxLength"/> likewise, so the code beside it
    /// is still kept.
    /// </summary>
    private static string? Trimmed(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? text = value.GetString()?.Trim();

        return Reported(text, PrusaConnectConstants.AttentionTextMaxLength);
    }

    /// <summary>
    /// The identity update an <c>INFO</c>'s parsed data amounts to, with this wire's absence rules
    /// applied: whitespace is unreported, a zero nozzle is unreported (a literal 0.0 mm nozzle does
    /// not exist), an over-length string is unreported, and a missing MMU block is "firmware without
    /// MMU support", which must map to null rather than false so a partial <c>INFO</c> cannot clear
    /// a stored true.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is where the length bounds on <see cref="InfoEventDataDTO"/> are applied</b>, because
    /// it is the one point both transports converge on - the websocket dispatcher and the HTTP
    /// <c>/p/events</c> ingest reach it alike, and so does the answer to a <c>SendInfo</c> we asked
    /// for, which comes back as an ordinary <c>INFO</c> event. Neither transport model-binds the DTO,
    /// so an attribute on it would be inert.
    /// </para>
    /// <para>
    /// <b>Over-length reads as unreported rather than truncated, and the difference is the point.</b>
    /// A truncated version string is a claim the printer never made, and it would be stored as
    /// though it had - where leaving the field out keeps whatever the printer last said that was
    /// within bounds. It follows the rule the rest of this method already holds, and the one
    /// <c>ToToolUpdates</c> holds for a tool key that is not a number: one nonsense field costs that
    /// field, never the rest of the <c>INFO</c>.
    /// </para>
    /// <para>
    /// <b>These bounds are not a defence against markup.</b> The stored string is rendered as text
    /// because every view encodes it; a cap only stops an unbounded column being written on every
    /// <c>INFO</c>, which is a storage question. A payload that matters is far shorter than any of
    /// these numbers.
    /// </para>
    /// </remarks>
    public static PrinterIdentityUpdate ToIdentity(InfoEventDataDTO info)
    {
        ArgumentNullException.ThrowIfNull(info);

        // Firmware 8.0 moved the nozzle, the MMU and every tool into the typed tools object, keyed
        // 0-based; read there, they come out numbered as the flat shape numbered them.
        bool typed = TypedToolReporting.IsTyped(info);
        float? nozzle = typed ? TypedToolReporting.NozzleDiameter(info.Tools) : info.NozzleDiameter;

        return new PrinterIdentityUpdate(
            Reported(info.Firmware, PrusaConnectConstants.FirmwareMaxLength),
            Reported(info.PrinterType, PrusaConnectConstants.PrinterTypeMaxLength),
            nozzle is > 0 ? nozzle : null,
            typed ? TypedToolReporting.HasMmu(info.Tools) : info.Mmu?.Enabled,
            Reported(info.SerialNumber, PrusaConnectConstants.SerialNumberMaxLength),
            typed ? TypedToolReporting.ToToolUpdates(info.Tools) : ToToolUpdates(info.Tools));
    }

    /// <summary>
    /// One string as this wire reports it, or null where it reported nothing usable - blank, or
    /// longer than <paramref name="maximum"/>.
    /// </summary>
    /// <remarks>
    /// <b>The string is passed on exactly as it arrived</b>, as it always has been here - the bound
    /// is a check on what the printer sent, not a normalisation of it.
    /// </remarks>
    private static string? Reported(string? stated, int maximum)
    {
        return string.IsNullOrWhiteSpace(stated) || stated.Length > maximum ? null : stated;
    }

    /// <summary>
    /// The <c>material</c> cell, with firmware's no-filament sentinel turned into an authoritative
    /// empty rather than a material name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Three cases and one refusal, and conflating any two of the cases is a bug</b>:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>Field omitted</b> (null here, since firmware never sends <c>material: null</c>) - the
    /// message said nothing, so keep last-known: <see cref="Field{T}.Absent"/>.
    /// </description></item>
    /// <item><description>
    /// <b><c>"---"</c></b> - the message said <em>there is no filament</em>, which is a statement
    /// rather than a silence: <see cref="Field{T}.Null"/>, present with a null value.
    /// </description></item>
    /// <item><description><b>A name</b> - present, that value.</description></item>
    /// <item><description>
    /// <b>Longer than <see cref="PrusaConnectConstants.MaterialMaxLength"/></b> - nothing usable was
    /// said, so it is the first case again and last-known stands.
    /// </description></item>
    /// </list>
    /// <para>
    /// <b>The trap is the middle one, and the implicit conversion walks straight into it.</b>
    /// <c>Field&lt;T&gt;</c>'s <c>string?</c> operator maps null to <em>Absent</em> - the coalesce
    /// idiom, and right for every field where absence carries no meaning. Stripping the sentinel to
    /// null and letting that conversion run would make "the filament is gone" indistinguishable
    /// from "the message didn't mention it", so <see cref="Telemetry.PrinterLiveStateMerger"/> would
    /// keep the old material for ever: unload PLA, and the page goes on saying PLA.
    /// </para>
    /// </remarks>
    private static Field<string?> MaterialField(string? reported)
    {
        if (reported is null || reported.Length > PrusaConnectConstants.MaterialMaxLength)
        {
            return Field<string?>.Absent;
        }

        return LoadedFilament.Of(reported) is string material ? Field<string?>.Of(material) : Field<string?>.Null;
    }

    /// <summary>
    /// A slot's or a tool's <c>material</c>, where an over-length name reads as none reported. These
    /// blocks are atomic, so there is no last-known to fall back on as the flat field has.
    /// </summary>
    internal static string? BlockMaterial(string? reported)
    {
        return reported is { Length: > PrusaConnectConstants.MaterialMaxLength } ? null : LoadedFilament.Of(reported);
    }

    /// <summary>
    /// Whether <paramref name="key"/> names a slot the wire can describe and this message has not
    /// already described.
    /// </summary>
    /// <remarks>
    /// <b>Once per number, because a number has more than one spelling.</b> <c>1</c>, <c>01</c> and
    /// <c>+1</c> all parse to the same slot, so a range check alone would still let one message
    /// carry as many entries as it has bytes for. First spelling wins.
    /// </remarks>
    private static bool IsUnseenSlotNumber(string key, HashSet<int> seen, out int number)
    {
        return int.TryParse(key, CultureInfo.InvariantCulture, out number) &&
               number is >= 1 and <= PrusaConnectConstants.MaxSlotNumber &&
               seen.Add(number);
    }

    /// <summary>
    /// The per-tool hardware an <c>INFO</c>'s <c>tools</c> block amounts to, or null when it carried
    /// none - which must leave what is stored alone rather than clearing it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A tool whose key is not a number, or not one of 1..
    /// <see cref="PrusaConnectConstants.MaxSlotNumber"/>, is skipped rather than failing the
    /// report.</b> The rest of an <c>INFO</c> is worth having even if one entry is nonsense, and this
    /// is a wire nobody here controls. Every tool taken becomes a stored row that is never removed,
    /// which is why the range is checked at all.
    /// </para>
    /// <para>
    /// <b>A <c>null</c> tool is skipped too</b>, and the check has to be here: the parse puts it in
    /// the dictionary without complaint, and reading it would throw out of the dispatcher, where only
    /// a <see cref="JsonException"/> is caught - closing the printer's connection on every
    /// <c>INFO</c> it sends.
    /// </para>
    /// </remarks>
    private static List<PrinterToolUpdate>? ToToolUpdates(Dictionary<string, InfoToolDTO?>? tools)
    {
        if (tools is null)
        {
            return null;
        }

        List<PrinterToolUpdate> updates = [];
        HashSet<int> seen = [];

        foreach ((string key, InfoToolDTO? tool) in tools)
        {
            if (tool is null || !IsUnseenSlotNumber(key, seen, out int toolNumber))
            {
                continue;
            }

            string? material = BlockMaterial(tool.Material);

            updates.Add(new PrinterToolUpdate(toolNumber,
                                              tool.NozzleDiameter > 0 ? tool.NozzleDiameter : null,
                                              tool.Hardened,
                                              tool.HighFlow,
                                              material));
        }

        return updates;
    }

    private static List<SlotUpdate> ToSlotUpdates(SlotsTelemetryDTO slot)
    {
        List<SlotUpdate> updates = [];
        HashSet<int> seen = [];

        if (slot.Slots is null)
        {
            return updates;
        }

        foreach ((string key, JsonElement value) in slot.Slots)
        {
            // Extension data catches every key this DTO does not name, not only the numbered ones,
            // so anything firmware adds beside "active"/"state"/"command" arrives here as well. A
            // parse that threw on those would stop the whole message - and with it the printer's
            // telemetry - on the release that added a field, which is a worse failure than not
            // understanding the field. ToToolUpdates skips the same way, for the same reason.
            //
            // Structurally-not-a-slot is skipped; a numbered entry that is an object and still will
            // not deserialize is left to throw, because that is protocol drift worth noticing rather
            // than a key we were never meant to read.
            //
            // A number outside the range firmware can render is not a slot either, and is decided
            // before anything is deserialized: the merger keeps a row per slot number for good and
            // every later sample copies them all, so what is let through here is paid for on every
            // message after it.
            if (value.ValueKind != JsonValueKind.Object || !IsUnseenSlotNumber(key, seen, out int slotNumber))
            {
                continue;
            }

            ToolTelemetryDTO? tool = value.Deserialize<ToolTelemetryDTO>(InboundWireJson.Options);

            if (tool is null)
            {
                continue;
            }

            // Through LoadedFilament for the same reason the flat field and the INFO tools are: the
            // wire's "nothing loaded" is the string "---", not an absence, and a per-tool gate built
            // on the raw value reads an empty tool as a filament called ---.
            updates.Add(new SlotUpdate(slotNumber, BlockMaterial(tool.Material),
                                       tool.Temperature, tool.HotendFan, tool.PrintFan));
        }

        return updates;
    }

    /// <summary>
    /// The drive listing a <c>FILE_INFO</c> carried, or null when it was not one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only a listing produces one.</b> <c>FILE_INFO</c> carries two shapes under one wire word -
    /// a single file's metadata, which is an occurrence the queue consumes forward from a watermark,
    /// and a directory listing, which is a snapshot. Keyed on <c>children</c> being present and an
    /// array, because that is firmware's own discriminator: <c>render.cpp</c>'s variant chunk is
    /// either the gcode fields or the directory ones.
    /// </para>
    /// <para>
    /// <b><c>file_count</c> is read independently of <c>children</c></b>, so a listing reporting a
    /// count and no entries still records the count, and the two disagreeing stays visible rather
    /// than being reconciled here.
    /// </para>
    /// <para>
    /// <b>A listing over <see cref="PrusaConnectConstants.DriveListingMaxBytes"/> keeps its count and
    /// loses its entries</b>, dropped whole for <see cref="Bound"/>'s reason: an array cut at a byte
    /// offset is no longer JSON.
    /// </para>
    /// </remarks>
    private static PrinterDriveListingUpdate? ToDriveListing(EventDTO dto)
    {
        if (dto.EventType != Model.PrinterEventType.FileInfo ||
            dto.Data is not { ValueKind: JsonValueKind.Object } element)
        {
            return null;
        }

        bool hasChildren = element.TryGetProperty("children", out JsonElement children) &&
                           children.ValueKind == JsonValueKind.Array;

        bool hasCount = element.TryGetProperty("file_count", out JsonElement count) &&
                        count.ValueKind == JsonValueKind.Number &&
                        count.TryGetInt32(out _);

        if (!hasChildren && !hasCount)
        {
            return null;
        }

        string? entries = hasChildren ? children.GetRawText() : null;

        if (entries is not null && Encoding.UTF8.GetByteCount(entries) > PrusaConnectConstants.DriveListingMaxBytes)
        {
            entries = null;
        }

        return new PrinterDriveListingUpdate(hasCount ? count.GetInt32() : 0, entries);
    }

    /// <summary>
    /// <paramref name="payload"/> if it fits <see cref="MaxPayloadBytes"/>, and a marker naming what
    /// was dropped if it does not.
    /// </summary>
    /// <remarks>
    /// <b>Replaced wholesale rather than cut short</b>, because a JSON document sliced at a byte
    /// offset is no longer JSON: <c>QueueAdvancer</c> deserialises stored payloads, and a truncated
    /// one would reach it as a parse failure indistinguishable from a printer sending something
    /// unmodelled. The marker is valid JSON, deserialises to a record with nothing set, and says
    /// plainly what happened - so a clipped event reads as clipped rather than as corrupt.
    /// </remarks>
    private static string Bound(string payload)
    {
        int bytes = Encoding.UTF8.GetByteCount(payload);

        if (bytes <= MaxPayloadBytes)
        {
            return payload;
        }

        return $$"""{"_truncated":true,"_bytes":{{bytes}}}""";
    }

    /// <summary>
    /// The event's <c>data</c> as it goes into the row - verbatim, except that a <c>FILE_INFO</c> is
    /// reduced to <see cref="FirmwareRenderedFileInfoFields"/> and an <c>INFO</c> has its
    /// <c>api_key</c> masked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Everything else in a <c>FILE_INFO</c> is the uploaded gcode's own header</b>, relayed by
    /// firmware rather than produced by it. Measured on a real transfer: of 407 keys, 7 were
    /// firmware-rendered, <b>396 appeared verbatim in the gcode we already store</b>, and the
    /// remaining 4 were base64 thumbnail fragments the firmware's <c>key = value</c> split mangled
    /// out of that same file - because base64 padding is <c>=</c>. An event log should not carry a
    /// second copy of a file we hold.
    /// </para>
    /// <para>
    /// <b>Why an allowlist rather than a blacklist</b>, which was weighed and rejected: the two sets
    /// have different shapes. Firmware's is <i>closed</i> - render.cpp's FileInfo branch is six fixed
    /// fields plus one variant chunk, with no other producer, so it can be enumerated exactly from
    /// source. The gcode's is <i>unbounded and attacker-influenced</i>: a crafted file chooses its
    /// own key names and count.
    /// </para>
    /// <para>
    /// The residual risk is real and deliberately accepted: <b>a future firmware field would be
    /// dropped silently</b>, because a new firmware field and a new gcode header arrive
    /// indistinguishably. It is bounded - the wire contract is verified stable across 6.5.7 to 6.6.3 -
    /// and recoverable, since a <c>SEND_FILE_INFO</c> re-requests the full object and the fix is one
    /// string in the list above. <b>When the pinned firmware ref moves, re-read render.cpp's FileInfo
    /// branch</b> - that check is the safeguard here, not anything in this code.
    /// </para>
    /// <para>
    /// Size, for scale: 3 x <c>FILE_INFO</c> per transferred file at ~18 KB each, none of them pruned,
    /// against ~493 bytes for all three under this rule - and the two large ones differed in exactly
    /// one field, <c>read_only</c>, so 17 538 bytes were being stored twice to record a boolean
    /// flipping.
    /// </para>
    /// </remarks>
    private static string? FormatPayload(EventDTO dto)
    {
        if (dto.Data is not JsonElement element)
        {
            return null;
        }

        if (dto.EventType == Model.PrinterEventType.Info && element.ValueKind == JsonValueKind.Object)
        {
            return Bound(RedactCredentials(element));
        }

        // Scoped to FILE_INFO deliberately. Every other event type has its own field set, and the
        // allowlist above describes this one only - applying it anywhere else would silently empty
        // payloads that are entirely firmware's own work.
        if (dto.EventType != Model.PrinterEventType.FileInfo || element.ValueKind != JsonValueKind.Object)
        {
            return Bound(element.GetRawText());
        }

        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (Array.IndexOf(FirmwareRenderedFileInfoFields, property.Name) >= 0)
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Bound(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    /// <summary>
    /// An <c>INFO</c> payload with every <see cref="RedactedInfoFields"/> entry masked -
    /// <c>api_key</c> is <b>the printer's PrusaLink password</b>, found sitting in clear text in a
    /// live events table on 2026-07-31, one copy per reconnection since enrolment.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A blacklist here, and an allowlist for <c>FILE_INFO</c> - deliberately opposite</b>, because
    /// the risks are opposite: unbounded attacker-influenced gcode headers there, a small closed
    /// firmware-rendered object here that <see cref="UnknownFieldTracker"/> exists to watch - and an
    /// allowlist would silently drop the new firmware fields that tracker is meant to surface.
    /// </para>
    /// <para>
    /// <b>Masked rather than dropped</b>, so the field's presence stays visible. <b>This does not
    /// scrub rows already written</b> - a deployment that cares clears them out of band.
    /// </para>
    /// </remarks>
    private static string RedactCredentials(JsonElement element)
    {
        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer))
        {
            WriteRedacted(writer, element, prefix: null);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Copies one object through, masking any property whose dotted path appears in
    /// <see cref="RedactedInfoFields"/>, and recursing so nested ones are reachable.
    /// </summary>
    /// <param name="writer">Where the copy goes.</param>
    /// <param name="element">The object being copied. Must be <see cref="JsonValueKind.Object"/>.</param>
    /// <param name="prefix">
    /// The dotted path of <paramref name="element"/> itself, or null at the root.
    /// </param>
    /// <remarks>
    /// <b>Objects only, not arrays.</b> An array is copied whole, so a field inside one cannot be
    /// named in the list. Nothing in <c>INFO</c> needs it - <c>storages</c> carries mount points and
    /// free space - and descending into arrays would need an index or a wildcard in the path syntax,
    /// which is more machinery than a list of three earns.
    /// </remarks>
    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, string? prefix)
    {
        writer.WriteStartObject();

        foreach (JsonProperty property in element.EnumerateObject())
        {
            string path = prefix is null ? property.Name : $"{prefix}.{property.Name}";

            if (Array.IndexOf(RedactedInfoFields, path) >= 0)
            {
                writer.WriteString(property.Name, RedactedMarker);
            }
            else if (property.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName(property.Name);
                WriteRedacted(writer, property.Value, path);
            }
            else
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
