using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using FalconBmsDataService.Models;
using FalconBmsDataService.Services;
using FalconRadioService.Models;
using FalconRadioService.Services;
using ManagedBass;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Models;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Client.Terrain;
using OpenFreq.Common;
using OpenFreq.Services.Acmi;
using OpenFreqAudio;
using OpenFreqAudio.TerrainSampling;
using OpenFreqClient.Models;
using OpenFreqClient.Services.Audio;
using OpenFreqClient.Services.Interfaces;
using ErrorEventArgs = OpenFreq.Common.ErrorEventArgs;

namespace OpenFreqClient.Services;

/// <summary>
/// Service that integrates OpenFreqClient with BASS audio system and manages communication state
/// </summary>
public class OpenFreqService : IOpenFreqService
{
    public IOpenFreqService.OpenFreqStatus Status { get; set; } = IOpenFreqService.OpenFreqStatus.Disconnected;

    private IRtcClient? _client;
    private int _recordHandle;

    // Our own ID and name, for our PTT lines. LogOwnPtt reads them inside the lock of _transmissions,
    // on a different thread than the writes. A disconnect ends our transmissions, and _client can be gone then,
    // so we keep the ID after a disconnect.
    private volatile string? _ownPeerId;
    private volatile string? _ownDisplayName;

    // Which slots are transmitting, and on which frequency.
    private readonly ActiveTransmissions _transmissions;

    // Serializes join, leave, start and stop. Each makes its decisions about _tunedSlots and
    // _transmissions under this lock, and hands the client whatever server messages they call for
    // before releasing it. The client sends messages in the order it's given them, so the server
    // sees them in the order they were decided.
    private readonly Lock _signalingLock = new();
    /// <summary>Held while the game mode is read and queued for the server, so the newest mode is always sent last.</summary>
    private readonly Lock _modeUpdateLock = new();

    private class TunedFrequencyData(RadioStationData radioStation)
    {
        public RadioStationData RadioStation { get; } = radioStation;

        // Sends the preset's noise figure to this slot's receiver. Kept so that a leave can unsubscribe it.
        public PropertyChangedEventHandler? PresetChanged { get; set; }
    }

    // Keyed by (frequencyKhz, slotId) so multiple radio sets can tune the same frequency independently.
    private readonly ConcurrentDictionary<(int FreqKhz, Guid SlotId), TunedFrequencyData> _tunedSlots = new();

    // The location whose ambient SFX the capture puts on our own voice: the last one we transmitted
    // from, or before that, the first one we tuned. The capture plays those SFX continuously,
    // so it needs one before we first key up.
    private RadioStationData? _ownVoiceStation;
    private readonly Lock _ownVoiceStationLock = new();

    private bool IsAnySlotTuned(int frequencyKhz) =>
        _tunedSlots.Keys.Any(k => k.FreqKhz == frequencyKhz);

    private TunedFrequencyData? GetAnyTunedSlot(int frequencyKhz) =>
        _tunedSlots.FirstOrDefault(kvp => kvp.Key.FreqKhz == frequencyKhz).Value;

    private List<Guid> SlotsTunedTo(int frequencyKhz) =>
        _tunedSlots.Keys.Where(k => k.FreqKhz == frequencyKhz).Select(k => k.SlotId).ToList();


    private IPlaybackService? _playbackService;
    private readonly Lock _streamCreationLock = new();

    private ISignalCalculator? _signalCalculator;
    // Physics holds this lock while it uses _signalCalculator, so a terrain load cannot dispose it during a calculation.
    private readonly Lock _signalCalculatorLock = new();
    // A terrain load takes seconds, so loads use their own lock and hold _signalCalculatorLock only for the swap.
    private readonly Lock _terrainLoadLock = new();
    // The files of the loaded terrain, or null if none is loaded
    private TheaterTerrainFiles? _loadedTerrainFiles;
    // The size of the loaded heightmap. Assume the stock size until we load one.
    private volatile BmsHeightmapConverter _heightmap = BmsHeightmapConverter.Default;
    private readonly IAcmiClientService _acmiClientService;
    private readonly SignalStrengthTracker _signalStrengthTracker;

    private int _recordingDeviceIndex;

    public int RecordingDeviceIndex
    {
        get => _recordingDeviceIndex;
        set
        {
            _recordingDeviceIndex = value;
            // If a recording session is already active, migrate it to the new device immediately.
            // Without this, the live recording stream keeps using the old (potentially dead) device
            // until the user stops and restarts transmission.
            if (_recordHandle != 0)
            {
                _logger.LogInformation(
                    "Recording device changed to BASS index {Index} while recording active — restarting capture",
                    value);
                RestartRecordingOnNewDevice(value);
            }
        }
    }

    private int _playbackDeviceIndex;

    private readonly Dictionary<string, Dictionary<int, string>>
        _peerStreams = new(); // Holds all peer streams, ordered by peer ID and frequency


    // Cache for audio params: Key is (PeerId, FrequencyKhz)
    private readonly ConcurrentDictionary<(string PeerId, int FrequencyKhz), AudioParamsCacheEntry> _audioParamsCache =
        new();

    // Peers whose PTT is keyed on a frequency we're on, with the display name to log them by. Heartbeats repeat
    // "transmitting" every 333 ms, so only adding or removing an entry marks a PTT start or end.
    private readonly ConcurrentDictionary<(string PeerId, int FrequencyKhz), string> _talkingPeers = new();

    // Pre-allocated sidetone conversion buffer — reused every recording callback (single-threaded).
    private float[] _sidetonePushBuffer = new float[4800]; // 100ms @ 48kHz, grows if needed
    private readonly MicLevelNormalizer _micNormalizer = new(AudioFormat.SampleRate);

    // TX level telemetry, accumulated across the current talk-spurt and logged once when PTT drops.
    // Written only from the BASS record callback (single-threaded), read again after the callback
    // has been stopped, so no locking is needed.
    private long _txLevelSamples;
    private double _txRawSumSquares;
    private double _txSentSumSquares;
    private float _txRawPeak;
    private float _txSentPeak;
    private int _txRawClipped; // raw samples at full scale: the input clipped before we got it
    private bool _wasTransmitting; // whether the last callback was transmitting, to see a talk-spurt start

    // Cache duration - this effectively controls the rate of local physics calculations
    private readonly TimeSpan _audioParamsCacheDuration = TimeSpan.FromMilliseconds(50);

    // Physics re-runs at most every _audioParamsCacheDuration while a peer holds the PTT, so a
    // longer gap than that in the cadence means the next packet opens a new talk-spurt.
    private static readonly TimeSpan TalkspurtGap = TimeSpan.FromMilliseconds(AudioFormat.TalkspurtGapMs);

    // Cache cleanup
    private CancellationTokenSource? _cleanupCts;

    private readonly IRtcClientFactory _rtcClientFactory;
    private readonly IPlaybackServiceFactory _playbackServiceFactory;
    private readonly ISignalCalculatorFactory _signalCalculatorFactory;
    private readonly IOpenFreqLinkService? _openFreqLinkService;
    private readonly IGameAudioService? _gameAudio;
    private readonly ClearVoice? _clearVoice; // OpenFreq Link only

    // Whether this transmission carries the linked app's sound. Decided when it starts, on the record thread.
    private volatile bool _mixingGameAudio;

    public OpenFreqService(IFalconSharedMemoryService falconSharedMemoryService,
        IFalconRadioSharedMemoryService falconRadioSharedMemoryService, ILogger<OpenFreqService> logger,
        ILoggerFactory loggerFactory, IAcmiClientService acmiClientService,
        IRtcClientFactory rtcClientFactory, IPlaybackServiceFactory playbackServiceFactory,
        ISignalCalculatorFactory signalCalculatorFactory, IOpenFreqLinkService? openFreqLinkService = null,
        IGameAudioService? gameAudio = null)
    {
        _gameAudio = gameAudio;
        _openFreqLinkService = openFreqLinkService;
        if (_openFreqLinkService != null)
        {
            _openFreqLinkService.SessionChanged += OnOpenFreqLinkSessionChanged;
            _openFreqLinkService.InWorldChanged += OnOpenFreqLinkClearVoiceChanged;
            _openFreqLinkService.ClearVoiceChanged += OnOpenFreqLinkClearVoiceChanged;
            _clearVoice = new ClearVoice(_openFreqLinkService, OpenFreqLinkPosition, logger);
        }

        _falconSharedMemoryService = falconSharedMemoryService;
        _falconRadioSharedMemoryService = falconRadioSharedMemoryService;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _acmiClientService = acmiClientService;
        _rtcClientFactory = rtcClientFactory;
        _playbackServiceFactory = playbackServiceFactory;
        _signalCalculatorFactory = signalCalculatorFactory;

        // Playback mutes whatever we're transmitting on. Pushed from inside the table's lock, so
        // concurrent changes reach playback, and the log, in the order they happened.
        _transmissions = new ActiveTransmissions(change =>
        {
            _playbackService?.SetTransmittingFrequencies(change.Frequencies);
            LogOwnPtt(change);
        });

        // Initialize signal strength tracker with callback
        _signalStrengthTracker = new SignalStrengthTracker(
            onSignalStrengthChanged: (frequencyKhz, strengthData) =>
            {
                WeakReferenceMessenger.Default.Send(
                    new SignalStrengthTracker.SignalStrengthUpdateMessage(frequencyKhz, strengthData.StrengthPercent,
                        strengthData.SnrDb));
            },
            updateIntervalMs: 100, // UI update rate
            signalTimeoutMs: 500 // How long until "no signal"
        );
    }

    public int PlaybackDeviceIndex
    {
        get => _playbackDeviceIndex;
        set
        {
            _playbackDeviceIndex = value;
            _playbackService?.ChangeOutputDevice(_playbackDeviceIndex);
        }
    }

    public bool Apply3dAudioEffects
    {
        get;
        set
        {
            bool was = field;
            field = value;
            _playbackService?.Apply3dEffects = value;

            // "Game mode" = 3D effects on. This is the unified signal for both BMS (driven by
            // flying state) and GCI (toggled manually), so auto-record keys off it rather than
            // the BMS-only flying state. Only react to real transitions.
            if (AutoRecordInGameMode && was != value)
            {
                if (value && IsConnected) StartRecording();
                else if (!value) StopRecording();
            }
        }
    }

    public bool SidetoneEnabled
    {
        get;
        set
        {
            field = value;
            if (_playbackService != null) _playbackService.SidetoneEnabled = value;
        }
    }

    public bool MicNormalizationEnabled
    {
        get;
        set
        {
            field = value;
            // Continuous capture (for noise-floor tracking) is tied to this toggle, so the
            // mic stream needs to open/close when it flips while connected and idle.
            UpdateMicCaptureState();
        }
    } = true;

    public double SidetoneVolume
    {
        get => field;
        set
        {
            field = value;
            if (_playbackService != null) _playbackService.SidetoneVolume = (float)value;
        }
    } = 0.4;

    public double MasterVolume
    {
        get => field;
        set
        {
            field = value;
            if (_playbackService != null) _playbackService.MasterVolume = (float)value;
        }
    } = 1.0;

    public double AmbientNoiseVolume
    {
        get => field;
        set
        {
            field = value;
            if (_playbackService != null) _playbackService.AmbientNoiseVolume = (float)value;
        }
    } = 1.0;

    public bool GameAudioEnabled
    {
        get => _gameAudio?.Enabled ?? false;
        set => _gameAudio?.Enabled = value;
    }

    public double GameAudioLevel
    {
        get => _gameAudio?.Level ?? 1.0;
        set => _gameAudio?.Level = value;
    }

    /// <summary>When true, capture auto-starts on entering game mode (flight) and auto-stops on leaving it.</summary>
    public bool AutoRecordInGameMode { get; set; }

