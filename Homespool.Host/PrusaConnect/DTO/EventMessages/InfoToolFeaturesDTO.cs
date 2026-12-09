using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>A print head's nozzle, as a typed <c>INFO</c> tool reports it.</summary>
public class InfoToolFeaturesDTO
{
    /// <summary>Nullable for the reason <see cref="InfoToolDTO.NozzleDiameter"/> is.</summary>
    [JsonPropertyName("nozzle_diameter")]
    public float? NozzleDiameter { get; set; }

    [JsonPropertyName("nozzle_hardened")]
    public bool NozzleHardened { get; set; }

    [JsonPropertyName("nozzle_high_flow")]
    public bool NozzleHighFlow { get; set; }
}
