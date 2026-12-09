using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Homespool.Host.PrusaConnect.DTO;
using Homespool.Host.PrusaConnect.DTO.EventMessages;
using Homespool.Host.PrusaConnect.DTO.Telemetry;
using Homespool.Host.Telemetry;

namespace Homespool.Host.PrusaConnect;

/// <summary>
/// Firmware 8.0's tool reporting - one typed <c>tools</c> object in both <c>INFO</c> and telemetry,
/// keyed by 0-based string ids - read into the 1-based slot numbering everything else here uses.
/// </summary>
/// <remarks>
/// <para>
/// <b>The ids.</b> A print head is <c>"&lt;head&gt;"</c>, an MMU slot <c>"&lt;head&gt;.&lt;slot&gt;"</c>.
/// What holds the material - and so what a numbered slot is - is each MMU slot with the MMU on, and
/// each head otherwise. So head <c>h</c> is slot <c>h + 1</c>, and MMU slot <c>0.s</c> is slot
/// <c>s + 1</c>, which are the numbers firmware sent for the same things before 8.0. A head with an
/// MMU on is not a slot at all; its nozzle, temperatures and fans belong to every slot feeding it.
/// </para>
/// <para>
/// <b>A position with no tool in it is <c>"&lt;id&gt;": null</c></b>, and skipped. An id that is not
/// one of those two forms, or names a slot past <see cref="PrusaConnectConstants.MaxSlotNumber"/>, is
/// skipped as well - the rule the 1-based keys have, for the same reason. The id decides what an
/// entry is; its <c>type</c> says the same thing and is not read.
/// </para>
/// <para>
/// <b>Telemetry no longer carries any material</b>, only <c>INFO</c> does, so filling the old
/// telemetry fields needs the materials the last <c>INFO</c> reported - which the connection keeps,
/// since it is the one thing that sees both messages.
/// </para>
/// </remarks>
public static class TypedToolReporting
{
    /// <summary>
    /// Whether <paramref name="info"/> is in the typed shape. <c>tool_count</c> is the tell, because
    /// it is sent from 8.0 on whatever the tools are; a <c>type</c> on any tool is the second one.
    /// </summary>
    public static bool IsTyped(InfoEventDataDTO info)
    {
        ArgumentNullException.ThrowIfNull(info);

        return info.ToolCount is not null || info.Tools?.Values.Any(tool => tool?.Type is not null) == true;
    }

    /// <summary>
    /// The per-tool hardware a typed <c>INFO</c>'s <c>tools</c> amounts to, numbered as
    /// <see cref="TypedToolReporting"/> describes, or null when it carried none.
    /// </summary>
    /// <remarks>
    /// With the MMU on, each slot takes the head's nozzle, as the flat shape reported it: every slot
    /// feeds the one nozzle.
    /// </remarks>
    public static List<PrinterToolUpdate>? ToToolUpdates(Dictionary<string, InfoToolDTO?>? tools)
    {
        if (tools is null)
        {
            return null;
        }

        Layout<InfoToolDTO> layout = Layout<InfoToolDTO>.Read(tools);
        List<PrinterToolUpdate> updates = [];

        if (layout.Heads.TryGetValue(0, out InfoToolDTO? fed) && fed.Feeder.ValueKind == JsonValueKind.Object)
        {
            foreach ((int slot, InfoToolDTO entry) in layout.Slots)
            {
                updates.Add(ToolUpdate(slot + 1, fed.Features, entry.MaterialPackageInstance));
            }

            return updates;
        }

        foreach ((int head, InfoToolDTO entry) in layout.Heads)
        {
            updates.Add(ToolUpdate(head + 1, entry.Features, entry.MaterialPackageInstance));
        }

        return updates;
    }

    /// <summary>
    /// The printer's nozzle diameter, as the flat shape's top-level field gave it: the first head's.
    /// </summary>
    public static float? NozzleDiameter(Dictionary<string, InfoToolDTO?>? tools)
    {
        if (tools is null)
        {
            return null;
        }

        Layout<InfoToolDTO> layout = Layout<InfoToolDTO>.Read(tools);

        return layout.Heads.Count == 0 ? null : layout.Heads.First().Value.Features?.NozzleDiameter;
    }

