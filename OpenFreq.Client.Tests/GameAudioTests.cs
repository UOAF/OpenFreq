using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using OpenFreq.Client.Models;
using OpenFreq.Client.Models.OpenFreqLink;
using OpenFreq.Client.Services;
using OpenFreq.Common;
using OpenFreqAudio;
using OpenFreqClient.Services.Audio;

namespace OpenFreq.Client.Tests;

/// <summary>
/// The linked app's sound in our radio transmissions: the mixer, when we capture, and what the
/// transmission carries.
/// </summary>
public class GameAudioTests
{
    private const int Rate = AudioFormat.SampleRate;

    private static float[] Constant(int samples, float value) => Enumerable.Repeat(value, samples).ToArray();

    // ---- Mixer ----

    [Fact]
    public void Mixer_WaitsForItsStartingAmount_ThenAddsTheGame()
    {
        var mixer = new GameAudioMixer();
        mixer.BeginTalkspurt();
        mixer.Write(Constant(GameAudioMixer.StartSamples - 1, 0.1f));
        var mic = new short[480];
        mixer.Mix(mic);
        Assert.All(mic, s => Assert.Equal(0, s));

        mixer.Write([0.1f]);
        mixer.Mix(mic);
        Assert.InRange(mic[^1] / (float)short.MaxValue, 0.099f, 0.101f);
    }

    [Fact]
    public void Mixer_DropsSoundFromBeforeTheKeyPress()
    {
        var mixer = new GameAudioMixer();
        mixer.Write(Constant(GameAudioMixer.MaxSamples, 0.2f));
        mixer.BeginTalkspurt();
        var mic = new short[4800];
        mixer.Mix(mic);
        Assert.All(mic, s => Assert.Equal(0, s));
    }

    [Fact]
    public void Mixer_AfterAnOverflow_PlaysTheNewestSound()
    {
        var mixer = new GameAudioMixer();
        mixer.BeginTalkspurt();
        mixer.Write(Constant(GameAudioMixer.MaxSamples, 0.2f));
        mixer.Write(Constant(GameAudioMixer.StartSamples, 0.1f));
        var mic = new short[960];
        mixer.Mix(mic);
        Assert.InRange(mic[^1] / (float)short.MaxValue, 0.099f, 0.101f);
    }

    [Fact]
    public void Mixer_LowersTheGameUnderAVoice_AndNeverClips()
    {
        var mixer = new GameAudioMixer { Level = 2 };
        mixer.BeginTalkspurt();
        mixer.Write(Constant(GameAudioMixer.MaxSamples, 0.1f));
        var quiet = new short[2400];
        mixer.Mix(quiet);
        Assert.InRange(quiet[^1] / (float)short.MaxValue, 0.199f, 0.201f);

        // A voice at a constant 0.2: the game drops from 0.2 to 0.1 after a moment.
        var talking = Enumerable.Repeat((short)(0.2f * short.MaxValue), 4800).ToArray();
        mixer.Mix(talking);
        Assert.InRange(talking[^1] / (float)short.MaxValue, 0.298f, 0.305f);

        mixer.Write(Constant(GameAudioMixer.StartSamples, 0.25f));
        var shouting = Enumerable.Repeat(short.MaxValue, 2400).ToArray();
        mixer.Mix(shouting);
        Assert.All(shouting, s => Assert.InRange(s, (short)0, (short)(0.9f * short.MaxValue)));
    }

    [Fact]
    public void Mixer_AtLevelZero_SendsTheVoiceAlone()
    {
        var mixer = new GameAudioMixer { Level = 0 };
        mixer.BeginTalkspurt();
        mixer.Write(Constant(GameAudioMixer.StartSamples, 0.2f));
        var mic = new short[960];
        mixer.Mix(mic);
        Assert.All(mic, s => Assert.Equal(0, s));
    }

    // ---- When we capture ----

    /// <summary>Delivers 0.1 for as long as it runs, or fails.</summary>
    private sealed class FakeCapture : IProcessAudioCapture
    {
        public volatile int Pid;
        public volatile bool Fails;
        public volatile int Runs;

