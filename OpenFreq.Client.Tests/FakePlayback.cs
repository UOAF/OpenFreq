using OpenFreqAudio;
using OpenFreqClient.Services.Audio;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Keeps the microphone audio it's given. For tests that need the methods with span parameters, which NSubstitute
/// can't implement.
/// </summary>
internal sealed class FakePlayback : IPlaybackService
{
    public List<float> Sidetone { get; } = [];
    public List<float> OwnVoice { get; } = [];

    public event Action<string>? UserFacingError { add { } remove { } }

    public bool SidetoneEnabled { get; set; }
    public float SidetoneVolume { get; set; }
    public float MasterVolume { get; set; }
    public float AmbientNoiseVolume { get; set; }
    public bool Apply3dEffects { get; set; }
    public float OwnVoiceSfxVolume { get; set; }
    public AmbientNoiseType OwnVoiceAmbient { get; set; }
    public bool IsRecording => true;
    public bool IsMonitoring => false;
    public bool IsCapturing => true;

    public void PushSidetone(ReadOnlySpan<float> samples) => Sidetone.AddRange(samples);
    public void PushOwnVoiceForRecording(ReadOnlySpan<float> samples) => OwnVoice.AddRange(samples);

    public List<(string Speaker, short[] Audio, float Left, float Right, float CutoffHz)> ClearVoice { get; } = [];

    public void PushClearVoice(string speakerId, ReadOnlySpan<short> audio, float left, float right,
        float cutoffHz) => ClearVoice.Add((speakerId, audio.ToArray(), left, right, cutoffHz));

    public void RemoveClearVoice(string speakerId) { }
    public void StopClearVoices() { }

    public void Initialize() { }
    public void EnsureMasterStreamRunning() { }
    public void ChangeOutputDevice(int newDeviceIndex) { }
    public Task StopAll() => Task.CompletedTask;
    public void TuneFrequency(int frequencyKhz, Guid slotId) { }
    public void UntuneFrequency(int frequencyKhz, Guid slotId) { }
    public void SetSquelchLevel(int frequencyKhz, Guid slotId, float squelchLevel) { }
    public void SetNoiseFigure(int frequencyKhz, Guid slotId, double noiseFigureDb) { }
    public void SetFrequencyVolume(int frequencyKhz, Guid slotId, float volume) { }
    public void SetFrequencyPan(int frequencyKhz, Guid slotId, int pan) { }
    public void SetTransmittingFrequencies(IReadOnlySet<int> frequencies) { }
    public void StartPushStream(string streamId, int sampleRate, int channels, AudioParams audioParams) { }
    public bool PushAudioData(string streamId, Memory<short> audioData, AmbientNoiseType ambientNoise) => true;
    public void UpdateStreamParams(string streamId, AudioParams newParams) { }
    public Task StopStream(string streamId) => Task.CompletedTask;
    public List<string> GetActiveStreams() => [];
    public bool IsStreamActive(string id) => false;
    public void StartRecording(string filePath) { }
    public void StopRecording() { }
    public void StartMonitor(int deviceIndex) { }
    public void StopMonitor() { }
    public void ClearSidetone() { }
}