    /// <summary>
    /// Whether the MMU is on: true for a <c>feeder</c> object on the first head, false for
    /// <c>null</c>, and null - firmware without MMU support - when it is absent, which is what a
    /// missing <c>mmu</c> block meant in the flat shape.
    /// </summary>
    public static bool? HasMmu(Dictionary<string, InfoToolDTO?>? tools)
    {
        if (tools is null || !Layout<InfoToolDTO>.Read(tools).Heads.TryGetValue(0, out InfoToolDTO? head))
        {
            return null;
        }

        return head.Feeder.ValueKind switch
        {
            JsonValueKind.Object => true,
            JsonValueKind.Null => false,
            _ => null,
        };
    }

    /// <summary>
    /// Writes what a typed telemetry message's <c>tools</c> says into the fields firmware sent before
    /// 8.0, so that everything reading <paramref name="telemetry"/> afterwards sees one format. A
    /// message without <c>tools</c> is left alone, and so is any field the message set itself.
    /// </summary>
    /// <param name="telemetry">The message, parsed for this call and changed in place.</param>
    /// <param name="materials">
    /// The material in each slot as the connection's last <c>INFO</c> reported it, null for an empty
    /// one; or null when no <c>INFO</c> has arrived yet.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>The flat fields are the preferred slot's</b>: the active one, or the first when none is,
    /// which is how firmware chose them before 8.0 (<c>Printer::Params::preferred_slot</c>).
    /// </para>
    /// <para>
    /// <b>A material this message cannot know is left out</b> - the flat one, and the whole
    /// <c>slot</c> block, which overwrites every field of every slot when present. Leaving them out
    /// keeps what was last said until an <c>INFO</c> arrives, where writing them would say each slot
    /// was empty.
    /// </para>
    /// <para>
    /// <b>The nozzle target is 0 where the head sends <c>null</c></b>: a typed head always carries
    /// the field, and <c>null</c> is firmware's way of saying the heater is off.
    /// </para>
    /// <para>
    /// The slot entries are written as JSON, because that is how <see cref="SlotsTelemetryDTO"/>
    /// carries them, so a translated message reaches its slot rows by the same path as a flat one.
    /// </para>
    /// </remarks>
    public static void FillFlatFields(TelemetryDTO telemetry, IReadOnlyDictionary<int, string?>? materials)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (telemetry.Tools is null)
        {
            return;
        }

        Layout<TypedToolTelemetryDTO> layout = Layout<TypedToolTelemetryDTO>.Read(telemetry.Tools);
        TypedToolTelemetryDTO? fed = layout.Heads.TryGetValue(0, out TypedToolTelemetryDTO? first) && first.Feeder is not null ?
            first :
            null;

        // With the MMU on, the head is the nozzle every slot reads from and the slots are what is
        // numbered; otherwise each head is both.
        List<Holder> holders = fed is not null ?
            [.. layout.Slots.Select(slot => new Holder(slot.Key + 1, fed, slot.Value.Active == true))] :
            [.. layout.Heads.Select(head => new Holder(head.Key + 1, head.Value, head.Value.Active == true))];

        if (holders.Count == 0)
        {
            return;
        }

        Holder? active = holders.FirstOrDefault(holder => holder.Active);
        Holder preferred = active ?? holders[0];

        telemetry.NozzleTemperature ??= preferred.Head.NozzleTemperature;
        telemetry.TargetNozzleTemperature ??= preferred.Head.NozzleTargetTemperature ?? 0f;
        telemetry.ExtruderFan ??= preferred.Head.HeatbreakFanRpm;
        telemetry.PrintFan ??= preferred.Head.PrintFanRpm;

        if (MaterialOf(materials, preferred.Number, out string? material))
        {
            telemetry.Material ??= material;
        }

        // Only above one, as firmware sent it: no slot block is what says a printer has one tool.
        if (holders.Count < 2 || telemetry.Slot is not null)
        {
            return;
        }

        Dictionary<string, JsonElement> slots = [];

