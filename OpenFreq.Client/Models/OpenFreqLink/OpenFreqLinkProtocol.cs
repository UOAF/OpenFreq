using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenFreq.Client.Models.OpenFreqLink;

// Messages of the OpenFreq Link, protocol v1.
// Every frame is {"type": "<snake_case>", "payload": {...}}; unknown types and fields are ignored.

/// <summary>The theater that the linked app shows. Paths are absolute.</summary>
public sealed record OpenFreqLinkTheater(string Name, string NewTerrainDir, string ObjectDir);

public sealed record OpenFreqLinkSession(string? Callsign, OpenFreqLinkTheater? Theater);

/// <summary>The OpenFreq server the linked app wants us on (`address` is host:port); the linked app connects and disconnects us.</summary>
public sealed record OpenFreqLinkVoiceServer(bool Connect, string? Address, string? Password);

/// <summary>One radio set in the linked app. <see cref="Id"/> keys PTT and RX.</summary>
public sealed record OpenFreqLinkSlot(
    string Id,
    string Label,
    bool On,
    long FrequencyHz,
    float Volume,
    bool Squelch,
    float PowerW,
    string Preset)
{
    /// <summary>OpenFreq frequencies are whole kHz; 6.25 kHz steps round to the nearest kHz.</summary>
    public int FrequencyKhz => (int)Math.Round(FrequencyHz / 1000.0, MidpointRounding.AwayFromZero);
}

/// <summary>The radio antenna in BMS sim coords: x north, y east, z down; feet and feet per second.</summary>
/// <param name="Vehicle">The vehicle the player sits in, the same ID for everyone in it. "" on foot, null if not known.</param>
/// <param name="InHatch">The player's head is outside the vehicle, in a roof hatch.</param>
/// <param name="YawDeg">Where the player looks, in degrees clockwise from north. Null from an app that doesn't send it.</param>
public sealed record OpenFreqLinkPose(double XFt, double YFt, double ZFt, double VxFps, double VyFps, double VzFps,
    double? YawDeg = null, string? Vehicle = null, bool InHatch = false);

/// <summary>The linked app's answer to our hello.</summary>
/// <param name="Pid">The linked app's process, for capturing its sound. Null from an app that doesn't send it.</param>
public sealed record OpenFreqLinkWelcome(int Protocol, string App, string Version, int? Pid = null);
public sealed record OpenFreqLinkWorld(bool InWorld);
public sealed record OpenFreqLinkRadios(List<OpenFreqLinkSlot> Slots);
public sealed record OpenFreqLinkPtt(string Slot, bool Down);

/// <summary>The player's switch for clear voice: talking in person to players nearby.</summary>
public sealed record OpenFreqLinkClearVoice(bool On);

/// <summary>Our answer: whether the player's voice is going out to players nearby right now.</summary>
public sealed record OpenFreqLinkClearVoiceState(bool Sending);
public sealed record OpenFreqLinkError(string Code, string Message);

public sealed record OpenFreqLinkHello(int Protocol, string Client, string Version);

/// <summary>OpenFreq server connection state reported to the link peer.</summary>
/// <param name="Server">disconnected, connecting, connected or authenticated</param>
public sealed record OpenFreqLinkStatus(string Server, string? Error, string? DisplayName);

/// <summary>Reception on a radio slot.</summary>
/// <param name="Signal">Received signal strength 0–1</param>
/// <param name="Talker">Display name of the peer being heard</param>
public sealed record OpenFreqLinkRx(string Slot, float Signal, string? Talker);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(OpenFreqLinkWelcome))]
[JsonSerializable(typeof(OpenFreqLinkSession))]
[JsonSerializable(typeof(OpenFreqLinkVoiceServer))]
[JsonSerializable(typeof(OpenFreqLinkWorld))]
[JsonSerializable(typeof(OpenFreqLinkRadios))]
[JsonSerializable(typeof(OpenFreqLinkPtt))]
[JsonSerializable(typeof(OpenFreqLinkPose))]
[JsonSerializable(typeof(OpenFreqLinkClearVoice))]
[JsonSerializable(typeof(OpenFreqLinkClearVoiceState))]
[JsonSerializable(typeof(OpenFreqLinkError))]
[JsonSerializable(typeof(OpenFreqLinkHello))]
[JsonSerializable(typeof(OpenFreqLinkStatus))]
[JsonSerializable(typeof(OpenFreqLinkRx))]
internal partial class OpenFreqLinkJsonContext : JsonSerializerContext;

public static class OpenFreqLinkProtocol
{
    public const int Version = 1;
    public const string Path = "/openfreq/v1";
    public const int DefaultPort = 10000;

    /// <summary>
    /// Parses one frame from the linked app into its payload record. Unknown types give null.
    /// </summary>
    /// <exception cref="JsonException">The frame is not valid JSON or a known payload is malformed</exception>
    public static object? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
            throw new JsonException("Frame without a type");

        root.TryGetProperty("payload", out var payload);
        var context = OpenFreqLinkJsonContext.Default;
        return typeElement.GetString() switch
        {
            "welcome" => Required(payload.Deserialize(context.OpenFreqLinkWelcome)),
            "session" => Required(payload.Deserialize(context.OpenFreqLinkSession)),
            "server" => Required(payload.Deserialize(context.OpenFreqLinkVoiceServer)),
            "world" => Required(payload.Deserialize(context.OpenFreqLinkWorld)),
            "radios" => Required(payload.Deserialize(context.OpenFreqLinkRadios)),
            "ptt" => Required(payload.Deserialize(context.OpenFreqLinkPtt)),
            "pose" => Required(payload.Deserialize(context.OpenFreqLinkPose)),
            "clear_voice" => Required(payload.Deserialize(context.OpenFreqLinkClearVoice)),
            "error" => Required(payload.Deserialize(context.OpenFreqLinkError)),
            _ => null
        };
    }

    private static T Required<T>(T? value) where T : class =>
        value ?? throw new JsonException($"Missing payload for {typeof(T).Name}");

    public static string Hello(string clientVersion) =>
        Frame("hello", new OpenFreqLinkHello(Version, "OpenFreq", clientVersion), OpenFreqLinkJsonContext.Default.OpenFreqLinkHello);

    public static string Status(OpenFreqLinkStatus status) =>
        Frame("status", status, OpenFreqLinkJsonContext.Default.OpenFreqLinkStatus);

    public static string Rx(OpenFreqLinkRx rx) =>
        Frame("rx", rx, OpenFreqLinkJsonContext.Default.OpenFreqLinkRx);

    public static string ClearVoice(OpenFreqLinkClearVoiceState state) =>
        Frame("clear_voice", state, OpenFreqLinkJsonContext.Default.OpenFreqLinkClearVoiceState);

    private static string Frame<T>(string type, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WritePropertyName("payload");
            JsonSerializer.Serialize(writer, payload, typeInfo);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