    /// <summary>Wet/dry blend (0..1) of the ambient SFX on own voice in the capture. The radio tone stays at 0.</summary>
    public double OwnVoiceSfxVolume
    {
        get => field;
        set
        {
            field = value;
            if (_playbackService != null) _playbackService.OwnVoiceSfxVolume = (float)value;
        }
    } = 1.0;

    /// <summary>Selects the capture output: file or playback device.</summary>
    public IOpenFreqService.CaptureSink Sink { get; set; } = IOpenFreqService.CaptureSink.File;

    /// <summary>BASS device index the capture mix is streamed to when <see cref="Sink"/> is Device.</summary>
    public int MonitorDeviceIndex { get; set; }

    /// <summary>Directory recordings are written to. Created if missing. Blank → "recordings" next to the executable.</summary>
    public string RecordingPath { get; set; } = "";

    /// <summary>True while a capture (file or device) is in progress.</summary>
    public bool IsRecording => _playbackService?.IsCapturing ?? false;

    /// <summary>Raised when recording starts (true) or stops (false).</summary>
    public event EventHandler<bool>? RecordingStateChanged;

    private bool _isInitialized;

    private readonly IFalconSharedMemoryService _falconSharedMemoryService;
    private readonly IFalconRadioSharedMemoryService _falconRadioSharedMemoryService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<OpenFreqService> _logger;

    // Events for UI updates
    public IOpenFreqService.Mode OwnPositionMode { get; private set; }
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;
    public event EventHandler<string>? StatusMessageReceived;
    public event EventHandler<string>? AudioPlaybackErrorOccurred;
    public event EventHandler<FrequencyConnectionStatusEventArgs>? FrequencyConnectionStatusChanged;
    public event EventHandler<FrequencyTransmissionStatusEventArgs>? FrequencyTransmissionStatusChanged;
    public event EventHandler<FrequencyJoinedEventArgs>? FrequencyJoined;
    public event EventHandler<PeerEventArgs>? PeerJoined;
    public event EventHandler<PeerEventArgs>? PeerLeft;
    public event EventHandler<PeerActivityEventArgs>? PeerActivityReceived;
    public event EventHandler<AllPeersStatusEventArgs>? AllPeersStatusChanged;

    public bool IsConnected => _client?.IsConnected ?? false;
    public bool IsAuthenticated => _client?.IsAuthenticated ?? false;
    public string? PeerId => _client?.MyPeerId;

    /// <summary>
    /// Initialize the service with server settings and audio devices
    /// </summary>
    public async Task Initialize(OpenFreqSettings settings, int recordingDeviceIndex, int playbackDeviceIndex)
    {
        if (_isInitialized)
        {
            _logger.LogDebug("Calling Shutdown from Initialize");
            await Shutdown();
        }

        // In BMS mode: use Nickname from connection params (= LogBook.Callsign(), set by BMS
        // before AttemptToConnect fires). LogbookName is from the Telemetry struct which is
        // initialised to "Wot Pilot?!" and only written after ClientReady() — too late.
        // NEVER fall back to settings.DisplayName in BMS mode — that is the manually-entered
        // GCI name. If Nickname is unavailable (ConnectionParameters reset between RCC close
        // and next poll), connect with an empty placeholder; UpdateDisplayNameAsync() will
        // push the real callsign immediately after authentication.
        // In OpenFreq Link mode, the linked app's callsign wins when it sends one.
        var myDisplayName = settings.OwnPositionMode switch
        {
            IOpenFreqService.Mode.BMS => _falconRadioSharedMemoryService.ConnectionParameters?.Nickname ?? string.Empty,
            IOpenFreqService.Mode.Link when !string.IsNullOrWhiteSpace(_openFreqLinkService?.Session?.Callsign) =>
                _openFreqLinkService!.Session!.Callsign!,
            _ => settings.DisplayName
        };
        _ownDisplayName = myDisplayName;

        // Create client with server settings
        _logger.LogDebug("Creating new client");
        _client = _rtcClientFactory.Create(_loggerFactory,
            settings.OpenFreqServerAddress, settings.OpenFreqPassword, myDisplayName);
        _client.GameTimeSeconds = GameTimeSeconds;
        _logger.LogDebug("Client created: {ClientHashCode}", _client.GetHashCode());

        // Subscribe to client events
        _client.ConnectionStateChanged += OnClientConnectionStateChanged;
        _client.Authenticated += OnClientAuthenticated;
        _client.FrequencyJoined += OnClientFrequencyJoined;
        _client.FrequencyLeft += OnClientFrequencyLeft;
        _client.PeerJoined += OnClientPeerJoined;
        _client.PeerLeft += OnClientPeerLeft;
        _client.TransmissionStateChanged += OnClientTransmissionStatusChanged;
        _client.PeerTransmissionStateChanged += OnClientPeerTransmissionStatusChanged;
        _client.AudioDataReceived += OnClientAudioDataReceived;
        _client.AllPeersStatusUpdateReceived += OnAllPeersStatusUpdateReceived;
        _client.ErrorOccurred += OnClientErrorOccurred;

        RecordingDeviceIndex = recordingDeviceIndex;
        var previousPlaybackDeviceIndex = _playbackDeviceIndex;
        _playbackDeviceIndex = playbackDeviceIndex;

        if (_playbackService == null)
        {
            // First initialization: create RadioPlayback and init BASS device.
            _playbackService = _playbackServiceFactory.Create(_loggerFactory, playbackDeviceIndex);
            _playbackService.UserFacingError += OnPlaybackUserFacingError;
            _playbackService.Initialize();
            _logger.LogInformation("Playback Service initialized");
        }
        else if (previousPlaybackDeviceIndex != playbackDeviceIndex)
        {
            // Device changed: switch without tearing down BASS entirely.
            _logger.LogWarning(
                "Playback device changed {Old}→{New} — calling ChangeOutputDevice",
                previousPlaybackDeviceIndex, playbackDeviceIndex);
            _playbackService.UserFacingError += OnPlaybackUserFacingError;
            _playbackService.ChangeOutputDevice(playbackDeviceIndex);
        }
        else
        {
            // Same device, same instance — streams already stopped in Shutdown(). Just re-subscribe.
            _playbackService.UserFacingError += OnPlaybackUserFacingError;
            // Guard against the master stream having been stopped during the previous session
            _playbackService.EnsureMasterStreamRunning();
        }

        _playbackService.Apply3dEffects = Apply3dAudioEffects;
        _playbackService.SidetoneEnabled = SidetoneEnabled;
        _playbackService.SidetoneVolume = (float)SidetoneVolume;
        _playbackService.AmbientNoiseVolume = (float)AmbientNoiseVolume;
        _playbackService.OwnVoiceSfxVolume = (float)OwnVoiceSfxVolume;
        UpdateOwnVoiceAmbient();
        _isInitialized = true;

        _falconSharedMemoryService.FlyingStateChanged += OnFlyingStateChanged;
        _falconSharedMemoryService.StateChanged += OnFalconStateChanged;

        // Initialize Audio Params cache cleanup
        _cleanupCts = new CancellationTokenSource();
        _ = CleanupAudioParamsCacheAsync(_cleanupCts.Token);

        OnStatusMessage("OpenFreq service initialized");
    }

    private void OnFalconStateChanged(object? sender, ServiceStateChangedEventArgs e)
    {
        // BMS process died: the shared-memory service goes Connected -> Disconnected.
        // In BMS mode, tear down our session cleanly (stop recording, drop transmissions, clear tuned slots/streams, disconnect from the server)
        if (e is { OldState: ServiceState.Connected, NewState: ServiceState.Disconnected } &&
            OwnPositionMode == IOpenFreqService.Mode.BMS)
        {
            _logger.LogInformation("BMS process gone - disconnecting and resetting OpenFreq state");
            OnStatusMessage("BMS closed - disconnecting");
            // Fire-and-forget: StateChanged is raised from the polling thread, so we must  not block it on the async disconnect
            _ = Task.Run(async () =>
            {
                try
                {
                    await DisconnectAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error disconnecting after BMS process exit");
                }
            });

            return;
        }

        if (e.NewState == ServiceState.Connected)
        {
            LoadBmsHeightmap();
        }
    }

    private void OnFlyingStateChanged(object? sender, FlyingStateChangedEventArgs e)
    {
        // Auto-record keys off Apply3dAudioEffects ("game mode"), which BMS flying state drives,
        // so it is handled there — not here. This handler only loads the heightmap on takeoff.
        if (e is not { OldFlyingState: false, NewFlyingState: true }) return;
        LoadBmsHeightmap();
    }

    /// <summary>
    /// Loads the terrain of the theater that BMS runs.
    /// </summary>
    private void LoadBmsHeightmap()
    {
        var theater = _falconSharedMemoryService.TheaterInfo;
        if (theater == null) return;
        _logger.LogInformation("BMS runs theater {Theater}: terrain folder {TerrainDir}, objects folder {ObjectDir}, Data folder {DataDir}",
            theater.Name ?? "unknown", theater.TerrainDir, theater.ObjectDir ?? "unknown", theater.DataDir ?? "unknown");

        var files = BmsTheaterPaths.Resolve(theater, BmsDetectionService.GetBmsDirectory(), _logger);
        if (!File.Exists(files.HeightmapPath))
        {
            _logger.LogError("Could not find heightmap path: {heightmapPath}", files.HeightmapPath);
            return;
        }

        LoadHeightmap(files);
    }

    public async Task Shutdown()
    {
        _logger.LogDebug("Shutdown called - IsInitialized: {IsInitialized}", _isInitialized);
        if (!_isInitialized) return;

        try
        {
            // Drop any transmissions before closing the mic, since ending the last one re-evaluates
            // capture. The client goes away below, so there are no server stops to send.
            EndAllTransmissionsLocally();
            _clearVoice?.Reset(_playbackService);

            // Stop continuous mic capture explicitly: client events are unsubscribed below
            // before the disconnect, so the event-driven close path won't run here.
            StopMicCapture();

            if (_playbackService != null)
            {
                // Always stop recording before tearing streams down.
                StopRecording();
                _playbackService.UserFacingError -= OnPlaybackUserFacingError;
                // Stop individual streams without freeing the BASS device — RadioPlayback is
                // kept alive so the next Initialize() can reuse it without Bass.Free()+Bass.Init().
                // Full StopAll() (Bass.Free) only happens on device change or app Dispose().
                var activeStreams = _playbackService.GetActiveStreams();
                foreach (var streamId in activeStreams)
                    await _playbackService.StopStream(streamId);
            }

            if (_client != null)
            {
                // Unsubscribe from events before disposing
                _client.ConnectionStateChanged -= OnClientConnectionStateChanged;
                _client.Authenticated -= OnClientAuthenticated;
                _client.FrequencyJoined -= OnClientFrequencyJoined;
                _client.FrequencyLeft -= OnClientFrequencyLeft;
                _client.PeerJoined -= OnClientPeerJoined;
                _client.PeerLeft -= OnClientPeerLeft;
                _client.TransmissionStateChanged -= OnClientTransmissionStatusChanged;
                _client.PeerTransmissionStateChanged -= OnClientPeerTransmissionStatusChanged;
                _client.AudioDataReceived -= OnClientAudioDataReceived;
                _client.ErrorOccurred -= OnClientErrorOccurred;

                _logger.LogDebug("Disconnecting client: {ClientHashCode}", _client.GetHashCode());
                await _client.DisconnectAsync();
                Status = IOpenFreqService.OpenFreqStatus.Disconnected;
                _logger.LogDebug("Disposing client: {ClientHashCode}", _client.GetHashCode());
                _client.Dispose();
                _client = null;
            }

            // Unsubscribe falcon shared memory events — subscribed on every Initialize,
            // so must be unsubscribed here to prevent accumulation across reconnects.
            _falconSharedMemoryService.FlyingStateChanged -= OnFlyingStateChanged;
            _falconSharedMemoryService.StateChanged -= OnFalconStateChanged;

            // The client events were unsubscribed above, so OnClientConnectionStateChanged won't end these.
            EndPeerPtts(_ => true, "we disconnected");

            _peerStreams.Clear();
            _isInitialized = false;
            _logger.LogDebug("Shutdown complete");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Shutdown exception");
            throw;
        }
    }

