using System.Text.Json;
using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>
/// One entry of an <c>INFO</c>'s <c>tools</c>, in either of the two shapes firmware has sent under
/// that key: the flat one before 8.0 (<c>nozzle_diameter</c>, <c>high_flow</c>, <c>hardened</c>,
/// <c>material</c>, keyed <c>"1"</c>..), and the typed one from 8.0 (<c>type</c>, <c>features</c>,
/// <c>feeder</c>, <c>material_package_instance</c>, keyed <c>"0"</c>, <c>"0.2"</c>..).
/// </summary>
/// <remarks>
/// <para>
/// <b>One class for both, because they share the key</b> and a message carries only one of them:
/// firmware renders every entry the same way. Which shape a message is in is
/// <see cref="TypedToolReporting.IsTyped"/>'s decision, made once for the whole message.
/// </para>
/// <para>
/// <c>material</c> is the literal string <c>"---"</c> when no filament is set in the flat shape - a
/// firmware sentinel value, not something this DTO interprets. The typed shape says the same with
/// a <c>null</c> <c>material_package_instance</c>.
/// </para>
/// </remarks>
public class InfoToolDTO
{
    /// <summary>
    /// Nullable because JSON's only way to write a float that is not a number is <c>null</c>, and a
    /// <c>null</c> into a plain <c>float</c> throws - here taking the whole <c>INFO</c> identity with it.
    /// </summary>
    [JsonPropertyName("nozzle_diameter")]
    public float? NozzleDiameter { get; set; }

    [JsonPropertyName("high_flow")]
    public bool HighFlow { get; set; }

    [JsonPropertyName("hardened")]
    public bool Hardened { get; set; }

    [JsonPropertyName("material")]
    public string? Material { get; set; }

    /// <summary><c>FFF_PRINT_HEAD</c> or <c>FFF_FEEDER_SLOT</c>; typed shape only.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>The nozzle, on a print head; typed shape only.</summary>
    [JsonPropertyName("features")]
    public InfoToolFeaturesDTO? Features { get; set; }

    /// <summary>
    /// The MMU, on the print head of a build that can carry one: an object while it is on,
    /// <c>null</c> while it is off, and absent on a build without MMU support.
    /// </summary>
    /// <remarks>
    /// A <see cref="JsonElement"/> rather than a DTO, because the three cases are the point and a
    /// nullable property cannot tell the last two apart. Absent leaves it
    /// <see cref="JsonValueKind.Undefined"/>; <c>null</c> reads as <see cref="JsonValueKind.Null"/>.
    /// </remarks>
    [JsonPropertyName("feeder")]
    public JsonElement Feeder { get; set; }

    /// <summary>
    /// What is loaded, on whatever holds the material: each slot with the MMU on, the head itself
    /// with it off. <c>null</c> when nothing is; typed shape only.
    /// </summary>
    [JsonPropertyName("material_package_instance")]
    public InfoMaterialPackageInstanceDTO? MaterialPackageInstance { get; set; }
}
