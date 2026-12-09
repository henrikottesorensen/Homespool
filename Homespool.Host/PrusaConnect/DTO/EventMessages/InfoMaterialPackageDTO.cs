using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>The package of an <see cref="InfoMaterialPackageInstanceDTO"/>.</summary>
public class InfoMaterialPackageDTO
{
    [JsonPropertyName("material")]
    public InfoMaterialDTO? Material { get; set; }
}