    /// <summary>
    /// Connect to the OpenFreq server
    /// </summary>
    public async Task ConnectAsync(TimeSpan? connectTimeout = null)
    {
        if (!_isInitialized || _client == null)
        {
            throw new InvalidOperationException("Service not initialized. Call Initialize() first.");
        }

        OnStatusMessage($"Connecting to OpenFreq server {_client.ServerIp}...");
        Status = IOpenFreqService.OpenFreqStatus.Connecting;
        await _client.ConnectAsync(connectTimeout);
    }

    /// <summary>
    /// Make <paramref name="station"/> the source of our own voice's ambient SFX in the capture,
    /// and follow its preset from then on. With <paramref name="onlyIfUnset"/>, keep the current
    /// station if we already have one.
    /// </summary>
    private void SetOwnVoiceStation(RadioStationData station, bool onlyIfUnset = false)
    {
        lock (_ownVoiceStationLock)
        {
            if (ReferenceEquals(station, _ownVoiceStation) || (onlyIfUnset && _ownVoiceStation != null)) return;
            if (_ownVoiceStation != null) _ownVoiceStation.PropertyChanged -= OnOwnVoiceStationChanged;
            _ownVoiceStation = station;
            station.PropertyChanged += OnOwnVoiceStationChanged;
        }

        UpdateOwnVoiceAmbient();
    }

