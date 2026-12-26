using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Common;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// Talking in person: players of a linked app (OpenFreq Link) hear each other when they stand close together,
/// without a radio. Everyone who switched it on shares one room on the server, and each listener works out how loud
/// the others are and from which side they come. There is no push-to-talk: the microphone sends while it hears speech.
/// </summary>
public sealed class ClearVoice(IOpenFreqLinkService link, Func<Vector3?> ownPosition, ILogger logger)
{
    /// <summary>The room, which the server treats like any frequency. Nobody can tune it as one.</summary>
    public const int RoomKhz = 999_001;

    /// <summary>Beyond this, nobody hears you.</summary>
    public const double RangeMeters = 40;

    // Full level up to here, then 6 dB less for each doubling of the distance.
    private const double FullLevelMeters = 2;

    // From here to the end of the range, the voice also fades to nothing.
    private const double FadeMeters = 30;

    // How much of a voice straight from one side stays out of the other ear.
    private const double MaxPan = 0.8;

    // Audio from before the detector was sure, so that the first word is complete: 80 ms.
    private const int PreRollFrames = 8;

    private readonly Lock _lock = new();
    private bool _joined;
    private volatile bool _active;
    private bool _sending; // as last told to the linked app

    // Record thread only.
    private volatile bool _restartMic;
    private VoiceDetector _detector = new();
    private readonly MicLevelNormalizer _normalizer = new(AudioFormat.SampleRate);
    private readonly Queue<short[]> _preRoll = new();
    private short[] _frame = new short[VoiceDetector.FrameSamples];
    private int _frameFill;
    private bool _talking;

    private readonly ConcurrentDictionary<string, (float Left, float Right, float CutoffHz)> _lastHeard = new();

    /// <summary>We are in the room, so the microphone listens for speech.</summary>
    public bool IsActive => _active;

    /// <summary>Enters or leaves the room, to match the link. Call when the link or the server connection changes.</summary>
    public void Update(IRtcClient? client, IPlaybackService? playback)
    {
        lock (_lock)
        {
            var wanted = link is { IsConnected: true, InWorld: true, ClearVoiceOn: true };
            if (!wanted) Silence(playback);

            // A client that lost its connection rejoins by itself. We catch up once it is back.
            if (client is not { IsAuthenticated: true }) return;

            if (wanted != _joined)
            {
                var request = wanted ? client.JoinFrequencyAsync(RoomKhz) : client.LeaveFrequencyAsync(RoomKhz);
                _ = LogFailure(request);
                _joined = wanted;
                logger.LogInformation("Clear voice {State}", wanted ? "on" : "off");
            }

            if (!wanted || _active) return;
            _restartMic = true;
            _active = true;
        }
    }

    /// <summary>The server connection ended for good, and our place in the room with it.</summary>
    public void Reset(IPlaybackService? playback)
    {
        lock (_lock)
        {
            _joined = false;
            Silence(playback);
        }
    }

    private void Silence(IPlaybackService? playback)
    {
        _active = false;
        ReportSending(false);
        _lastHeard.Clear();
        playback?.StopClearVoices();
    }

    /// <summary>The microphone closed, perhaps in the middle of a word.</summary>
    public void OnMicStopped()
    {
        _restartMic = true;
        ReportSending(false);
    }

    /// <summary>
    /// Tells the linked app when our voice starts and stops going out. The lock keeps a last frame on the record
    /// thread from reporting a start after another thread switched us off.
    /// </summary>
    private void ReportSending(bool sending)
    {
        lock (_lock)
        {
            sending &= _active;
            if (sending == _sending) return;
            _sending = sending;
            link.SendClearVoiceState(sending);
        }
    }

    private async Task LogFailure(Task request)
    {
        try
        {
            await request;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Clear voice: the server didn't get our request: {Message}", ex.Message);
        }
    }

    /// <summary>Takes microphone audio, and sends it while it contains speech. Call on the record thread only.</summary>
    public void OnMicAudio(ReadOnlySpan<short> audio, bool normalize, IRtcClient? client)
    {
        if (!_active) return;
        if (_restartMic)
        {
            _restartMic = false;
            _detector = new VoiceDetector();
            _preRoll.Clear();
            _frameFill = 0;
            _talking = false;
        }

        while (audio.Length > 0)
        {
            var count = Math.Min(audio.Length, _frame.Length - _frameFill);
            audio[..count].CopyTo(_frame.AsSpan(_frameFill));
            audio = audio[count..];
            _frameFill += count;
            if (_frameFill < _frame.Length) return;

            // The sender keeps the frame, so the next one needs a buffer of its own.
            var frame = _frame;
            _frame = new short[VoiceDetector.FrameSamples];
            _frameFill = 0;
            OnMicFrame(frame, normalize, client);
        }
    }

