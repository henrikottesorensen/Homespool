using System.Text.Json.Serialization;

namespace Homespool.Host.PrusaConnect.DTO.EventMessages;

/// <summary>
/// The spool a typed <c>INFO</c> tool holds. Only the path to the filament's name is modelled: the
/// identifiers and weights beside it come only from a tagged spool, and nothing here reads them.
/// </summary>
public class InfoMaterialPackageInstanceDTO
{
    [JsonPropertyName("package")]
    public InfoMaterialPackageDTO? Package { get; set; }
}
