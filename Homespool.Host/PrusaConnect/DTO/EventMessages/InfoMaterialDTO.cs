using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>The filament in an <see cref="InfoMaterialPackageDTO"/>.</summary>
public class InfoMaterialDTO
{
    /// <summary>
    /// The filament's name - <c>PLA</c>, <c>PETG</c> - which is what the flat shape's
    /// <c>material</c> carried. Left out when the filament has no name.
    /// </summary>
    [JsonPropertyName("abbreviation")]
    public string? Abbreviation { get; set; }
}
