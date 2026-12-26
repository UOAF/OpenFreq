using System;
using System.Threading;

namespace OpenFreqClient.Services.Audio;

/// <summary>Receives captured audio: interleaved stereo at <see cref="OpenFreqAudio.AudioFormat.SampleRate"/>.</summary>
public delegate void StereoAudioHandler(ReadOnlySpan<float> stereo);

/// <summary>Captures what one process plays, on this computer. One implementation for each platform.</summary>
public interface IProcessAudioCapture
{
    /// <summary>
    /// Captures until <paramref name="token"/> is cancelled. Blocks the calling thread, and calls
    /// <paramref name="onAudio"/> on it. Throws if capture isn't possible or breaks.
    /// </summary>
    void Run(int pid, StereoAudioHandler onAudio, CancellationToken token);
}

/// <summary>For platforms where we can't capture another process.</summary>
public sealed class UnsupportedProcessAudioCapture : IProcessAudioCapture
{
    public void Run(int pid, StereoAudioHandler onAudio, CancellationToken token) =>
        throw new PlatformNotSupportedException("Capturing another program's audio isn't supported on this system");
}