        foreach (Holder holder in holders)
        {
            if (!MaterialOf(materials, holder.Number, out string? held))
            {
                return;
            }

            ToolTelemetryDTO slot = new()
            {
                Material = held,
                Temperature = holder.Head.NozzleTemperature,
                HotendFan = holder.Head.HeatbreakFanRpm,
                PrintFan = holder.Head.PrintFanRpm,
            };

            slots[holder.Number.ToString(CultureInfo.InvariantCulture)] =
                JsonSerializer.SerializeToElement(slot, InboundWireJson.Options);
        }

        telemetry.Slot = new SlotsTelemetryDTO
        {
            Active = active?.Number ?? 0,
            MmuState = fed?.Feeder?.MmuProgressCode,
            MmuCommand = fed?.Feeder?.MmuCommandInProgress,
            Slots = slots,
        };
    }

    /// <summary>
    /// The material <paramref name="materials"/> holds for <paramref name="slot"/>, as the flat
    /// shape spelled it - <see cref="LoadedFilament.NoneSentinel"/> for an empty slot - or false when
    /// it holds nothing for that slot.
    /// </summary>
    private static bool MaterialOf(IReadOnlyDictionary<int, string?>? materials, int slot, out string? material)
    {
        if (materials is null || !materials.TryGetValue(slot, out string? held))
        {
            material = null;

            return false;
        }

        material = held ?? LoadedFilament.NoneSentinel;

        return true;
    }

    private static PrinterToolUpdate ToolUpdate(int toolNumber,
                                                InfoToolFeaturesDTO? features,
                                                InfoMaterialPackageInstanceDTO? instance)
    {
        return new PrinterToolUpdate(toolNumber,
                                     features is not null && features.NozzleDiameter > 0 ? features.NozzleDiameter : null,
                                     features?.NozzleHardened == true,
                                     features?.NozzleHighFlow == true,
                                     PrusaTelemetryMapping.BlockMaterial(instance?.Package?.Material?.Abbreviation));
    }

    /// <summary>
    /// A head's readings, under the slot number they are reported as.
    /// </summary>
    private sealed record Holder(int Number, TypedToolTelemetryDTO Head, bool Active);

    /// <summary>
    /// A typed <c>tools</c> object sorted into its heads and its MMU slots, each by its 0-based
    /// number, with every entry the rules in <see cref="TypedToolReporting"/>'s remarks skip left out.
    /// </summary>
    private sealed class Layout<T>
        where T : class
    {
        private Layout(SortedDictionary<int, T> heads, SortedDictionary<int, T> slots)
        {
            Heads = heads;
            Slots = slots;
        }

        public SortedDictionary<int, T> Heads { get; }

        /// <summary>The first head's MMU slots - the only head an MMU can be on.</summary>
        public SortedDictionary<int, T> Slots { get; }

        /// <summary>
        /// Sorts <paramref name="tools"/>. <b>First spelling wins</b>: <c>"1"</c> and <c>"01"</c> name
        /// the same head, and a second spelling would otherwise let one message carry as many entries
        /// as it has bytes for.
        /// </summary>
        public static Layout<T> Read(Dictionary<string, T?> tools)
        {
            SortedDictionary<int, T> heads = [];
            SortedDictionary<int, T> slots = [];

            foreach ((string key, T? entry) in tools)
            {
                if (entry is null)
                {
                    continue;
                }

                int dot = key.IndexOf('.', StringComparison.Ordinal);

                if (dot < 0)
                {
                    if (TryParseIndex(key, out int head))
                    {
                        heads.TryAdd(head, entry);
                    }
                }
                else if (TryParseIndex(key[..dot], out int head) && head == 0 &&
                         TryParseIndex(key[(dot + 1)..], out int slot))
                {
                    slots.TryAdd(slot, entry);
                }
            }

            return new Layout<T>(heads, slots);
        }

        /// <summary>
        /// One 0-based index: digits only, and low enough that the slot it becomes is one the wire
        /// can describe.
        /// </summary>
        private static bool TryParseIndex(string text, out int index)
        {
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
                   index < PrusaConnectConstants.MaxSlotNumber;
        }
    }
}
