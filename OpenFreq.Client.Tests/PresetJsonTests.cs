using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Models;
using OpenFreqAudio;
using OpenFreqClient.Json;
using OpenFreqClient.Models;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Tests that the configuration file saves a location's preset by name, and loads it as the preset in code.
/// </summary>
public class PresetJsonTests
{
    private static AppConfiguration WithPreset(RadioStationPreset preset) => new()
    {
        Locations =
        [
            new LocationData { Name = "GCI", RadioStationData = new RadioStationData { Preset = preset, Ppm = 0 } }
        ]
    };

    private static RadioStationPreset LoadedPreset(string json, ILogger? logger = null) =>
        new Json(logger).Deserialize<AppConfiguration>(json)!.Locations[0].RadioStationData.Preset;

    [Fact]
    public void SavesOnlyTheName()
    {
        var json = new Json().Serialize(WithPreset(RadioStationPresets.GCI_HighTower));

        using var doc = JsonDocument.Parse(json);
        var preset = doc.RootElement.GetProperty("Locations")[0].GetProperty("RadioStationData").GetProperty("Preset");
        Assert.Equal(JsonValueKind.String, preset.ValueKind);
        Assert.Equal(RadioStationPresets.GCI_HighTower.Name, preset.GetString());
    }

    [Fact]
    public void LoadsASavedNameAsThePresetInCode()
    {
        var json = new Json().Serialize(WithPreset(RadioStationPresets.GCI_HighTower));

        Assert.Same(RadioStationPresets.GCI_HighTower, LoadedPreset(json));
    }

    [Fact]
    public void LoadsAnOldSavedObjectAsThePresetInCode()
    {
        // Older versions saved the whole preset, with the per-band fields that later versions replaced.
        // The nested name comes first, to show that only the preset's own name counts.
        const string json = """
            {"Locations":[{"Name":"GCI","RadioStationData":{"Type":2,"Preset":{
              "Nested":{"Name":"Not this one"},"Name":"FACC","Category":"Ground Military",
              "AntennaElevation_m":10,"TxPower_VHF_W":50,"RxSensitivity_VHF_dBm":-113,
              "TxPower_UHF_W":30,"RxSensitivity_UHF_dBm":-110,"MinPpm":1,"MaxPpm":4,
              "Description":"Forward Air Control Center - Standard mast","AmbientNoiseType":0},
              "Ppm":1.5}}]}
            """;

        Assert.Same(RadioStationPresets.FACC_Standard, LoadedPreset(json));
    }

    [Theory]
    [InlineData("\"Zeppelin\"")]
    [InlineData("{\"Name\":\"Zeppelin\",\"RxSensitivity_VHF_dBm\":-90}")]
    public void UnknownNameLoadsTheDefaultAndWarns(string savedPreset)
    {
        var log = new CapturingLogger<PresetJsonTests>();
        var json = $$$"""{"Locations":[{"Name":"GCI","RadioStationData":{"Preset":{{{savedPreset}}},"Ppm":0}}]}""";

        Assert.Same(RadioStationPresets.AWACS, LoadedPreset(json, log));

        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Single(warnings);
        Assert.Contains("Zeppelin", warnings[0].Message);
    }
}
