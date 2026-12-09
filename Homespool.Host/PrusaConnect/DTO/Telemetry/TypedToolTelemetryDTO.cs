using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.Telemetry;

/// <summary>
/// One entry of telemetry's <c>tools</c>, from firmware 8.0: a print head (<c>"0"</c>, <c>"1"</c>..)
/// or an MMU slot on one (<c>"0.0"</c>..<c>"0.4"</c>). It replaced the flat nozzle, target and fan
/// fields and the <c>slot</c> object, and is sent only in full-mode telemetry.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only a head carries the temperatures and fans</b>; a slot carries <c>active</c> and what this
/// DTO leaves unmodelled - <c>consumed_weight</c>, <c>odometer_id</c> and <c>odometer_e</c>, which
/// Homespool does not read yet.
/// </para>
/// <para>
/// The floats are nullable for the reason <see cref="ToolTelemetryDTO"/>'s are.
/// </para>
/// </remarks>
public class TypedToolTelemetryDTO
{
    /// <summary><c>FFF_PRINT_HEAD</c> or <c>FFF_FEEDER_SLOT</c>.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>A head: it is the picked one. A slot: it is the one loaded into its head.</summary>
    [JsonPropertyName("active")]
    public bool? Active { get; set; }

    [JsonPropertyName("nozzle_temp")]
    public float? NozzleTemperature { get; set; }

    /// <summary>
    /// A whole number on the wire, and <c>null</c> when the target is 0 - so on a head's entry,
    /// <c>null</c> says "off" rather than "not reported".
    /// </summary>
    [JsonPropertyName("nozzle_target_temp")]
    public float? NozzleTargetTemperature { get; set; }

    /// <summary>The same reading the flat <c>fan_extruder</c> carried, sent with or without a job.</summary>
    [JsonPropertyName("heatbreak_fan_rpm")]
    public int? HeatbreakFanRpm { get; set; }

    /// <summary>The same reading the flat <c>fan_print</c> carried, sent with or without a job.</summary>
    [JsonPropertyName("print_fan_rpm")]
    public int? PrintFanRpm { get; set; }

    /// <summary>The MMU, on a head with one switched on; absent otherwise.</summary>
    [JsonPropertyName("feeder")]
    public TypedToolFeederTelemetryDTO? Feeder { get; set; }
}

/// <summary>What the MMU on a head is doing - the old <c>slot</c> object's <c>state</c> and <c>command</c>.</summary>
public class TypedToolFeederTelemetryDTO
{
    [JsonPropertyName("mmu_progress_code")]
    public int? MmuProgressCode { get; set; }

    /// <summary>A single character, left out while the MMU is idle.</summary>
    [JsonPropertyName("mmu_command_in_progress")]
    public string? MmuCommandInProgress { get; set; }
}