    private void OnOwnVoiceStationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RadioStationData.Preset)) UpdateOwnVoiceAmbient();
    }

    private void UpdateOwnVoiceAmbient()
    {
        lock (_ownVoiceStationLock)
        {
            if (_playbackService != null && _ownVoiceStation != null)
                _playbackService.OwnVoiceAmbient = _ownVoiceStation.Preset.AmbientNoiseType;
        }
    }

    /// <summary>
    /// Start a combined session recording (incoming as heard + own voice with the radio tone)
    /// to a timestamped Ogg Opus .ogg file. No-op if already recording or the
    /// playback subsystem is not initialized.
    /// </summary>
    public void StartRecording()
    {
        if (_playbackService == null || _playbackService.IsCapturing) return;

        try
        {
            if (Sink == IOpenFreqService.CaptureSink.Device)
            {
                _playbackService.StartMonitor(MonitorDeviceIndex);
                if (!_playbackService.IsMonitoring) return; // start failed; error already surfaced
                OnStatusMessage("Streaming audio to monitor device");
            }
            else
            {
                var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
                var dir = string.IsNullOrWhiteSpace(RecordingPath)
                    ? Path.Combine(exeDir, "recordings")
                    : RecordingPath;
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"OpenFreq_{DateTime.UtcNow:yyyyMMddTHHmmss}Z.ogg");
                _playbackService.StartRecording(file);
                if (!_playbackService.IsRecording) return; // start failed; error already surfaced
                OnStatusMessage($"Recording to {file}");
            }

            RecordingStateChanged?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start capture");
            OnStatusMessage($"Failed to start capture: {ex.Message}");
        }
    }

    /// <summary>Stop the current capture. Always honoured (manual stop overrides auto). No-op if idle.</summary>
    public void StopRecording()
    {
        if (_playbackService is not { IsCapturing: true }) return;
        _playbackService.StopRecording();
        _playbackService.StopMonitor();
        OnStatusMessage("Recording stopped");
        RecordingStateChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Disconnect from the server
    /// </summary>
    public async Task DisconnectAsync()
    {
        if (_client == null) return;

        // Always stop recording when disconnecting.
        StopRecording();

        // Stop all transmissions
        TransmissionChange ended;
        Task stops;
        lock (_signalingLock)
        {
            ended = _transmissions.EndAll();
            stops = SendTransmissionStops(ended.Stopped);
        }

        AfterTransmissionsEnded(ended);
        await stops;

        _clearVoice?.Reset(_playbackService);
        await _client.DisconnectAsync();
        lock (_signalingLock)
        {
            ClearTunedSlots();
        }

        // Stop orphaned BASS streams before clearing the tracking dict.
        // PeerLeft events may not fire on abrupt disconnects; stopping here ensures
        // RadioPlayback stays clean so it can be reused on the next connect.
        if (_playbackService != null)
        {
            foreach (var freqs in _peerStreams.Values)
                foreach (var streamId in freqs.Values)
                    await _playbackService.StopStream(streamId);
        }

        _peerStreams.Clear();
        // Close continuous capture now that we're disconnected (also closed via the connection
        // event on unexpected drops, but be explicit on the graceful path).
        StopMicCapture();
        OnStatusMessage("Disconnected from OpenFreq server");
        Status = IOpenFreqService.OpenFreqStatus.Disconnected;
    }

    /// <summary>
    /// Send the noise figure of the slot's preset to its receiver now, and again each time its location
    /// changes preset, until <see cref="StopFollowingPreset"/>.
    /// </summary>
    private void FollowPresetNoiseFigure(int frequencyKhz, Guid slotId, TunedFrequencyData tuned)
    {
        var station = tuned.RadioStation;
        tuned.PresetChanged = (_, e) =>
        {
            if (e.PropertyName == nameof(RadioStationData.Preset)) SendNoiseFigure();
        };
        station.PropertyChanged += tuned.PresetChanged;
        SendNoiseFigure();

        void SendNoiseFigure() =>
            _playbackService?.SetNoiseFigure(frequencyKhz, slotId, station.Preset.NoiseFigure_dB);
    }

    private static void StopFollowingPreset(TunedFrequencyData tuned)
    {
        if (tuned.PresetChanged != null) tuned.RadioStation.PropertyChanged -= tuned.PresetChanged;
    }

    /// <summary>Forget every tuned slot. Call this under <see cref="_signalingLock"/>.</summary>
    private void ClearTunedSlots()
    {
        foreach (var tuned in _tunedSlots.Values) StopFollowingPreset(tuned);
        _tunedSlots.Clear();
    }

    public bool IsFrequencyJoined(int frequencyKhz, Guid slotId)
    {
        return _tunedSlots.ContainsKey((frequencyKhz, slotId));
    }

    public IReadOnlyList<int> GetJoinedFrequencies(Guid slotId) =>
        _tunedSlots.Keys.Where(k => k.SlotId == slotId).Select(k => k.FreqKhz).ToList();

    /// <summary>
    /// Join a frequency channel for a specific radio slot.
    /// The signalling server is joined only on the first slot; subsequent slots on the same
    /// frequency reuse the existing server connection.
    /// </summary>
    public async Task JoinFrequencyAsync(int frequencyKhz, Guid slotId, RadioStationData radioStationData)
    {
        if (_client == null || !_client.IsAuthenticated)
        {
            _logger.LogWarning("Not joining frequency {FrequencyKhz}, client is not authenticated", frequencyKhz);
            return;
        }

        if (radioStationData == null)
        {
            _logger.LogWarning("Not joining frequency {FrequencyKhz}, RadioStationData is null", frequencyKhz);
            return;
        }

        if (frequencyKhz == ClearVoice.RoomKhz)
        {
            _logger.LogWarning("Not joining {FrequencyKhz}, it is reserved for clear voice", frequencyKhz);
            OnFrequencyConnectionStatusChanged(frequencyKhz, Channel.ChannelConnectionStatus.Disconnected, slotId,
                reason: "Reserved for clear voice");
            return;
        }

        bool refused;
        Task? serverJoin = null;
        lock (_signalingLock)
        {
            if (_tunedSlots.ContainsKey((frequencyKhz, slotId)))
            {
                _logger.LogDebug("Not joining frequency {FrequencyKhz} slot {SlotId}, already joined", frequencyKhz,
                    slotId);
                return;
            }

            // Every slot on a frequency must belong to the same location. Each location hands its cards one
            // shared RadioStationData, so a different instance means a different location. Receive physics
            // and the record callback both take our position from any slot on the frequency, which is only
            // right while they agree.
            refused = _tunedSlots.Any(kvp => kvp.Key.FreqKhz == frequencyKhz &&
                                             !ReferenceEquals(kvp.Value.RadioStation, radioStationData));
            if (!refused)
            {
                var isFirstSlot = !IsAnySlotTuned(frequencyKhz);

                // Set up local audio state BEFORE sending the join to the server
                var tuned = new TunedFrequencyData(radioStationData);
                _tunedSlots.TryAdd((frequencyKhz, slotId), tuned);
                SetOwnVoiceStation(radioStationData, onlyIfUnset: true);
                _signalStrengthTracker.SetSquelchState(frequencyKhz, false);
                // Before the tune, so that the slot's noise starts with this receiver's noise figure.
                FollowPresetNoiseFigure(frequencyKhz, slotId, tuned);
                _playbackService?.TuneFrequency(frequencyKhz, slotId);

                if (isFirstSlot) serverJoin = _client.JoinFrequencyAsync(frequencyKhz);
            }
        }

        if (refused)
        {
            _logger.LogWarning(
                "Not joining frequency {FrequencyKhz} slot {SlotId}, a card in another location already joined it",
                frequencyKhz, slotId);
            OnFrequencyConnectionStatusChanged(frequencyKhz, Channel.ChannelConnectionStatus.Disconnected, slotId,
                reason: "In use by another location");
            return;
        }

        if (serverJoin != null)
        {
            await serverJoin;
            OnStatusMessage($"Joined frequency {frequencyKhz / 1000.0:F3} MHz");
        }
        else
        {
            // Frequency already active on server — synthesise the connected event for this slot only.
            OnFrequencyConnectionStatusChanged(frequencyKhz, Channel.ChannelConnectionStatus.Connected, slotId);
            OnStatusMessage($"Tuned frequency {frequencyKhz / 1000.0:F3} MHz (additional slot)");
        }
    }

    /// <summary>
    /// Leave a frequency channel for a specific radio slot.
    /// The signalling server is left only when the last slot leaves.
    /// </summary>
    public async Task LeaveFrequencyAsync(int frequencyKhz, Guid slotId)
    {
        if (_client == null || !_client.IsAuthenticated)
        {
            _logger.LogWarning("Not leaving frequency {FrequencyKhz}, client is not authenticated", frequencyKhz);
            return;
        }

        TransmissionChange ended;
        Task stops;
        bool wasTuned;
        Task? serverLeave = null;
        lock (_signalingLock)
        {
            // Stop this slot's transmission if it's on the frequency being left. A slot that has
            // already moved to another frequency keeps transmitting there.
            ended = _transmissions.End(slotId, onFrequencyKhz: frequencyKhz);
            stops = SendTransmissionStops(ended.Stopped);

            // Nothing else to undo for a slot that never joined, or whose join was refused. Carrying on
            // could tell the server to leave a frequency we never joined.
            wasTuned = _tunedSlots.TryRemove((frequencyKhz, slotId), out var tuned);
            if (wasTuned)
            {
                StopFollowingPreset(tuned!);
                _playbackService?.UntuneFrequency(frequencyKhz, slotId);

                if (!IsAnySlotTuned(frequencyKhz))
                {
                    _signalStrengthTracker.RemoveFrequency(frequencyKhz);
                    serverLeave = _client.LeaveFrequencyAsync(frequencyKhz);
                }
            }
        }

        AfterTransmissionsEnded(ended);

        // Disconnect this slot before waiting on the server, so the UI updates promptly.
        if (wasTuned)
        {
            OnFrequencyConnectionStatusChanged(frequencyKhz, Channel.ChannelConnectionStatus.Disconnected, slotId);
        }

        await stops;

        if (serverLeave != null)
        {
            await serverLeave;
            OnStatusMessage($"Left frequency {frequencyKhz / 1000.0:F3} MHz");
        }
    }

    /// <summary>
    /// Start transmitting on a frequency from a specific radio slot.
    /// </summary>
    public async Task StartTransmissionAsync(int frequencyKhz, Guid slotId)
    {
        if (_client == null || _playbackService == null)
        {
            throw new InvalidOperationException("Service not initialized");
        }

        // While the client reconnects, it has no RTP sender and the server has no session for our start.
        // A key recorded now would send audio with no start once the link came back, so refuse it.
        // The release then has nothing to undo.
        if (!_client.IsConnected)
        {
            _logger.LogWarning("Not transmitting on {FrequencyKhz}, not connected to the server", frequencyKhz);
            return;
        }

        // Only a slot that tuned this frequency has the radio data the record callback sends with.
        // It's checked again under the lock below; checking here too avoids opening the mic for nothing.
        if (!_tunedSlots.ContainsKey((frequencyKhz, slotId)))
        {
            LogNotTuned();
            return;
        }

        // Make sure the mic stream is live. With normalization enabled it's usually already
        // open for continuous noise-floor tracking; otherwise this opens it just for the
        // duration of the transmission. It opens before the transmission is recorded, so a
        // failure leaves nothing to roll back and we never TX silence.
        if (!StartMicCapture()) return;

        TransmissionChange? change = null;
        Task stops = Task.CompletedTask;
        Task? serverStart = null;
        lock (_signalingLock)
        {
            // A leave may have untuned the slot since the check above.
            if (_tunedSlots.TryGetValue((frequencyKhz, slotId), out var tuned))
            {
                change = _transmissions.Start(slotId, frequencyKhz);
                SetOwnVoiceStation(tuned.RadioStation);

                // On the idle → transmitting edge, mark the start time.
                if (change.WasIdle) _client.MarkTransmitStartTime();

                // The slot was transmitting on another frequency. Stop that one if no other slot holds it.
                stops = SendTransmissionStops(change.Stopped);

                // Nothing to tell the server if another slot already holds this frequency, or on a repeated start.
                if (change.Started.Count > 0)
                    serverStart = _client.StartTransmissionAsync(frequencyKhz, Apply3dAudioEffects);
            }
        }

        if (change == null)
        {
            LogNotTuned();
            // Close the mic again if it was opened just for this.
            UpdateMicCaptureState();
            return;
        }

        // Arm sidetone monitoring on the idle → transmitting edge.
        if (change.WasIdle) _playbackService.SidetoneEnabled = SidetoneEnabled;

        await stops;
        if (serverStart == null) return;

        // No rollback if this throws: the start may already have reached the server, which shows us
        // transmitting until it gets a stop. Leaving the slot keyed means the PTT release sends one.
        await serverStart;
        OnStatusMessage($"Transmitting on {frequencyKhz / 1000d:F3}");

        void LogNotTuned() =>
            _logger.LogWarning("Not transmitting on {FrequencyKhz}, slot {SlotId} isn't tuned to it",
                frequencyKhz, slotId);
    }

    /// <summary>
    /// Stop transmitting from a radio slot. No-op if the slot isn't transmitting.
    /// </summary>
    public async Task StopTransmissionAsync(Guid slotId)
    {
        TransmissionChange ended;
        Task stops;
        lock (_signalingLock)
        {
            ended = _transmissions.End(slotId);
            stops = SendTransmissionStops(ended.Stopped);
        }

        AfterTransmissionsEnded(ended);
        await stops;
    }

    /// <summary>
    /// Ends every transmission without telling the server, for when the connection is gone or about to go.
    /// </summary>
    private void EndAllTransmissionsLocally()
    {
        TransmissionChange ended;
        lock (_signalingLock)
        {
            ended = _transmissions.EndAll();
        }

        AfterTransmissionsEnded(ended);
    }

    /// <summary>
    /// Local cleanup once transmissions have ended. Call it after releasing <see cref="_signalingLock"/>,
    /// since it can open or close the mic.
    /// </summary>
    private void AfterTransmissionsEnded(TransmissionChange change)
    {
        // If NO more transmissions, clear sidetone and re-evaluate capture: the mic stays open
        // for continuous noise-floor tracking when normalization is enabled, otherwise it closes.
        if (change is { WasIdle: false, IsIdle: true })
        {
            if (_playbackService != null)
            {
                _playbackService.SidetoneEnabled = SidetoneEnabled;
                _playbackService.ClearSidetone();
            }

            UpdateMicCaptureState();
        }
    }

    /// <summary>
    /// Tells the server we've stopped transmitting on each of <paramref name="frequenciesKhz"/>. The caller
    /// holds <see cref="_signalingLock"/>, and every stop is handed to the client before this returns, so
    /// the stops keep their place in line. Await the result after releasing the lock.
    /// </summary>
    private Task SendTransmissionStops(IReadOnlyList<int> frequenciesKhz)
    {
        var client = _client;
        if (client == null || frequenciesKhz.Count == 0) return Task.CompletedTask;

        var stops = frequenciesKhz
            .Select(frequencyKhz =>
                (FrequencyKhz: frequencyKhz, Stop: client.StopTransmissionAsync(frequencyKhz, Apply3dAudioEffects)))
            .ToList();
        return AwaitStopsAsync();

        async Task AwaitStopsAsync()
        {
            foreach (var (frequencyKhz, stop) in stops)
            {
                await stop;
                OnStatusMessage($"Stopped transmitting on {frequencyKhz / 1000d:F3} MHz");
            }
        }
    }

    /// <summary>
    /// Whether the shared mic stream should currently be open. The mic is held open while
    /// connected if either we're transmitting, clear voice listens for speech, or normalization
    /// is on (so the noise-floor estimator can keep tracking the room between talk-spurts).
    /// </summary>
    private bool WantMicCapture =>
        IsConnected && (MicNormalizationEnabled || !_transmissions.IsEmpty || _clearVoice is { IsActive: true });

    // The mic opens and closes from the link's, the server connection's and the UI's threads.
    private readonly Lock _micCaptureLock = new();

    /// <summary>
    /// Opens or closes the shared mic capture stream to match <see cref="WantMicCapture"/>.
    /// Safe to call repeatedly — it's a no-op when already in the desired state.
    /// </summary>
    private void UpdateMicCaptureState()
    {
        lock (_micCaptureLock)
        {
            if (WantMicCapture) StartMicCapture();
            else StopMicCapture();
        }
    }

    /// <summary>Enters or leaves clear voice to match the link and the server connection.</summary>
    private void UpdateClearVoice()
    {
        if (_clearVoice == null) return;
        _clearVoice.Update(_client, _playbackService);
        UpdateMicCaptureState();
    }

    private void OnOpenFreqLinkClearVoiceChanged(object? sender, bool on) => UpdateClearVoice();

    /// <summary>
    /// Opens the shared microphone capture stream if it isn't already running. The same stream
    /// feeds the noise-floor estimator while idle and the TX path while transmitting.
    /// Returns true if a stream is running on return.
    /// </summary>
    private bool StartMicCapture()
    {
        using var _ = _micCaptureLock.EnterScope();
        if (_recordHandle != 0) return true;

        // RecordInit: Errors.Already is fine — AudioService.Init may have already done it.
        if (!Bass.RecordInit(RecordingDeviceIndex) && Bass.LastError != Errors.Already)
        {
            var initMsg = $"Failed to initialize recording device (BASS index {RecordingDeviceIndex}): {Bass.LastError}";
            _logger.LogError("{Message}", initMsg);
            AudioPlaybackErrorOccurred?.Invoke(this, initMsg);
            return false;
        }

        Bass.CurrentRecordingDevice = RecordingDeviceIndex;

        // Information, not Debug: "which mic did we actually open" is the first question asked
        // whenever a user reports that peers can't hear them, and users ship us release logs.
        var deviceName = Bass.RecordGetDeviceInfo(RecordingDeviceIndex).Name ?? $"<unknown: {Bass.LastError}>";
        _logger.LogInformation("Capturing from recording device (BASS index {RecordingDeviceIndex}): {DeviceName}",
            RecordingDeviceIndex, deviceName);

        _recordHandle = Bass.RecordStart(
            AudioFormat.SampleRate,
            1,
            BassFlags.RecordPause,
            Period: 2,
            RecordProcedure);

        if (_recordHandle == 0)
        {
            var startMsg = $"Failed to start recording on device (BASS index {RecordingDeviceIndex}): {Bass.LastError}";
            _logger.LogError("{Message}", startMsg);
            AudioPlaybackErrorOccurred?.Invoke(this, startMsg);
            return false;
        }

        if (!Bass.ChannelPlay(_recordHandle))
            _logger.LogWarning("ChannelPlay on record handle returned false: {Error}", Bass.LastError);

        return true;
    }

    /// <summary>
    /// Stops and frees the shared microphone capture stream if running. No-op when idle.
    /// </summary>
    private void StopMicCapture()
    {
        using var _ = _micCaptureLock.EnterScope();
        if (_recordHandle == 0) return;

        // ChannelStop both stops *and* frees a recording channel — BASS has no ChannelFree, and
        // StreamFree only accepts HSTREAM, so calling it here just logged BASS_ERROR_HANDLE
        // against an already-freed handle on every disconnect.
        if (!Bass.ChannelStop(_recordHandle))
            _logger.LogWarning("ChannelStop on record handle {Handle} returned false: {Error}",
                _recordHandle, Bass.LastError);
        _recordHandle = 0;

        // The callback is stopped now, so the talk-spurt accumulators are safe to read: flush a
        // spurt that was still in flight when capture went away (disconnect mid-transmission).
        LogTalkspurtLevel();
        _wasTransmitting = false;
        _clearVoice?.OnMicStopped();
    }

    public Task NotifyModeAsync() => _client is { IsConnected: true } ? SendModeUpdateAsync() : Task.CompletedTask;

    /// <summary>
    /// Tells the server our current mode. The login handler and a mode change can call this at the same time from
    /// different threads. Sending queues the message before it returns its task, so the lock keeps the order.
    /// </summary>
    private Task SendModeUpdateAsync()
    {
        lock (_modeUpdateLock)
            return _client?.SendModeUpdateAsync(Apply3dAudioEffects) ?? Task.CompletedTask;
    }

    public async Task UpdateDisplayNameAsync(string newDisplayName)
    {
        if (_client is not { IsAuthenticated: true }) return;
        await _client.SetDisplayNameAsync(newDisplayName);
        _ownDisplayName = newDisplayName;
    }

    public void SetVolume(int frequencyKhz, Guid slotId, float volumeValue)
    {
        _playbackService?.SetFrequencyVolume(frequencyKhz, slotId, volumeValue);
    }

    public void SetPan(int frequencyKhz, Guid slotId, int pan)
    {
        _playbackService?.SetFrequencyPan(frequencyKhz, slotId, pan);
    }

    public void SetSquelch(int frequencyKhz, Guid slotId, bool isSquelchClosed)
    {
        _signalStrengthTracker.SetSquelchState(frequencyKhz, !isSquelchClosed);
        _playbackService?.SetSquelchLevel(frequencyKhz, slotId, isSquelchClosed ? 1f : 0f);
    }

    public void SetOwnPositionMode(IOpenFreqService.Mode newMode)
    {
        if (newMode == OwnPositionMode) return;

        switch (newMode)
        {
            case IOpenFreqService.Mode.BMS:
                {
                    _acmiClientService.Stop();
                    if (_falconSharedMemoryService.State == ServiceState.Stopped)
                    {
                        _falconSharedMemoryService.Start();
                    }

                    break;
                }
            case IOpenFreqService.Mode.GCI:
                _falconSharedMemoryService.Stop();
                break;
            case IOpenFreqService.Mode.Link:
                _acmiClientService.Stop();
                _falconSharedMemoryService.Stop();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(newMode), newMode, null);
        }

        OwnPositionMode = newMode;
        if (newMode == IOpenFreqService.Mode.Link && _openFreqLinkService?.Session is { } session)
            LoadOpenFreqLinkHeightmap(session);
    }

    private OpenFreq.Client.Models.OpenFreqLink.OpenFreqLinkTheater? _openFreqLinkTheater;

    private void OnOpenFreqLinkSessionChanged(object? sender, OpenFreq.Client.Models.OpenFreqLink.OpenFreqLinkSession session)
    {
        if (OwnPositionMode != IOpenFreqService.Mode.Link) return;
        // A new callsign (the linked app's tactical callsign, set when joining) renames us on the server at once.
        if (!string.IsNullOrWhiteSpace(session.Callsign) && session.Callsign != _ownDisplayName)
            _ = UpdateDisplayNameAsync(session.Callsign);
        if (session.Theater != _openFreqLinkTheater)
            LoadOpenFreqLinkHeightmap(session);
    }

    /// <summary>
    /// Loads the terrain of the theater that the linked app shows. The linked app gives the folders already resolved.
    /// For now we just assume that ALL heightmaps are in the BMS NT format.
    /// </summary>
    private void LoadOpenFreqLinkHeightmap(OpenFreq.Client.Models.OpenFreqLink.OpenFreqLinkSession session)
    {
        _openFreqLinkTheater = session.Theater;
        if (session.Theater is not { } theater) return;
        var files = TheaterTerrainFiles.FromNewTerrainDir(theater.NewTerrainDir,
            string.IsNullOrEmpty(theater.ObjectDir) ? null : theater.ObjectDir);
        if (!File.Exists(files.HeightmapPath))
        {
            _logger.LogError("Linked app theater {Theater}: no heightmap at {HeightmapPath}", theater.Name,
                files.HeightmapPath);
            return;
        }

        _logger.LogInformation("Linked app shows theater {Theater}", theater.Name);
        _ = Task.Run(() => LoadHeightmap(files));
    }

    /// <summary>
    /// Loads a theater's terrain for terrain-aware RF calculations.
    /// </summary>
    /// <remarks>
    /// Physics keeps the old terrain until the new terrain is ready, and keeps it if the load fails.
    /// BMS mode calls this each time the player enters 3D, so we skip a load from the same files.
    /// </remarks>
    public void LoadHeightmap(TheaterTerrainFiles files)
    {
        lock (_terrainLoadLock)
        {
            if (files == _loadedTerrainFiles)
            {
                _logger.LogInformation("Terrain from {Heightmap} is already loaded", files.HeightmapPath);
                return;
            }

            ISignalCalculator calculator;
            try
            {
                calculator = _signalCalculatorFactory.Create(files, _loggerFactory);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not load terrain from {Heightmap}. Keeping the terrain that was loaded before.",
                    files.HeightmapPath);
                OnStatusMessage($"Could not load terrain: {ex.Message}");
                return;
            }

            ISignalCalculator? old;
            lock (_signalCalculatorLock)
            {
                old = _signalCalculator;
                _signalCalculator = calculator;
                // A fake calculator in tests can have no heightmap size.
                _heightmap = calculator.Heightmap ?? BmsHeightmapConverter.Default;
            }
            // No calculation can use the old calculator now, because physics holds the lock while it calculates.
            old?.Dispose();
            _loadedTerrainFiles = files;
        }
        OnStatusMessage($"Heightmap loaded: {files.HeightmapPath}");
    }

    public double? SampleTerrainElevationMeters(double xMeters, double yMeters)
    {
        lock (_signalCalculatorLock)
        {
            return _signalCalculator?.SampleElevation(xMeters, yMeters);
        }
    }

    /// <summary>
    /// Adds one callback's worth of samples to a running sum-of-squares and peak. Called on the
    /// BASS record thread twice per callback (pre- and post-normalization).
    /// </summary>
    private static void AccumulateLevel(short[] samples, ref double sumSquares, ref float peak)
    {
        double sum = 0;
        int peakRaw = 0;
        foreach (var sample in samples)
        {
            int magnitude = Math.Abs((int)sample);
            if (magnitude > peakRaw) peakRaw = magnitude;
            double x = sample / (double)short.MaxValue;
            sum += x * x;
        }

        sumSquares += sum;
        var peakScaled = peakRaw / (float)short.MaxValue;
        if (peakScaled > peak) peak = peakScaled;
    }

    /// <summary>
    /// Counts samples at full scale. In raw mic audio, these mean the input clipped (in the ADC
    /// or in a gain stage before us), which nothing downstream can repair.
    /// </summary>
    internal static int CountFullScale(ReadOnlySpan<short> samples)
    {
        int count = 0;
        foreach (var sample in samples)
        {
            if (sample >= short.MaxValue || sample <= -short.MaxValue) count++;
        }

        return count;
    }

    /// <summary>Linear amplitude to dBFS, floored so digital silence stays printable.</summary>
    private static double ToDbFs(double amplitude) => amplitude > 1e-5 ? 20 * Math.Log10(amplitude) : -100;

    /// <summary>
    /// Logs peak/RMS for the talk-spurt that just ended, then resets the accumulators. No-op when
    /// nothing was captured since the last call.
    /// </summary>
    private void LogTalkspurtLevel()
    {
        var samples = _txLevelSamples;
        if (samples == 0) return;

        var rawRms = Math.Sqrt(_txRawSumSquares / samples);
        var sentRms = Math.Sqrt(_txSentSumSquares / samples);

        _logger.LogInformation(
            "TX for {DurationMs}ms: mic peak {RawPeak:F1} dBFS (RMS {RawRms:F1} dBFS), {RawClipped} samples clipped | " +
            "peaked at {SentPeak:F1} dBFS (RMS {SentRms:F1} dBFS) | " +
            "normalizer {NormalizerState}, gain {GainDb:F1} dB, gate {Gate:F1} dBFS, " +
            "limited {LimitedPercent:F1}% samples by up to {LimitDb:F1} dB",
            samples * 1000 / AudioFormat.SampleRate,
            ToDbFs(_txRawPeak), ToDbFs(rawRms), _txRawClipped,
            ToDbFs(_txSentPeak), ToDbFs(sentRms),
            MicNormalizationEnabled ? "on" : "off",
            20 * Math.Log10(_micNormalizer.CurrentGain), ToDbFs(_micNormalizer.NoiseGateRms),
            100.0 * _micNormalizer.LimitedSamples / samples, _micNormalizer.MaxLimiterReductionDb);

        _txLevelSamples = 0;
        _txRawSumSquares = 0;
        _txSentSumSquares = 0;
        _txRawPeak = 0;
        _txSentPeak = 0;
        _txRawClipped = 0;
    }

    private bool RecordProcedure(int handle, IntPtr buffer, int length, IntPtr user)
    {
        try
        {
            // One snapshot for the whole callback. Reading the table twice could see the last
            // transmission end in between, and send audio tagged with no frequencies.
            var transmittingSlots = _transmissions.TransmittingSlots();

            unsafe
            {
                _clearVoice?.OnMicAudio(new ReadOnlySpan<short>((void*)buffer, length / sizeof(short)),
                    MicNormalizationEnabled, _client);
            }

            // While not transmitting we keep the mic open purely so the normalizer can track
            // the room's noise floor. Feed those idle samples to the estimator and return —
            // nothing is sent, monitored, or recorded until PTT is held. This also freezes the
            // gate during transmission: the estimate only advances on this idle path.
            if (transmittingSlots.Count == 0)
            {
                _wasTransmitting = false;
                LogTalkspurtLevel();

                if (MicNormalizationEnabled)
                {
                    // Read directly from the input buffer;
                    // we'll actually allocate a GC array and copy below
                    // if we actually need to grab a copy for sending.
                    ReadOnlySpan<short> samples;
                    unsafe
                    {
                        samples = new ReadOnlySpan<short>((void*)buffer, length / sizeof(short));
                    }

                    _micNormalizer.UpdateNoiseFloor(samples);
                }

                return true;
            }

            // Copy audio data once
            short[] audioData = new short[length / 2];
            Marshal.Copy(buffer, audioData, 0, audioData.Length);
            TransmitMic(audioData, transmittingSlots);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error sending audio: {ExMessage}", ex.Message);
            OnStatusMessage($"Error sending audio: {ex.Message}");
        }

        return true;
    }

    /// <summary>
    /// Sends one buffer of microphone audio on every transmitting slot's frequency. Changes the buffer.
    /// Called on the BASS record thread. Internal for tests.
    /// </summary>
    internal void TransmitMic(short[] audioData, IReadOnlyList<(int FrequencyKhz, Guid SlotId)> transmittingSlots)
    {
        if (!_wasTransmitting)
        {
            _wasTransmitting = true;
            _micNormalizer.BeginTalkspurt();
            _mixingGameAudio = CanMixGameAudio(transmittingSlots) && _gameAudio!.BeginTalkspurt();
        }

        // Measure the raw mic before normalization and the buffer again after, so a capture
        // that only ever delivers silence can be told apart from a normalizer that ducked the
        // audio away. Both land in one log line when the talk-spurt ends.
        AccumulateLevel(audioData, ref _txRawSumSquares, ref _txRawPeak);
        _txRawClipped += CountFullScale(audioData);

        // Normalize transmit level so loud/quiet mics land near a common
        // reference. Applied before sidetone + send so the operator hears
        // (and peers receive) the same normalized audio.
        if (MicNormalizationEnabled)
            _micNormalizer.Process(audioData, audioData.Length);

        AccumulateLevel(audioData, ref _txSentSumSquares, ref _txSentPeak);
        _txLevelSamples += audioData.Length;

        // Sidetone (speaker loopback) is the voice alone: the player hears the game directly.
        if (_playbackService is { SidetoneEnabled: true })
            _playbackService.PushSidetone(ToFloat(audioData));

        // After the normalizer, so a loud battle doesn't turn the voice down.
        if (_mixingGameAudio) _gameAudio!.Mix(audioData);

        // The session recording gets what we send (rendered through radio FX downstream).
        if (_playbackService is { IsCapturing: true })
            _playbackService.PushOwnVoiceForRecording(ToFloat(audioData));

        // Send to ALL active frequencies
        var frequenciesData =
            new List<(int frequencyKhz, double txPowerWatts, double ppm, Vector3? position, Vector3? velocity,
                AmbientNoiseType ambientNoiseType)>();

        foreach (var (frequencyKhz, txSlotId) in transmittingSlots)
        {
            _tunedSlots.TryGetValue((frequencyKhz, txSlotId), out var radioStationData);
            if (radioStationData == null)
            {
                _logger.LogError($"Frequency {frequencyKhz} has no RadioStationData");
                continue;
            }

            var position = GetOwnPosition(frequencyKhz, txSlotId) ?? new Vector3(0, 0, 0);
            var velocity = GetOwnVelocity(frequencyKhz, txSlotId);

            frequenciesData.Add((frequencyKhz,
                radioStationData.RadioStation.Preset.TxPower_W, radioStationData.RadioStation.Ppm,
                position, velocity, radioStationData.RadioStation.Preset.AmbientNoiseType));
        }

        _client?.SendAudio(audioData, frequenciesData, Apply3dAudioEffects);
    }

    /// <summary>
    /// Whether every transmitting slot is a radio in the linked app. All frequencies share one audio stream, so
    /// game sound can't go to only some of them.
    /// </summary>
    private bool CanMixGameAudio(IReadOnlyList<(int FrequencyKhz, Guid SlotId)> transmittingSlots) =>
        _gameAudio != null && transmittingSlots.All(slot =>
            _tunedSlots.TryGetValue(slot, out var tuned) &&
            tuned.RadioStation.Type == RadioStationData.RadioStationType.OPENFREQLINK);

    /// <summary>
    /// The samples as floats, in a buffer that the next call reuses. This avoids GC allocation on the hot audio path.
    /// </summary>
    private ReadOnlySpan<float> ToFloat(short[] samples)
    {
        if (samples.Length > _sidetonePushBuffer.Length)
            _sidetonePushBuffer = new float[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            _sidetonePushBuffer[i] = samples[i] / (float)short.MaxValue;
        return _sidetonePushBuffer.AsSpan(0, samples.Length);
    }

    private Vector3? GetOwnPosition(int frequencyKhz, Guid slotId)
    {
        _tunedSlots.TryGetValue((frequencyKhz, slotId), out var tunedFrequencyData);
        if (tunedFrequencyData == null)
        {
            _logger.LogWarning("No frequency data found, assuming own position of (0,0,0)");
            return null;
        }

        switch (tunedFrequencyData.RadioStation.Type)
        {
            case RadioStationData.RadioStationType.BMS:
                if (_falconSharedMemoryService.State != ServiceState.Connected ||
                    _falconSharedMemoryService.Position == null) return null;

                return new Vector3(_heightmap.ToHeightmap(_falconSharedMemoryService.Position.X,
                    _falconSharedMemoryService.Position.Y, _falconSharedMemoryService.Position.Z));

            case RadioStationData.RadioStationType.OPENFREQLINK:
                return OpenFreqLinkPosition();

            case RadioStationData.RadioStationType.STATIONARY:
                var position = tunedFrequencyData.RadioStation.Vector3;
                return new Vector3(position.X, position.Y,
                    position.Z + tunedFrequencyData.RadioStation.Preset.AntennaElevation_m);

            case RadioStationData.RadioStationType.ACMI:
                var acmiAircraftId = tunedFrequencyData.RadioStation.AcmiAircraftId;
                if (acmiAircraftId == null) return null;

                var aircraft = _acmiClientService.GetAircraft(acmiAircraftId);
                if (aircraft == null) return null;
                return new Vector3(AcmiHeightmapConverter.ToHeightmap(aircraft.Transform.U, aircraft.Transform.V,
                    aircraft.Transform.Altitude + tunedFrequencyData.RadioStation.Preset.AntennaElevation_m, _heightmap));
            default:
                return null;
        }
    }

    /// <summary>
    /// The linked app's antenna in heightmap coordinates. The app sends sim axes as they are (x north, y east, z down).
    /// </summary>
    private Vector3? OpenFreqLinkPosition() => _openFreqLinkService?.Pose is { } pose
        ? new Vector3(_heightmap.ToHeightmap(pose.YFt, pose.XFt, -pose.ZFt))
        : null;

    private Vector3? GetOwnVelocity(int frequencyKhz, Guid slotId)
    {
        _tunedSlots.TryGetValue((frequencyKhz, slotId), out var tunedFrequencyData);
        if (tunedFrequencyData == null)
        {
            return null;
        }

        switch (tunedFrequencyData.RadioStation.Type)
        {
            case RadioStationData.RadioStationType.BMS:
                if (_falconSharedMemoryService.State != ServiceState.Connected ||
                    _falconSharedMemoryService.Velocity == null) return null;

                // BMS velocity is stored as (East, North, Up) in ft/s
                // Convert to (North, East, Up) in m/s to match heightmap/ACMI convention
                const double feetToMeters = 0.3048;
                var bmsVel = _falconSharedMemoryService.Velocity;

                return new Vector3(
                    bmsVel.Y * feetToMeters, // North (swap Y to first component)
                    bmsVel.X * feetToMeters, // East (swap X to second component)
                    bmsVel.Z * feetToMeters // Up (Z already inverted to Up in service)
                );

            case RadioStationData.RadioStationType.OPENFREQLINK:
                if (_openFreqLinkService?.Pose is not { } openFreqLinkPose) return null;
                const double openFreqLinkFeetToMeters = 0.3048;
                // (north, east, down) ft/s to (north, east, up) m/s
                return new Vector3(
                    openFreqLinkPose.VxFps * openFreqLinkFeetToMeters,
                    openFreqLinkPose.VyFps * openFreqLinkFeetToMeters,
                    -openFreqLinkPose.VzFps * openFreqLinkFeetToMeters);

            case RadioStationData.RadioStationType.STATIONARY:
                // we are stationary, duh
                return null;

            case RadioStationData.RadioStationType.ACMI:
                var acmiAircraftId = tunedFrequencyData.RadioStation.AcmiAircraftId;
                if (acmiAircraftId == null) return null;

                var aircraft = _acmiClientService.GetAircraft(acmiAircraftId);
                if (aircraft == null) return null;

                return AcmiHeightmapConverter.GetVelocityVector(aircraft.Mach, aircraft.Transform.Altitude,
                    aircraft.Transform.Pitch,
                    aircraft.Transform.Yaw);
            default:
                return null;
        }
    }

    private void OnPlaybackUserFacingError(string message)
    {
        _logger.LogError("RadioPlayback user-facing error: {Message}", message);
        AudioPlaybackErrorOccurred?.Invoke(this, message);
    }

    /// <summary>
    /// Stops the active recording stream and restarts it on <paramref name="deviceIndex"/>.
    /// Called from the <see cref="RecordingDeviceIndex"/> setter when a recording is live.
    /// Safe to call with _recordHandle == 0 (no-op).
    /// </summary>
    private void RestartRecordingOnNewDevice(int deviceIndex)
    {
        if (_recordHandle == 0) return;

        // RecordingDeviceIndex has already been updated to deviceIndex by the caller, so the
        // shared helpers pick up the new device. Reopen on it.
        StopMicCapture();
        if (StartMicCapture())
            _logger.LogInformation("Recording restarted on BASS device {Index}", deviceIndex);
    }

    // Client event handlers
    private void OnClientConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e)
    {
        Status = e.State switch
        {
            ConnectionState.Connected => IOpenFreqService.OpenFreqStatus.Connected,
            ConnectionState.Disconnected => IOpenFreqService.OpenFreqStatus.Disconnected,
            ConnectionState.Connecting => IOpenFreqService.OpenFreqStatus.Connecting,
            ConnectionState.Authenticated => IOpenFreqService.OpenFreqStatus.Authenticated,
            _ => Status
        };

        if (e.State == ConnectionState.Disconnected)
        {
            // The connection is gone, so there are no server stops to send.
            TransmissionChange ended;
            lock (_signalingLock)
            {
                ended = _transmissions.EndAll();
                ClearTunedSlots();
            }

            AfterTransmissionsEnded(ended);
            EndPeerPtts(_ => true, "we disconnected");
        }

        if (e.State == ConnectionState.Disconnected) _clearVoice?.Reset(_playbackService);
        else if (e.State == ConnectionState.Connected) UpdateClearVoice();

        // Open continuous capture once connected (for noise-floor tracking) / close it on drop.
        UpdateMicCaptureState();

        ConnectionStateChanged?.Invoke(this, e);
    }

    private void OnClientAuthenticated(object? sender, AuthenticationEventArgs e)
    {
        _ownPeerId = e.PeerId;
        OnStatusMessage($"Authenticated - Peer ID: {e.PeerId}, Audio Port: {e.AudioPort}");
        OnAllPeersStatusUpdateReceived(sender, new AllPeersStatusEventArgs(e.Peers));
        // Push current mode to server immediately so it knows our Is3d state before
        // we join any channels — prevents the AllPeersStatus broadcast on join from
        // showing us in the wrong lobby/game section.
        _ = SendModeUpdateAsync();
    }

    private void OnClientFrequencyJoined(object? sender, FrequencyJoinedEventArgs e)
    {
        if (e.FrequencyKhz == ClearVoice.RoomKhz) return;

        FrequencyJoined?.Invoke(this, e);
        foreach (var peer in e.Peers)
            CreateAudioStreamForPeer(e.FrequencyKhz, peer.Id);

        // Mark only the slots that actually tuned this frequency. Other channel cards can sit on the
        // same frequency without having joined it\
        // (BMS's 2D default, 1234, collides with our own lobby default, for example).
        // Flipping those to Connected lets them start a transmission for a slot the
        // audio path has no RadioStationData for.
        foreach (var slotId in SlotsTunedTo(e.FrequencyKhz))
            OnFrequencyConnectionStatusChanged(e.FrequencyKhz, Channel.ChannelConnectionStatus.Connected, slotId);
    }

    private void OnClientFrequencyLeft(object? sender, FrequencyLeftEventArgs e)
    {
        // Per-slot disconnection and playback untune are handled in LeaveFrequencyAsync.
        // Off the frequency, no transmission stops arrive for the peers still talking on it.
        EndPeerPtts(key => key.FrequencyKhz == e.FrequencyKhz, "we left the frequency");
    }

    private void OnClientPeerJoined(object? sender, PeerEventArgs e)
    {
        if (e.FrequencyKhz == ClearVoice.RoomKhz) return;

        CreateAudioStreamForPeer(e.FrequencyKhz, e.PeerId);
        PeerJoined?.Invoke(this, e);
    }

    private void CreateAudioStreamForPeer(int frequencyKhz, string peerId)
    {
        // Create stream for this peer-frequency combination
        string streamId = GetStreamId(peerId, frequencyKhz);

        // Start with default params (will update when we get position data)
        var audioParams = FastPathAudioSim.GetDefaultAudioParams(frequencyKhz);

        _playbackService?.StartPushStream(
            streamId,
            AudioFormat.SampleRate,
            1,
            audioParams
        );

        // Track it
        if (!_peerStreams.ContainsKey(peerId))
            _peerStreams[peerId] = new Dictionary<int, string>();
        _peerStreams[peerId][frequencyKhz] = streamId;
    }

    private static string GetStreamId(string peerId, double frequencyKhz)
    {
        return peerId + ":" + frequencyKhz;
    }

    private void OnClientPeerLeft(object? sender, PeerEventArgs e)
    {
        if (e.FrequencyKhz == ClearVoice.RoomKhz)
        {
            _clearVoice?.OnSpeakerLeft(e.PeerId, _playbackService);
            return;
        }

        // Remove stream when peer leaves
        if (_peerStreams.TryGetValue(e.PeerId, out var freqs))
        {
            if (freqs.TryGetValue(e.FrequencyKhz, out var streamId))
            {
                _playbackService?.StopStream(streamId);
                freqs.Remove(e.FrequencyKhz);
            }
        }

        // The server sends no transmission stop for a peer that leaves while keyed.
        EndPeerPtts(key => key == (e.PeerId, e.FrequencyKhz), "left the frequency");

        PeerLeft?.Invoke(this, e);
    }

    private void OnClientTransmissionStatusChanged(object? sender, TransmissionStateEventArgs e)
    {
        var status = e.IsTransmitting
            ? Channel.ChannelTransmissionStatus.Transmitting
            : Channel.ChannelTransmissionStatus.Idle;
        OnFrequencyTransmissionStatusChanged(e.FrequencyKhz, status, Apply3dAudioEffects);
    }

    private void OnClientPeerTransmissionStatusChanged(object? sender, PeerTransmissionEventArgs e)
    {
        LogPeerPtt(e);

        OnPeerActivity(this,
            new PeerActivityEventArgs(e.FrequencyKhz,
                new PeerData(e.PeerId, e.PeerDisplayName,
                    e.IsTransmitting ? PeerData.PeerStatus.Transmitting : PeerData.PeerStatus.Receiving), e.Is3d));

        // Own TX is authoritative: don't let peer state overwrite Transmitting in subscribers
        OnFrequencyTransmissionStatusChanged(e.FrequencyKhz,
            _transmissions.IsTransmittingOn(e.FrequencyKhz)
                ? Channel.ChannelTransmissionStatus.Transmitting
                : e.IsTransmitting
                    ? Channel.ChannelTransmissionStatus.Receiving
                    : Channel.ChannelTransmissionStatus.Idle,
            e.Is3d);
    }

    /// <summary>
    /// Logs a peer's PTT start or end. Only the first "transmitting" after an end is a start; the rest are heartbeats.
    /// </summary>
    private void LogPeerPtt(PeerTransmissionEventArgs e)
    {
        var key = (e.PeerId, e.FrequencyKhz);
        if (!e.IsTransmitting)
        {
            EndPeerPtts(k => k == key, "released");
            return;
        }

        // A heartbeat already on its way when we left the frequency would add an entry that never ends.
        if (!IsAnySlotTuned(e.FrequencyKhz)) return;

        if (_talkingPeers.TryAdd(key, e.PeerDisplayName))
        {
            _logger.LogInformation(
                "PTT start: {PeerName} ({PeerId}) on {FreqMhz:F3} MHz, {Mode}{GameTimeSuffix}",
                e.PeerDisplayName, e.PeerId, e.FrequencyKhz / 1000.0, e.Is3d ? "3D" : "2D",
                GameClock.LogSuffix(GameTimeSeconds()));
        }
        else
        {
            // Keep the end line in step with a rename during the transmission.
            _talkingPeers[key] = e.PeerDisplayName;
        }
    }

    /// <summary>
    /// Ends and logs the PTT of each talking peer whose key <paramref name="matches"/>.
    /// </summary>
    private void EndPeerPtts(Func<(string PeerId, int FrequencyKhz), bool> matches, string reason)
    {
        foreach (var key in _talkingPeers.Keys.Where(matches))
        {
            if (!_talkingPeers.TryRemove(key, out var name)) continue;

            _logger.LogInformation(
                "PTT end: {PeerName} ({PeerId}) on {FreqMhz:F3} MHz, {Reason}{GameTimeSuffix}",
                name, key.PeerId, key.FrequencyKhz / 1000.0, reason, GameClock.LogSuffix(GameTimeSeconds()));
        }
    }

    /// <summary>
    /// Logs our own PTT start or end for each frequency that <paramref name="change"/> started or stopped,
    /// with the name and ID that the server and other players log for us.
    /// </summary>
    private void LogOwnPtt(TransmissionChange change)
    {
        var gameTime = GameClock.LogSuffix(GameTimeSeconds());
        var name = DisplayNames.ForLog(_ownDisplayName);
        var peerId = _ownPeerId;

        foreach (var frequencyKhz in change.Started)
            _logger.LogInformation("PTT start: {PeerName} ({PeerId}) on {FreqMhz:F3} MHz{GameTimeSuffix}",
                name, peerId, frequencyKhz / 1000.0, gameTime);

        foreach (var frequencyKhz in change.Stopped)
            _logger.LogInformation("PTT end: {PeerName} ({PeerId}) on {FreqMhz:F3} MHz{GameTimeSuffix}",
                name, peerId, frequencyKhz / 1000.0, gameTime);
    }

    /// <summary>
    /// In-game time of day in seconds, from the source we also take our position from: BMS shared memory in
    /// BMS mode, the Tacview stream in GCI mode. Null when that source has no time. Neither source takes a
    /// lock, which matters because callers can hold <see cref="_signalingLock"/> or the lock inside
    /// <see cref="_transmissions"/>.
    /// </summary>
    private int? GameTimeSeconds() => OwnPositionMode switch
    {
        IOpenFreqService.Mode.BMS => _falconSharedMemoryService.GameTimeSeconds,
        IOpenFreqService.Mode.GCI => _acmiClientService.GameTimeSeconds,
        // The linked app does not send the game time.
        _ => null
    };

    /// <summary>
    /// Route received audio to playback service with RF effects
    /// </summary>
    /// <summary>
    /// Route received audio to playback service with RF effects
    /// </summary>
    private void OnClientAudioDataReceived(object? sender, AudioDataEventArgs e)
    {
        if (e.AudioData.Length == 0)
        {
            _logger.LogWarning("Audio data received with 0 size");
            return;
        }

        if (e.Metadata.Frequencies.Count == 0)
        {
            _logger.LogWarning("Audio data received without frequencies, dropping");
            return;
        }

        foreach (var frequencyTransmission in e.Metadata.Frequencies)
        {
            if (frequencyTransmission.Khz == ClearVoice.RoomKhz)
            {
                _clearVoice?.OnSpeakerAudio(e.PeerId, e.AudioData.Span, frequencyTransmission, _playbackService);
                continue;
            }

            if (frequencyTransmission.In3d != Apply3dAudioEffects)
            {
                _logger.LogDebug("Audio data received but not matching 3D settings - dropping");
                continue;
            }

            if (Apply3dAudioEffects && _transmissions.IsTransmittingOn(frequencyTransmission.Khz))
            {
                _logger.LogDebug("Receiving transmission when we are sending - dropping");
                continue;
            }

            var streamId = GetStreamId(e.PeerId, frequencyTransmission.Khz);

            // Calculate audio params - always sync when 3D enabled, default otherwise
            var audioParams = Apply3dAudioEffects
                ? CalculateAudioParamsSync(frequencyTransmission, e.PeerId, e.Metadata.DisplayName)
                : FastPathAudioSim.GetDefaultAudioParams(frequencyTransmission.Khz);

            lock (_streamCreationLock)
            {
                var streamExists = _playbackService?.IsStreamActive(streamId) ?? false;

                if (!streamExists)
                {
                    _logger.LogWarning(
                        "Lazy-creating stream {StreamId} on {FreqMhz:F3} MHz — PeerJoined arrived after audio",
                        streamId, frequencyTransmission.Khz / 1000.0);

                    _playbackService?.StartPushStream(
                        streamId,
                        AudioFormat.SampleRate,
                        1,
                        audioParams);

                    // TuneFrequency is called per-slot in JoinFrequencyAsync; no action needed here.
                    if (!IsAnySlotTuned(frequencyTransmission.Khz))
                    {
                        _logger.LogWarning(
                            "Lazy stream {StreamId}: frequency {FreqMhz:F3} MHz not tuned on any slot — audio will be silenced by DSP",
                            streamId, frequencyTransmission.Khz / 1000.0);
                    }
                }
                else
                {
                    // Update existing stream params
                    _playbackService?.UpdateStreamParams(streamId, audioParams);
                }
            }

            var ambientNoiseType = Apply3dAudioEffects ? frequencyTransmission.AmbientNoiseType : AmbientNoiseType.None;

            // Update signal strength tracking for 3D audio
            if (Apply3dAudioEffects)
            {
                _signalStrengthTracker.UpdateSignalStrength(audioParams.RadioFrequencyKHz, audioParams);
            }

            // Push audio data immediately
            _playbackService?.PushAudioData(streamId, e.AudioData, ambientNoiseType);
        }
    }

    private AudioParams CalculateAudioParamsSync(FrequencyTransmission frequencyTransmission, string peerId,
        string? peerName)
    {
        var cacheKey = (peerId, frequencyTransmission.Khz);
        var nowTicks = Stopwatch.GetTimestamp();
        _audioParamsCache.TryGetValue(cacheKey, out var cached);

        // Physics only re-runs while audio is flowing, so a stale (or evicted) entry means this
        // packet opens a new talk-spurt - someone just keyed up. Worth a line of RF telemetry, and
        // reading the edge off the cache timestamp keeps it free of any state of its own.
        var newTalkspurt = cached == null ||
                           Stopwatch.GetElapsedTime(cached.LastCalculatedTicks, nowTicks) > TalkspurtGap;

        // All slots on the same frequency share the same RadioStationData (position/velocity), since
        // JoinFrequencyAsync refuses slots from another location. Pick any tuned slot's key for position lookup.
        var anySlotKey = _tunedSlots.Keys.FirstOrDefault(k => k.FreqKhz == frequencyTransmission.Khz);
        var ownPosition = anySlotKey != default ? GetOwnPosition(anySlotKey.FreqKhz, anySlotKey.SlotId) : null;
        var ownVelocity = anySlotKey != default ? GetOwnVelocity(anySlotKey.FreqKhz, anySlotKey.SlotId) : null;

        if (frequencyTransmission.Position == null || ownPosition == null || _signalCalculator == null)
        {
            // Inputs missing (e.g. a concealed frame without position).
            // Reuse the last physics result for this source+freq, even if expired.
            // Stale RF params beat full-volume no-physics audio.
            return LastKnownOrDefaultAudioParams(cacheKey, frequencyTransmission.Khz);
        }

        // Check cache
        if (cached != null &&
            Stopwatch.GetElapsedTime(cached.LastCalculatedTicks, nowTicks) < _audioParamsCacheDuration)
        {
            return cached.Params;
        }

        // Calculate — all slots on the same freq share the same RadioStationData, so any slot's data is fine.
        var receiverData = GetAnyTunedSlot(frequencyTransmission.Khz);
        if (receiverData == null)
        {
            return LastKnownOrDefaultAudioParams(cacheKey, frequencyTransmission.Khz);
        }

        var noiseFloorDbm = ExternalNoise.NoiseFloorDbm(frequencyTransmission.Khz,
            receiverData.RadioStation.Preset.NoiseFigure_dB);

        AudioParams audioParams;
        // The ground height under each end, for the RX line of a new talk-spurt
        (double Tx, double Rx) groundMeters = default;
        lock (_signalCalculatorLock)
        {
            var calculator = _signalCalculator;
            if (calculator == null) return LastKnownOrDefaultAudioParams(cacheKey, frequencyTransmission.Khz);

            audioParams = calculator.CalculateAudioParams(
                frequencyTransmission.Position.X, frequencyTransmission.Position.Y, frequencyTransmission.Position.Z,
                ownPosition.X, ownPosition.Y, ownPosition.Z,
                frequencyTransmission.Khz, (float)frequencyTransmission.Ppm,
                frequencyTransmission.TxPowerWatts, noiseFloorDbm,
                txAltitudeIsMSL: true, rxAltitudeIsMSL: true,
                txVelocity: frequencyTransmission.Velocity?.ToTuple(),
                rxVelocity: ownVelocity?.ToTuple()
            );
            if (newTalkspurt)
            {
                groundMeters = (calculator.SampleElevation(frequencyTransmission.Position.X, frequencyTransmission.Position.Y),
                    calculator.SampleElevation(ownPosition.X, ownPosition.Y));
            }
        }

        // Refuse NaN or infinite physics output and keep playing the last good result.
        // A single NaN SNR latches that radio's squelch shut until reconnect (the 1.1.0 F-15 bug).
        if (!IsFinite(audioParams))
        {
            // Log once per run of bad results, not every time physics re-runs.
            if (cached is not { Rejected: true })
            {
                LogNonFiniteAudioParams(peerId, frequencyTransmission, ownPosition, ownVelocity,
                    noiseFloorDbm, audioParams);
            }

            var lastGood = LastKnownOrDefaultAudioParams(cacheKey, frequencyTransmission.Khz);
            // Cache the refusal too, so physics keeps its usual rate instead of re-running every packet.
            _audioParamsCache[cacheKey] = new AudioParamsCacheEntry
            {
                Params = lastGood,
                LastCalculatedTicks = nowTicks,
                Rejected = true
            };
            return lastGood;
        }

        // Update cache
        _audioParamsCache[cacheKey] = new AudioParamsCacheEntry
        {
            Params = audioParams,
            LastCalculatedTicks = nowTicks
        };

        if (newTalkspurt)
            LogTalkspurtSignal(peerId, peerName, frequencyTransmission, ownPosition, groundMeters, noiseFloorDbm,
                audioParams);

#if DEBUG
        _logger.LogDebug("Calculated audio params {AudioParams}", audioParams);
#endif

        return audioParams;
    }

    /// <summary>
    /// One line per incoming talk-spurt with the RF budget that decided whether it was audible:
    /// received level, noise floor, SNR, and the two dominant loss terms. Terrain diffraction is altitude-gated,
    /// so the range and both MSL altitudes are what make a tester's log bucketable after the fact.
    /// The talker's name and the game time let it be matched to PTT lines and in-game recordings.
    /// The water reflection and the ground height under each end show what the physics saw of the terrain.
    /// For example, a parked aircraft is a few meters above the leveled airbase, and the sea is at 0 m.
    /// The SNR does not include the water reflection. The mixer applies its fades per sample, so this line gives
    /// the model: R, the depth of a null, and how fast the nulls come. RadioPlayback writes an "RX end" line
    /// with the deepest fade and the lowest C/N that the listener heard.
    /// Counterpart to <see cref="LogTalkspurtLevel"/> on the send side.
    /// </summary>
    /// <param name="groundMeters">The terrain height under the transmitter and the receiver</param>
    /// <param name="noiseFloorDbm">The receiver's noise floor, which the SNR is measured against</param>
    private void LogTalkspurtSignal(string peerId, string? peerName, FrequencyTransmission tx, Vector3 rxPosition,
        (double Tx, double Rx) groundMeters, double noiseFloorDbm, AudioParams audioParams)
    {
        // Both positions are MSL - that is how they go into CalculateAudioParams above.
        var dx = rxPosition.X - tx.Position!.X;
        var dy = rxPosition.Y - tx.Position.Y;
        var dz = rxPosition.Z - tx.Position.Z;
        var rangeKm = Math.Sqrt(dx * dx + dy * dy + dz * dz) / 1000.0;

        _logger.LogInformation(
            "RX {FreqMhz:F3} MHz from {PeerName} ({PeerId}){GameTimeSuffix}: " +
            "{ReceivedDb:F1} dBm, noise floor {NoiseFloorDbm:F1} dBm, SNR {SnrDb:F1} dB, " +
            "FSPL {FsplDb:F1} dB, terrain {TerrainDb:F1} dB, water reflection {WaterReflection}, " +
            "{RangeKm:F1} km, tx {TxAlt:F0} m / rx {RxAlt:F0} m MSL, ground tx {TxGround:F0} m / rx {RxGround:F0} m",
            tx.Khz / 1000.0, peerName ?? "Unnamed", peerId, GameClock.LogSuffix(GameTimeSeconds()),
            audioParams.ReceivedDb, noiseFloorDbm, audioParams.ReceivedSnrDb,
            audioParams.FreeSpaceLossDb, audioParams.TerrainLossDb,
            DescribeWaterReflection(audioParams),
            rangeKm, tx.Position.Z, rxPosition.Z, groundMeters.Tx, groundMeters.Rx);
    }

    /// <summary>
    /// For example "R -0.85 (null -16.5 dB), fade 1.17 Hz", or "none".
    /// </summary>
    private static string DescribeWaterReflection(AudioParams p)
    {
        if (p.ReflectionAmplitude == 0f) return "none";
        double nullDb = 20 * Math.Log10(Math.Max(1e-12, 1 - Math.Abs(p.ReflectionAmplitude)));
        return string.Create(CultureInfo.InvariantCulture,
            $"R {p.ReflectionAmplitude:F2} (null {nullDb:F1} dB), fade {p.ReflectionRateHz:F2} Hz");
    }

    private static bool IsFinite(AudioParams p) =>
        float.IsFinite(p.ReceivedDb) && float.IsFinite(p.ReceivedSnrDb) &&
        float.IsFinite(p.FreeSpaceLossDb) && float.IsFinite(p.TerrainLossDb) &&
        float.IsFinite(p.ReflectionAmplitude) && float.IsFinite(p.ReflectionRateHz) &&
        float.IsFinite(p.ReflectionPhase) && float.IsFinite(p.TuneOffsetPPM);

    /// <summary>
    /// Physics produced a NaN or infinity. Print every parameter, plus every input that went into
    /// the calculation, so the geometry can be replayed.
    /// </summary>
    private void LogNonFiniteAudioParams(string peerId, FrequencyTransmission tx, Vector3 rxPosition,
        Vector3? rxVelocity, double noiseFloorDbm, AudioParams p)
    {
        _logger.LogError(
            "Rejected non-finite audio params for {FreqMhz:F3} MHz from {PeerId}, keeping the last good ones: " +
            "ReceivedDb {ReceivedDb}, ReceivedSnrDb {ReceivedSnrDb}, FreeSpaceLossDb {FreeSpaceLossDb}, " +
            "TerrainLossDb {TerrainLossDb}, ReflectionAmplitude {ReflectionAmplitude}, " +
            "ReflectionRateHz {ReflectionRateHz}, ReflectionPhase {ReflectionPhase}, TuneOffsetPPM {TuneOffsetPpm}. " +
            "Inputs: tx position {TxPosition} m, tx velocity {TxVelocity} m/s, " +
            "{TxPowerWatts} W, {Ppm} ppm; rx position {RxPosition} m, rx velocity {RxVelocity} m/s, " +
            "noise floor {NoiseFloorDbm} dBm",
            tx.Khz / 1000.0, peerId, p.ReceivedDb, p.ReceivedSnrDb, p.FreeSpaceLossDb, p.TerrainLossDb,
            p.ReflectionAmplitude, p.ReflectionRateHz, p.ReflectionPhase, p.TuneOffsetPPM,
            tx.Position, tx.Velocity, tx.TxPowerWatts, tx.Ppm, rxPosition, rxVelocity, noiseFloorDbm);
    }

    // Last computed physics params for this source+freq, ignoring the cache freshness.
    // Fallback to flat default only when nothing was ever calculated.
    private AudioParams LastKnownOrDefaultAudioParams((string PeerId, int FrequencyKhz) cacheKey, int khz)
        => _audioParamsCache.TryGetValue(cacheKey, out var cached)
            ? cached.Params
            : FastPathAudioSim.GetDefaultAudioParams(khz);


    // Periodical Cache cleanup
    private async Task CleanupAudioParamsCacheAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var nowTicks = Stopwatch.GetTimestamp();
                var ttl = TimeSpan.FromSeconds(30);
                var keysToRemove = _audioParamsCache
                    .Where(kvp => Stopwatch.GetElapsedTime(kvp.Value.LastCalculatedTicks, nowTicks) > ttl)
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var key in keysToRemove)
                {
                    _audioParamsCache.TryRemove(key, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when stopping
        }
    }

    private void OnClientErrorOccurred(object? sender, ErrorEventArgs e)
    {
        _logger.LogError(e.ErrorMessage);
        OnStatusMessage($"Error: {e.ErrorMessage}");
    }

    // Event raising methods
    private void OnStatusMessage(string message) =>
        StatusMessageReceived?.Invoke(this, message);

    private void OnFrequencyConnectionStatusChanged(int frequencyKhz, Channel.ChannelConnectionStatus connectionStatus,
        Guid slotId, string? reason = null)
    {
        _logger.LogDebug("Frequency {FrequencyKhz}: {Status}", frequencyKhz, connectionStatus);
        FrequencyConnectionStatusChanged?.Invoke(this,
            new FrequencyConnectionStatusEventArgs(frequencyKhz, connectionStatus, slotId, reason));
    }

    private void OnFrequencyTransmissionStatusChanged(int frequencyKhz,
        Channel.ChannelTransmissionStatus transmissionStatus, bool is3d)
    {
        _logger.LogDebug("Frequency {FrequencyKhz}: {Status}", frequencyKhz, transmissionStatus);
        FrequencyTransmissionStatusChanged?.Invoke(this,
            new FrequencyTransmissionStatusEventArgs(frequencyKhz, transmissionStatus, is3d));
    }

    private void OnPeerActivity(object? sender, PeerActivityEventArgs args) =>
        PeerActivityReceived?.Invoke(this, args);

    private void OnAllPeersStatusUpdateReceived(object? sender, AllPeersStatusEventArgs args)
    {
        // Not a frequency that anyone can tune.
        args.AllPeers.Remove(ClearVoice.RoomKhz);
        AllPeersStatusChanged?.Invoke(this, args);
    }

    public void Dispose()
    {
        // Stop the cache cleanup
        _cleanupCts?.Cancel();
        _cleanupCts?.Dispose();

        // Stop all transmissions and free the recording handle
        EndAllTransmissionsLocally();
        StopMicCapture();

        _playbackService?.StopAll();
        lock (_signalCalculatorLock)
        {
            _signalCalculator?.Dispose();
            _signalCalculator = null;
        }

        if (_openFreqLinkService != null)
        {
            _openFreqLinkService.SessionChanged -= OnOpenFreqLinkSessionChanged;
            _openFreqLinkService.InWorldChanged -= OnOpenFreqLinkClearVoiceChanged;
            _openFreqLinkService.ClearVoiceChanged -= OnOpenFreqLinkClearVoiceChanged;
        }

        _falconSharedMemoryService.FlyingStateChanged -= OnFlyingStateChanged;
        _falconSharedMemoryService.StateChanged -= OnFalconStateChanged;

        // Unsubscribe from client events before disposing
        if (_client != null)
        {
            _client.ConnectionStateChanged -= OnClientConnectionStateChanged;
            _client.Authenticated -= OnClientAuthenticated;
            _client.FrequencyJoined -= OnClientFrequencyJoined;
            _client.FrequencyLeft -= OnClientFrequencyLeft;
            _client.PeerJoined -= OnClientPeerJoined;
            _client.PeerLeft -= OnClientPeerLeft;
            _client.TransmissionStateChanged -= OnClientTransmissionStatusChanged;
            _client.PeerTransmissionStateChanged -= OnClientPeerTransmissionStatusChanged;
            _client.AudioDataReceived -= OnClientAudioDataReceived;
            _client.AllPeersStatusUpdateReceived -= OnAllPeersStatusUpdateReceived;
            _client.ErrorOccurred -= OnClientErrorOccurred;

            _client.Dispose();
        }
    }
}

