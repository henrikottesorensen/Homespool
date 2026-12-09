using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>
/// The <c>INFO</c> event's <c>data</c> object - the one event payload typed now rather than left
/// as raw JSON, because <c>Printer.Model</c>/<c>Firmware</c> are meant to come from it
/// Every field is nullable: only <c>firmware</c>/<c>printer_type</c>/
/// <c>sn</c>/<c>appendix</c>/<c>fingerprint</c>/<c>nozzle_diameter</c>/<c>transfer_paused</c>/
/// <c>network_info</c>/<c>slots</c> look unconditional in firmware source, but that reading isn't
/// backed by a real multi-hardware capture the way the telemetry DTO is - so nothing here is
/// trusted as guaranteed present.
/// </summary>
/// <remarks>
/// <b>Nothing validates this type, so do not reach for <c>[StringLength]</c> here.</b> It is
/// deserialised straight from a <see cref="JsonElement"/> by the dispatcher, and the HTTP transport's
/// <c>/p/events</c> reads its request itself rather than binding a body - so no model validator ever
/// runs over it, on either transport. An attribute here would read as a bound and enforce nothing,
/// which is worse than an absent one: the next person to grep for a length would find it and stop
/// looking. The lengths these fields are held to are
/// <see cref="PrusaConnectConstants"/>, applied by
/// <see cref="PrusaTelemetryMapping.ToIdentity(InfoEventDataDTO)"/>.
/// </remarks>
public class InfoEventDataDTO
{
    [JsonPropertyName("firmware")]
    public string? Firmware { get; set; }

    [JsonPropertyName("printer_type")]
    public string? PrinterType { get; set; }

    [JsonPropertyName("sn")]
    public string? SerialNumber { get; set; }

    [JsonPropertyName("appendix")]
    public bool? Appendix { get; set; }

    [JsonPropertyName("fingerprint")]
    public string? Fingerprint { get; set; }

    [JsonPropertyName("nozzle_diameter")]
    public float? NozzleDiameter { get; set; }

    [JsonPropertyName("transfer_paused")]
    public bool? TransferPaused { get; set; }

    /// <summary>
    /// <b>The printer's PrusaLink password</b> - not a Connect one, despite the field name. Firmware
    /// sends <c>creds.pl_password</c> here (render.cpp:349-351), and that same value is what
    /// PrusaLink's HTTP server accepts as <c>X-Api-Key</c> (<c>req_parser.cpp:227</c>,
    /// <c>api_key = server->get_password()</c>). Auto-generated on first boot if unset
    /// (<c>wui.cpp:83-85</c>), so in practice it is present rather than optional.
    /// </summary>
    /// <remarks>
    /// <b>Treat as a credential.</b> Combined with <c>network_info</c>'s address it grants full
    /// authenticated access to the printer's HTTP API - including <c>GET /usb/&lt;path&gt;</c>, which
    /// serves any file on the drive. That is the only route by which a file can be fetched
    /// <i>from</i> a printer; the Connect protocol has no such command.
    /// </remarks>
    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    /// <summary>Only present when the printer has USB storage attached.</summary>
    [JsonPropertyName("storages")]
    public List<InfoStorageDTO>? Storages { get; set; }

    [JsonPropertyName("network_info")]
    public InfoNetworkDTO? NetworkInfo { get; set; }

    /// <summary>
    /// Static per-slot hardware config - not the live temperature/fan data telemetry's <c>"slot"</c>
    /// object carries (see <see cref="PrusaConnect.DTO.Telemetry.ToolTelemetryDTO"/>). Before firmware
    /// 8.0 the keys are 1-based and only the slots in use; from 8.0 they are the typed shape's
    /// 0-based ids, one per position - see <see cref="InfoToolDTO"/>.
    /// </summary>
    /// <remarks>
    /// <b>A value can be <c>null</c></b>: firmware 8.0 sends <c>"&lt;id&gt;": null</c> for a tool
    /// position the printer has no tool in, because Connect merges <c>INFO</c> into what it holds and
    /// null is how a tool is removed. An XL renders all five positions, so every XL short of five
    /// heads sends one.
    /// </remarks>
    [JsonPropertyName("tools")]
    public Dictionary<string, InfoToolDTO?>? Tools { get; set; }

    /// <summary>
    /// XL only. Static configuration - different shape from telemetry's live <c>"enclosure"</c>
    /// object (see <see cref="PrusaConnect.DTO.Telemetry.EnclosureTelemetryDTO"/>).
    /// </summary>
    [JsonPropertyName("enclosure")]
    public InfoEnclosureDTO? Enclosure { get; set; }

    /// <summary>Only present on MMU-equipped builds.</summary>
    [JsonPropertyName("mmu")]
    public InfoMmuDTO? Mmu { get; set; }

    /// <summary>CoreOne/CoreOne L only.</summary>
    [JsonPropertyName("addon_power")]
    public bool? AddonPower { get; set; }

    [JsonPropertyName("slots")]
    public int? Slots { get; set; }

    /// <summary>
    /// How many print heads the build has, from firmware 8.0 where it replaced <c>slots</c>. 1 on
    /// everything but a toolchanger, whatever the MMU is doing; a toolchanger counts every position,
    /// fitted or not.
    /// </summary>
    [JsonPropertyName("tool_count")]
    public int? ToolCount { get; set; }

    /// <summary>
    /// <c>INFO</c> keys this build does not model - see <see cref="UnknownFieldTracker"/>. The most
    /// valuable of these to watch: <c>INFO</c> is where a firmware release announces new hardware
    /// capabilities, so a new key here is usually a feature rather than noise.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }
}
