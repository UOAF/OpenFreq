using System.Collections.Generic;
using OpenFreq.Client.Models;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreqClient.Models;

public class OpenFreqSettings
{
    public string OpenFreqServerAddress { get; set; } = "";
    public string OpenFreqPassword { get; set; } = "";
    public List<string> OpenFreqServerAddressHistory { get; set; } = [];

    public IOpenFreqService.Mode OwnPositionMode { get; set; } = IOpenFreqService.Mode.BMS;
    /// <summary>The OpenFreq Link port on 127.0.0.1 (OpenFreq Link mode).</summary>
    public int OpenFreqLinkPort { get; set; } = OpenFreq.Client.Models.OpenFreqLink.OpenFreqLinkProtocol.DefaultPort;
    public string TacviewServerAddress { get; set; } = "";
    public string TacviewServerPassword { get; set; } = "";
    public List<string> TacviewServerAddressHistory { get; set; } = [];

    public string HeightmapPath { get; set; } = "";

    public string InputDeviceName { get; set; } = "";
    public string OutputDeviceName { get; set; } = "";
    public string SelectedTheater { get; set; } = "Korea KTO";
    public string MapLayer { get; set; } = "Carto";

    public int BmsRadio1Pan { get; set; } // 0 == center
    public int BmsRadio2Pan { get; set; }

    public HotkeyBinding? BmsSquelchUhfHotkey { get; set; }
    public HotkeyBinding? BmsSquelchVhfHotkey { get; set; }

    // Window Position & Size
    public int? Left { get; set; }
    public int? Top { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? WindowState { get; set; }
    public int? MaximizedScreenX { get; set; }
    public int? MaximizedScreenY { get; set; }
    public int? MaximizedScreenWidth { get; set; }
    public int? MaximizedScreenHeight { get; set; }
    public string DisplayName { get; set; } = "Unnamed";
    public bool SidetoneEnabled { get; set; } = false;
    public bool MicNormalizationEnabled { get; set; } = true;
    public double SidetoneVolume { get; set; } = 0.4;
    public double MasterVolume { get; set; } = 1.0;
    public double AmbientNoiseVolume { get; set; } = 1.0;
    public bool GameAudioEnabled { get; set; } = true;
    public double GameAudioLevel { get; set; } = 1.0;
    public bool AutoRecordInGameMode { get; set; } = false;
    public string RecordingPath { get; set; } = "";
    public IOpenFreqService.CaptureSink CaptureSink { get; set; } = IOpenFreqService.CaptureSink.File;
    public string MonitorDeviceName { get; set; } = "";
    public double OwnVoiceSfxVolume { get; set; } = 1.0;
    public bool? DarkMode { get; set; }
    public bool MinimizeOnConnect { get; set; } = true;
}
