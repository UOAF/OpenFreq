using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using OpenFreq.Common;

namespace OpenFreqClient.Json;

/// <param name="logger">Logs problems that loading can recover from, such as an unknown preset name</param>
public class Json(ILogger? logger = null) : JsonSerializerBase
{
    protected override JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        TypeInfoResolver = JsonTypeInfoResolver.Combine(
            OpenFreqJsonContext.Default,
            ClientJsonContext.Default),
        Converters = { new RadioStationPresetConverter(logger) }
    };
}