        public void Run(int pid, StereoAudioHandler onAudio, CancellationToken token)
        {
            Runs++;
            Pid = pid;
            if (Fails) throw new InvalidOperationException("no capture here");
            while (!token.WaitHandle.WaitOne(5)) onAudio(Constant(960, 0.1f));
            Pid = 0;
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "timed out");
            await Task.Delay(5);
        }
    }

    private static OpenFreqLinkRadios Radios(bool on) =>
        new([new OpenFreqLinkSlot("prc117f", "AN/PRC-117F", on, 251_000_000, 1, true, 10, "JTAC")]);

    private static (OpenFreqLinkService Link, FakeCapture Capture, GameAudioService Service) Linked(int? pid = 4242,
        bool fails = false)
    {
        var link = new OpenFreqLinkService(NullLogger<OpenFreqLinkService>.Instance);
        var capture = new FakeCapture { Fails = fails };
        var service = new GameAudioService(link, capture, NullLogger<GameAudioService>.Instance);
        link.Apply(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0", pid));
        link.Apply(new OpenFreqLinkWorld(true));
        link.Apply(Radios(on: true));
        return (link, capture, service);
    }

    [Fact]
    public async Task Service_CapturesTheLinkedProcess_AndStopsWhenTheLinkIsLost()
    {
        var (link, capture, service) = Linked();
        using var _ = service;
        await Eventually(service.BeginTalkspurt);
        Assert.Equal(4242, capture.Pid);

        link.Disconnected();
        Assert.Null(link.ProcessId);
        Assert.False(service.BeginTalkspurt());
        await Eventually(() => capture.Pid == 0);
    }

    [Fact]
    public async Task Service_SendsWhatTheHandsetPicksUp()
    {
        var (_, _, service) = Linked();
        using var _1 = service;
        await Eventually(service.BeginTalkspurt);
        await Task.Delay(100);
        var mic = new short[480];
        service.Mix(mic);
        // The fake capture is a constant level, which no microphone passes on.
        Assert.All(mic, s => Assert.InRange(s, (short)-30, (short)30));
    }

    [Fact]
    public async Task Service_StopsOutsideTheWorld_WithTheRadioOff_AndWhenDisabled()
    {
        var (link, capture, service) = Linked();
        using var _ = service;
        (Action Off, Action On)[] switches =
        [
            (() => link.Apply(new OpenFreqLinkWorld(false)), () => link.Apply(new OpenFreqLinkWorld(true))),
            (() => link.Apply(Radios(on: false)), () => link.Apply(Radios(on: true))),
            (() => service.Enabled = false, () => service.Enabled = true)
        ];
        foreach (var (off, on) in switches)
        {
            await Eventually(service.BeginTalkspurt);
            off();
            Assert.False(service.BeginTalkspurt());
            await Eventually(() => capture.Pid == 0);
            on();
        }
    }

    [Fact]
    public async Task Service_WithoutAPid_OrWhenCaptureFails_SaysNo()
    {
        var (_, idle, withoutPid) = Linked(pid: null);
        using var a = withoutPid;
        var (_, failing, broken) = Linked(fails: true);
        using var b = broken;
        await Eventually(() => failing.Runs > 0);
        await Task.Delay(50);
        Assert.False(broken.BeginTalkspurt());
        Assert.False(withoutPid.BeginTalkspurt());
        Assert.Equal(0, idle.Runs);
    }

    // ---- Linux stream lookup ----

    private const string Stream =
        """{"index":7,"client":"42","properties":{"application.name":"PipeWire ALSA [openspot]","media.name":"ALSA Playback"}}""";

    private const string Dispatcher =
        """{"index":9,"client":"43","properties":{"application.name":"speech-dispatcher-dummy","application.process.id":"77"}}""";

    private static int? Find(string inputs, string clients, int pid, params string[] names) =>
        LinuxProcessAudioCapture.FindStream(LinuxProcessAudioCapture.ParseStreams(inputs, clients), p => p == pid,
            names.ToHashSet())?.Index;

    [Theory]
    [InlineData("application.process.id")]
    [InlineData("pipewire.sec.pid")]
    public void Linux_FindsAnAlsaStreamByItsClientsPid(string property)
    {
        var clients = $$$"""[{"index":42,"properties":{"{{{property}}}":"1234"}},{"index":43,"properties":{}}]""";
        Assert.Equal(7, Find($"[{Stream},{Dispatcher}]", clients, 1234));
        Assert.Null(Find($"[{Stream},{Dispatcher}]", clients, 999, "openspot"));
    }

    [Fact]
    public void Linux_FallsBackToTheProgramName()
    {
        Assert.Equal(7, Find($"[{Stream},{Dispatcher}]", "[]", 1234, "openspot"));
        Assert.Null(Find($"[{Stream},{Dispatcher}]", "[]", 1234, "other"));
        Assert.Null(Find("[]", "[]", 1234, "openspot"));
    }

    // ---- What a transmission carries ----

    private static async Task<(ServiceHarness Harness, FakePlayback Playback, IReadOnlyList<(int, Guid)> Slots)> Transmitting(
        IGameAudioService gameAudio, RadioStationData.RadioStationType type)
    {
        var playback = new FakePlayback();
        var h = new ServiceHarness(gameAudio: gameAudio, playback: playback);
        await h.InitializeAuthenticatedAsync();
        h.Service.MicNormalizationEnabled = false;
        h.Service.SidetoneEnabled = true;
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(251_000, slot,
            new RadioStationData { Preset = RadioStationPresets.JTAC, Ppm = 0, Type = type });
        return (h, playback, [(251_000, slot)]);
    }

    /// <summary>Records the first sample and the ambient SFX of each buffer sent.</summary>
    private static List<(short Sample, AmbientNoiseType Ambient)> RecordSent(ServiceHarness h)
    {
        var sent = new List<(short, AmbientNoiseType)>();
        h.Client.WhenForAnyArgs(c => c.SendAudio(default, default!, default)).Do(call =>
            sent.Add((call.Arg<Memory<short>>().Span[0],
                call.Arg<List<(int, double, double, Vector3?, Vector3?, AmbientNoiseType)>>()[0].Item6)));
        return sent;
    }

    /// <summary>Adds 1000 to every sample.</summary>
    private sealed class FakeGameAudio(bool captures) : IGameAudioService
    {
        public bool Enabled { get; set; }
        public double Level { get; set; }
        public int Mixes { get; private set; }
        public bool BeginTalkspurt() => captures;

        public void Mix(Span<short> mic)
        {
            Mixes++;
            foreach (ref var s in mic) s += 1000;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Transmission_CarriesTheGame_WithTheStationsOwnProfile_AndKeepsSidetoneClean()
    {
        var game = new FakeGameAudio(captures: true);
        var (h, playback, slots) = await Transmitting(game, RadioStationData.RadioStationType.OPENFREQLINK);
        var sent = RecordSent(h);

        h.Service.TransmitMic([100, 100], slots);

        Assert.Equal([((short)1100, RadioStationPresets.JTAC.AmbientNoiseType)], sent);
        Assert.Equal([100f / short.MaxValue, 100f / short.MaxValue], playback.Sidetone);
        Assert.Equal([1100f / short.MaxValue, 1100f / short.MaxValue], playback.OwnVoice);
    }

    [Theory]
    [InlineData(false, RadioStationData.RadioStationType.OPENFREQLINK)]
    [InlineData(true, RadioStationData.RadioStationType.STATIONARY)]
    public async Task Transmission_WithoutCapture_OrFromAnotherStation_CarriesTheVoiceAlone(bool captures,
        RadioStationData.RadioStationType type)
    {
        var game = new FakeGameAudio(captures);
        var (h, _, slots) = await Transmitting(game, type);
        var sent = RecordSent(h);

        h.Service.TransmitMic([100, 100], slots);

        Assert.Equal([((short)100, RadioStationPresets.JTAC.AmbientNoiseType)], sent);
        Assert.Equal(0, game.Mixes);
    }
}