// Event argument classes
public class FrequencyConnectionStatusEventArgs(
    int frequencyKhz,
    Channel.ChannelConnectionStatus connectionStatus,
    Guid slotId,
    string? reason = null)
    : EventArgs
{
    public int FrequencyKhz { get; } = frequencyKhz;
    public Channel.ChannelConnectionStatus ConnectionStatus { get; } = connectionStatus;
    /// <summary>The radio slot this status applies to; only the channel with this Id is updated.</summary>
    public Guid SlotId { get; } = slotId;
    /// <summary>Why the slot isn't connected, for display on its card. Null when there's nothing to explain.</summary>
    public string? Reason { get; } = reason;
}

public class FrequencyTransmissionStatusEventArgs(
    int frequencyKhz,
    Channel.ChannelTransmissionStatus transmissionStatus,
    bool is3d) : EventArgs
{
    public int FrequencyKhz { get; } = frequencyKhz;
    public Channel.ChannelTransmissionStatus TransmissionStatus { get; } = transmissionStatus;
    public bool Is3d { get; } = is3d;
}

public class PeerActivityEventArgs(int frequencyKhz, PeerData peerData, bool is3d) : EventArgs
{
    public int FrequencyKhz { get; } = frequencyKhz;
    public PeerData PeerData { get; } = peerData;
    public bool Is3d { get; } = is3d;
}

// AudioParams Cache
internal class AudioParamsCacheEntry
{
    public required AudioParams Params { get; set; }

    public long LastCalculatedTicks { get; set; }

    // The last calculation was non-finite and refused. Params still holds the last good result.
    public bool Rejected { get; set; }
}
