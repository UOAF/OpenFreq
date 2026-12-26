using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Services.Interfaces;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// The linked app's sound (OpenFreq Link mode), mixed into our radio transmissions, so the other end hears the
/// battle around the player.
/// </summary>
public interface IGameAudioService : IDisposable
{
    bool Enabled { get; set; }

    /// <summary>How loud the game sound is in a transmission. 1 is the standard level.</summary>
    double Level { get; set; }

    /// <summary>
    /// Starts a transmission. True if game sound is being captured, in which case every buffer of the transmission
    /// goes through <see cref="Mix"/>. The answer holds until the transmission ends.
    /// </summary>
    bool BeginTalkspurt();

    /// <summary>Adds the game sound to the microphone audio in place.</summary>
    void Mix(Span<short> mic);
}

/// <summary>
/// Captures while a transmission could start: linked, in the world, with a radio on. Capture runs ahead of the PTT
/// because it takes a moment to start. Nothing captured leaves the program unless a transmission mixes it in.
/// </summary>
public sealed class GameAudioService : IGameAudioService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>Capture counts as working while audio, silence included, arrived this recently.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(1);

    private readonly IOpenFreqLinkService _link;
    private readonly IProcessAudioCapture _capture;
    private readonly ILogger<GameAudioService> _logger;
    private readonly GameAudioMixer _mixer = new();

    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;
    private int? _capturedPid;
    private bool _disposed;
    private long _lastAudioTicks; // 0 when not capturing

    public GameAudioService(IOpenFreqLinkService link, IProcessAudioCapture capture, ILogger<GameAudioService> logger)
    {
        _link = link;
        _capture = capture;
        _logger = logger;
        _link.ConnectionChanged += OnLinkChanged;
        _link.InWorldChanged += OnLinkChanged;
        _link.SlotsChanged += OnLinkChanged;
    }

    public bool Enabled
    {
        get;
        set
        {
            field = value;
            Update();
        }
    } = true;

    public double Level
    {
        get => _mixer.Level;
        set => _mixer.Level = (float)value;
    }

    public bool BeginTalkspurt()
    {
        var last = Interlocked.Read(ref _lastAudioTicks);
        if (last == 0 || Stopwatch.GetElapsedTime(last) > FreshFor) return false;
        _mixer.BeginTalkspurt();
        return true;
    }

    public void Mix(Span<short> mic) => _mixer.Mix(mic);

    private void OnLinkChanged<T>(object? sender, T e) => Update();

    /// <summary>Starts or stops the capture to match the link.</summary>
    private void Update()
    {
        lock (_lock)
        {
            var pid = !_disposed && Enabled && _link is { IsConnected: true, InWorld: true } && _link.Slots.Any(s => s.On)
                ? _link.ProcessId
                : null;
            if (pid == _capturedPid) return;

            _cts?.Cancel();
            _cts = null;
            _capturedPid = pid;
            Interlocked.Exchange(ref _lastAudioTicks, 0);
            if (pid == null)
            {
                _logger.LogInformation("Stopped capturing game sound");
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            new Thread(() => CaptureLoop(pid.Value, token)) { IsBackground = true, Name = "GameAudioCapture" }.Start();
        }
    }

    private void CaptureLoop(int pid, CancellationToken token)
    {
        var microphone = new HandsetMicrophone(AudioFormat.SampleRate);
        float[] mono = [];
        var heard = false;
        string? lastError = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                _capture.Run(pid, OnAudio, token);
            }
            catch (Exception ex)
            {
                // Usually the same failure on every retry, so it's worth only one line.
                if (ex.Message != lastError && !token.IsCancellationRequested)
                    _logger.LogWarning("Can't capture game sound, radio uses its built-in ambient noise: {Message}", ex.Message);
                lastError = ex.Message;
            }

            token.WaitHandle.WaitOne(RetryDelay);
        }

        void OnAudio(ReadOnlySpan<float> stereo)
        {
            if (!heard)
            {
                heard = true;
                _logger.LogInformation("Capturing game sound of process {Pid}", pid);
            }

            var frames = stereo.Length / 2;
            if (mono.Length < frames) mono = new float[frames];
            for (var i = 0; i < frames; i++) mono[i] = (stereo[2 * i] + stereo[2 * i + 1]) / 2;
            microphone.Process(mono.AsSpan(0, frames));
            // Under the lock, so a capture that was just stopped can't mark itself as working again.
            lock (_lock)
            {
                if (token.IsCancellationRequested) return;
                _mixer.Write(mono.AsSpan(0, frames));
                Interlocked.Exchange(ref _lastAudioTicks, Stopwatch.GetTimestamp());
            }
        }
    }

    public void Dispose()
    {
        _link.ConnectionChanged -= OnLinkChanged;
        _link.InWorldChanged -= OnLinkChanged;
        _link.SlotsChanged -= OnLinkChanged;
        lock (_lock) _disposed = true;
        Update();
    }
}
