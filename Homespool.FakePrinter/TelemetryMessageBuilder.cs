using System;
using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Homespool.FakePrinter;

/// <summary>
/// Builds the two telemetry shapes the wire actually carries, field order taken from the committed
/// capture (<c>Homespool.Host.Test/websocket.capture</c>): <b>slim</b> - state plus the job block -
/// and <b>full</b> - temperatures, speed/flow, material and the rest. The full/reduced split is
/// explicit firmware behaviour, not sampling noise (<c>SendTelemetry::Mode</c>).
/// </summary>
/// <remarks>
/// The job block (<c>job_id</c>, <c>time_printing</c>, <c>time_remaining</c>, <c>progress</c>) is
/// gated on <c>has_job</c> rather than on a job id being held (render.cpp:159), and
/// <c>axis_x</c>/<c>axis_y</c> are sent only when there is <b>no</b> job while the fan/filament fields
/// are sent only when there is one - firmware's <c>has_job</c> on both sides, so the two groups never
/// co-occur (render.cpp:216-229). <c>state</c> is always sent, last, matching the capture.
/// </remarks>
public static class TelemetryMessageBuilder
{
    /// <summary>
    /// The slim (Reduced) shape: the job block when a job exists, otherwise just
    /// <c>{"state":"..."}</c>. Roughly 45% of real messages look like this.
    /// </summary>
    public static byte[] BuildSlim(FakeDevice device, TelemetryReadings readings)
    {
        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            WriteTransferBlock(writer, device);
            WriteJobBlock(writer, device, readings);
            WriteRunningCommand(writer, device);
            writer.WriteString("state", device.WireState);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The full shape - everything the single-tool capture printer sends, minus its chamber.</summary>
    /// <remarks>
    /// On a device that <see cref="FakeDevice.ReportsTypedTools"/>, the nozzle, its target, the fans,
    /// the material, <c>filament</c> and the <c>slot</c> block give way to one <c>tools</c> object -
    /// see <see cref="WriteTypedTools"/>. The rest is the same in both.
    /// </remarks>
    public static byte[] BuildFull(FakeDevice device, TelemetryReadings readings)
    {
        // Firmware's has_job rather than the state, so a paused print still reports its fans and
        // filament, and a finished one reports positions again.
        bool hasJob = device.HasJob;
        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            WriteTransferBlock(writer, device);
            WriteJobBlock(writer, device, readings);
            bool typed = device.ReportsTypedTools;

            if (!typed)
            {
                writer.WriteNumber("temp_nozzle", readings.NozzleTemperature);
            }

            writer.WriteNumber("temp_bed", readings.BedTemperature);

            if (!typed)
            {
                writer.WriteNumber("target_nozzle", readings.TargetNozzle);
            }

            writer.WriteNumber("target_bed", readings.TargetBed);
            writer.WriteNumber("speed", readings.Speed);
            writer.WriteNumber("flow", readings.Flow);

            if (!typed)
            {
                writer.WriteString("material", device.WireMaterialOf(PreferredTool(readings)));
            }

            if (!hasJob)
            {
                // Positions only when not printing - "connect doesn't want positions during
                // printing" (render.cpp:216-220).
                writer.WriteNumber("axis_x", 0.0);
                writer.WriteNumber("axis_y", 0.0);
            }

            writer.WriteNumber("axis_z", readings.AxisZ);

            if (hasJob && !typed)
            {
                writer.WriteNumber("fan_extruder", readings.FanExtruder);
                writer.WriteNumber("fan_print", readings.FanPrint);

                // One decimal, as firmware renders it (JSON_FIELD_FFIXED with precision 1).
                writer.WriteNumber("filament", Math.Round(device.FilamentUsed, 1));
            }

            if (typed)
            {
                WriteTypedTools(writer, readings);
            }
            else
            {
                WriteSlotBlock(writer, device, readings);
            }

            WriteRunningCommand(writer, device);

            writer.WriteString("state", device.WireState);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The background command the device is running, in both shapes, just before <c>state</c>
    /// (render.cpp:253-255).
    /// </summary>
    private static void WriteRunningCommand(Utf8JsonWriter writer, FakeDevice device)
    {
        if (device.RunningCommandId is uint commandId)
        {
            writer.WriteNumber("command_id", commandId);
        }
    }

    /// <summary>
    /// The transfer block, first in both shapes, while the device's transfer slot is held.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Firmware writes it ahead of everything else whenever its slot is taken, in either mode
    /// (render.cpp, the <c>SendTelemetry</c> renderer), so its presence is the printer saying the slot
    /// is taken and its absence saying it is free - which is what the server reads it for.
    /// </para>
    /// <para>
    /// <c>transfer_time_remaining</c> is always 0, firmware's own "no estimate yet": its estimate
    /// divides the time since the transfer began by the progress, and the fake keeps no clock for a
    /// transfer.
    /// </para>
    /// </remarks>
    private static void WriteTransferBlock(Utf8JsonWriter writer, FakeDevice device)
    {
        if (device.Transfer is not FakeTransfer transfer)
        {
            return;
        }

        long transferred = transfer.ValidSize;

        writer.WriteNumber("transfer_id", transfer.TransferId);
        writer.WriteNumber("transfer_transferred", transferred);
        writer.WriteNumber("transfer_time_remaining", 0);

        // One decimal, a percentage, as firmware renders it.
        writer.WriteNumber("transfer_progress",
                           transfer.TotalSize > 0 ? Math.Round(transferred * 100.0 / transfer.TotalSize, 1) : 0.0);
    }

    /// <summary>
    /// The <c>slot</c> object: numbered per-tool sub-objects beside the fixed <c>active</c>, plus
    /// <c>state</c>/<c>command</c> on MMU builds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Shape and key order from the real capture, not from our own DTO - a fake built from our
    /// model can only ever agree with us. Keys are
    /// <b>1-based</b>, and <c>fan_hotend</c>/<c>fan_print</c> are floats on the wire despite being
    /// <c>uint16_t</c> in firmware, because they are rendered with <c>JSON_FIELD_FFIXED</c>.
    /// </para>
    /// <para>
    /// <b>Emitted only when there is more than one tool</b>, matching firmware's
    /// <c>enabled_tool_cnt() &gt; 1</c> gate: a single-tool printer sends no <c>slot</c> object at
    /// all. That is why the committed capture contains none, and why the server's slot tables stayed
    /// empty through every load run until this existed.
    /// </para>
    /// <para>
    /// Per-tool values are derived from the printer-wide readings rather than tracked independently -
    /// tool 1 reports the machine's own nozzle figure and each further tool is offset by a degree, so
    /// the rows are distinguishable rather than identical. Clearly our invention, per mitigation #3:
    /// a real multi-tool printer's idle tools sit near ambient, and modelling that honestly needs
    /// per-tool state <see cref="FakeDevice"/> does not have.
    /// </para>
    /// </remarks>
    private static void WriteSlotBlock(Utf8JsonWriter writer, FakeDevice device, TelemetryReadings readings)
    {
        if (readings.Tools <= 1)
        {
            return;
        }

        writer.WriteStartObject("slot");

        for (int tool = 1; tool <= readings.Tools; tool++)
        {
            writer.WriteStartObject(tool.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("material", device.WireMaterialOf(tool));
            writer.WriteNumber("temp", readings.NozzleTemperature + tool - 1);
            writer.WriteNumber("fan_hotend", (double)readings.FanExtruder);
            writer.WriteNumber("fan_print", (double)readings.FanPrint);
            writer.WriteEndObject();
        }

        if (readings.MmuState is int mmuState)
        {
            writer.WriteNumber("state", mmuState);
        }

        if (readings.MmuCommand is not null)
        {
            writer.WriteString("command", readings.MmuCommand);
        }

        // Clamped from zero, not from one: firmware packs "no tool picked" into this field as 0
        // (render.cpp, active_slot's NoTool arm), so 0 is a value the wire really carries and not an
        // out-of-range number to be corrected away. See TelemetryReadings.ActiveTool for which
        // machines rest there and which merely pass through it.
        writer.WriteNumber("active", Math.Clamp(readings.ActiveTool, 0, readings.Tools));
        writer.WriteEndObject();
    }

    /// <summary>
    /// The <c>tools</c> object of firmware 8.0 and later: one entry per print head, keyed from
    /// <c>"0"</c>, or with an MMU the one head plus a <c>"0.&lt;n&gt;"</c> entry per slot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written from firmware source (<c>src/connect/render.cpp</c> at v8.0.3), not from a capture,
    /// since none of 8.0 traffic exists yet. Telemetry carries no material in this shape - only
    /// <c>INFO</c> does - so nothing here reads the device's materials.
    /// </para>
    /// <para>
    /// The readings' MMU state picks the layout as it picks the <c>slot</c> block's extras in the old
    /// shape: with one, <see cref="TelemetryReadings.Tools"/> counts slots behind a single head;
    /// without, it counts heads. Per-head temperatures are offset by a degree each, as
    /// <see cref="WriteSlotBlock"/> does, and only the preferred head reports the readings' target -
    /// the old shape had one target for the printer, and an idle toolchanger head is not heating.
    /// </para>
    /// <para>
    /// <c>nozzle_target_temp</c> is <c>null</c> rather than 0 when no target is set, and the fans
    /// are sent with or without a job - both as firmware renders them. <c>consumed_weight</c> is
    /// <c>null</c> on every material holder, as on any printer without an OpenPrintTag reader; the
    /// odometer fields are left out, as on a build without a filament tracker.
    /// </para>
    /// </remarks>
    private static void WriteTypedTools(Utf8JsonWriter writer, TelemetryReadings readings)
    {
        bool mmu = readings.MmuState is not null;
        int heads = mmu ? 1 : Math.Max(readings.Tools, 1);
        int preferred = PreferredTool(readings);

        writer.WriteStartObject("tools");

        for (int head = 0; head < heads; head++)
        {
            int number = head + 1;

            writer.WriteStartObject(head.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("type", "FFF_PRINT_HEAD");

            // A single head is the picked one; on a toolchanger, the active tool's head is.
            writer.WriteBoolean("active", heads == 1 || readings.ActiveTool == number);
            writer.WriteNumber("nozzle_temp", Math.Round(readings.NozzleTemperature + head, 1));

            if (number == (mmu ? 1 : preferred) && readings.TargetNozzle > 0)
            {
                writer.WriteNumber("nozzle_target_temp", (int)Math.Round(readings.TargetNozzle));
            }
            else
            {
                writer.WriteNull("nozzle_target_temp");
            }

            writer.WriteNumber("heatbreak_fan_rpm", readings.FanExtruder);
            writer.WriteNumber("print_fan_rpm", readings.FanPrint);

            if (readings.MmuState is int progress)
            {
                writer.WriteStartObject("feeder");
                writer.WriteNumber("mmu_progress_code", progress);

                // Left out while the MMU is idle, rather than sent empty.
                if (!string.IsNullOrEmpty(readings.MmuCommand))
                {
                    writer.WriteString("mmu_command_in_progress", readings.MmuCommand);
                }

                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("consumed_weight");
            }

            writer.WriteEndObject();
        }

        if (mmu)
        {
            for (int slot = 0; slot < readings.Tools; slot++)
            {
                writer.WriteStartObject(string.Create(CultureInfo.InvariantCulture, $"0.{slot}"));
                writer.WriteString("type", "FFF_FEEDER_SLOT");

                // Loaded into the head; nothing is with no tool picked, as 0 means in the old shape.
                writer.WriteBoolean("active", readings.ActiveTool == slot + 1);
                writer.WriteNull("consumed_weight");
                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// The tool whose material the top-level field reports: the active one, or the first when none
    /// is picked.
    /// </summary>
    /// <remarks>
    /// Firmware's <c>Printer::Params::preferred_slot</c> (<c>printer.cpp:214</c>), which render.cpp
    /// reads for the top-level <c>material</c> as well as the temperatures: with no tool picked it
    /// falls back to the first enabled tool rather than sending nothing. Every tool the fake has is
    /// enabled.
    /// </remarks>
    private static int PreferredTool(TelemetryReadings readings)
    {
        int active = Math.Clamp(readings.ActiveTool, 0, Math.Max(readings.Tools, 1));

        return active == 0 ? 1 : active;
    }

    private static void WriteJobBlock(Utf8JsonWriter writer, FakeDevice device, TelemetryReadings readings)
    {
        // has_job rather than the id (render.cpp:159): a finished printer keeps its job id for
        // SEND_JOB_INFO, but stops sending the block, and a server clearing job fields when the
        // block goes missing is reached only if the fake stops too.
        if (!device.HasJob || device.JobId is not int jobId)
        {
            return;
        }

        writer.WriteNumber("job_id", jobId);
        writer.WriteNumber("time_printing", readings.TimePrinting);
        writer.WriteNumber("time_remaining", readings.TimeRemaining);

        // Between time_remaining and progress, and only when a pause is scheduled - the firmware
        // gates it on time_to_pause being valid (render.cpp:164), so an ordinary print omits it
        // entirely rather than sending zero. Confirmed twice: the rig sent this shape live, and
        // Prusa's own render.cpp "Telemetry - reduced" golden string carries the same six fields.
        if (readings.TimeToFilamentChange is int untilChange)
        {
            writer.WriteNumber("filament_change_in", untilChange);
        }

        writer.WriteNumber("progress", readings.Progress);
    }
}
