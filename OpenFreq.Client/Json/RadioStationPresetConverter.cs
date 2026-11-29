using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using OpenFreqAudio;

namespace OpenFreqClient.Json;

/// <summary>
/// Saves a preset by its name, and loads it as the preset in <see cref="RadioStationPresets"/> with that name.
/// So a change to a preset's values in code reaches the users who saved that preset.
/// Old configuration files saved the whole preset as an object. This reads the name from it.
/// </summary>
public class RadioStationPresetConverter(ILogger? logger = null) : JsonConverter<RadioStationPreset>
{
    /// <summary>The preset for a name that no preset has. This is also the default of a new location.</summary>
    private static readonly RadioStationPreset Fallback = RadioStationPresets.AWACS;

    public override RadioStationPreset Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        string? name = reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.StartObject => ReadNameFromObject(ref reader),
            _ => throw new JsonException($"Expected a preset name or object, not {reader.TokenType}")
        };

        if (RadioStationPresets.FindByName(name) is { } preset) return preset;

        logger?.LogWarning("Unknown radio station preset {PresetName}, using {FallbackName}", name, Fallback.Name);
        return Fallback;
    }

    public override void Write(Utf8JsonWriter writer, RadioStationPreset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Name);

    private static string? ReadNameFromObject(ref Utf8JsonReader reader)
    {
        string? name = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            bool isName = reader.ValueTextEquals("name"u8) || reader.ValueTextEquals("Name"u8);
            reader.Read();
            if (isName && reader.TokenType == JsonTokenType.String) name = reader.GetString();
            else reader.Skip();
        }

        return name;
    }
}