    private void OnMicFrame(short[] frame, bool normalize, IRtcClient? client)
    {
        if (!_detector.Process(frame))
        {
            _talking = false;
            ReportSending(false);
            _normalizer.UpdateNoiseFloor(frame);
            if (_preRoll.Count == PreRollFrames) _preRoll.Dequeue();
            _preRoll.Enqueue(frame);
            return;
        }

        if (!_talking)
        {
            _talking = true;
            _normalizer.BeginTalkspurt();
            client?.MarkClearVoiceStartTime();
            while (_preRoll.TryDequeue(out var earlier)) Send(earlier);
        }

        Send(frame);
        ReportSending(client is { IsAuthenticated: true } && ownPosition() != null);

        void Send(short[] samples)
        {
            if (normalize) _normalizer.Process(samples, samples.Length);
            if (ownPosition() is { } position) 
                client?.SendClearVoice(samples, RoomKhz, position, link.Pose?.Vehicle, link.Pose?.InHatch ?? false);
        }
    }

    /// <summary>Plays another player's voice as we hear it from where we stand.</summary>
    public void OnSpeakerAudio(string speakerId, ReadOnlySpan<short> audio, FrequencyTransmission transmission,
        IPlaybackService? playback)
    {
        if (!_active || !transmission.In3d) return;

        (float Left, float Right, float CutoffHz) heard;
        if (transmission.Position is { } speaker && ownPosition() is { } listener)
        {
            var pose = link.Pose;
            var (left, right) = Gains(listener, pose?.YawDeg, speaker);
            var (level, cutoffHz) = ThroughVehicles(pose?.Vehicle, pose?.InHatch ?? false,
                transmission.Vehicle, transmission.InHatch);
            _lastHeard[speakerId] = heard = (left * level, right * level, cutoffHz);
        }
        else if (!_lastHeard.TryGetValue(speakerId, out heard)) // A concealed packet can lack the position.
            return;

        if (heard is not { Left: 0, Right: 0 })
            playback?.PushClearVoice(speakerId, audio, heard.Left, heard.Right, heard.CutoffHz);
    }

    public void OnSpeakerLeft(string speakerId, IPlaybackService? playback)
    {
        _lastHeard.TryRemove(speakerId, out _);
        playback?.RemoveClearVoice(speakerId);
    }

    /// <summary>
    /// What the vehicles that the two sit in leave of a voice. The values are set by judgement, not from measurements.
    /// </summary>
    /// <param name="mine">The listener's vehicle: "" on foot, null if not known.</param>
    /// <param name="theirs">The speaker's vehicle.</param>
    internal static (float Level, float CutoffHz) ThroughVehicles(string? mine, bool iAmInHatch,
        string? theirs, bool theyAreInHatch)
    {
        // Better too clear than muffled between two people in one vehicle.
        if (mine == null || theirs == null) return (1, float.PositiveInfinity);

        if (mine != "" && mine == theirs)
            return iAmInHatch == theyAreInHatch
                ? (1, float.PositiveInfinity)
                : (0.63f, 3000); // -4 dB, through the open hatch

        var bodies = (mine != "" && !iAmInHatch ? 1 : 0) + (theirs != "" && !theyAreInHatch ? 1 : 0);
        return bodies switch
        {
            0 => (1, float.PositiveInfinity),
            1 => (0.32f, 1000), // -10 dB
            _ => (0.1f, 500) // -20 dB
        };
    }

    /// <summary>The level of a voice in each ear. Positions are heightmap coordinates, where y grows to the south.</summary>
    /// <param name="yawDeg">Where the listener looks, clockwise from north. Null plays the voice in the middle.</param>
    internal static (float Left, float Right) Gains(Vector3 listener, double? yawDeg, Vector3 speaker)
    {
        var east = speaker.X - listener.X;
        var north = listener.Y - speaker.Y;
        var up = speaker.Z - listener.Z;
        var distance = Math.Sqrt(east * east + north * north + up * up);
        if (!(distance < RangeMeters)) return (0, 0); // Also when it isn't a number.

        var level = Math.Min(1, FullLevelMeters / distance) *
                    Math.Min(1, (RangeMeters - distance) / (RangeMeters - FadeMeters));

        double pan = 0;
        if (yawDeg is { } yaw)
        {
            var bearing = Math.Atan2(east, north) - yaw * Math.PI / 180;
            // Someone right on top of us, or above us, comes from no particular side.
            var sideways = Math.Min(1, Math.Sqrt(east * east + north * north) / Math.Max(distance, 0.5));
            pan = MaxPan * Math.Sin(bearing) * sideways;
        }

        var angle = (pan + 1) * Math.PI / 4;
        return ((float)(level * Math.Cos(angle)), (float)(level * Math.Sin(angle)));
    }
}
