using Microsoft.Extensions.Logging.Abstractions;
using OpenFreq.Client.Models;
using OpenFreq.Client.Models.OpenFreqLink;
using OpenFreq.Client.Services;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Common;
using OpenFreqAudio;
using OpenFreqClient.Services.Audio;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Clear voice: talking in person to players nearby, over the OpenFreq Link.
/// </summary>
public class ClearVoiceTests
{
    private const int Frame = VoiceDetector.FrameSamples;

    /// <summary>10 ms of noise at about this level, or of a 200 Hz tone.</summary>
    private static short[] Noise(Random random, double rms) => Enumerable.Range(0, Frame)
        .Select(_ => (short)((random.NextDouble() * 2 - 1) * Math.Sqrt(3) * rms * short.MaxValue)).ToArray();

    private static short[] Tone(double rms, double hz = 200) => Enumerable.Range(0, Frame)
        .Select(n => (short)(Math.Sin(2 * Math.PI * hz * n / AudioFormat.SampleRate) * Math.Sqrt(2) * rms * short.MaxValue))
        .ToArray();

    // ---- Speech detection ----

    private static VoiceDetector InARoom(Random random, double noise)
    {
        var detector = new VoiceDetector();
        for (var i = 0; i < 1000; i++) Assert.False(detector.Process(Noise(random, noise)));
        return detector;
    }

    [Theory]
    [InlineData(0.0, 0.01)]
    [InlineData(0.001, 0.02)]
    [InlineData(0.01, 0.1)] // a loud room
    public void Detector_StartsWithin30Ms_KeepsThroughAPause_AndEnds(double noise, double voice)
    {
        var random = new Random(1);
        var detector = InARoom(random, noise);
        Assert.False(detector.Process(Tone(voice)));
        Assert.False(detector.Process(Tone(voice)));
        for (var i = 0; i < 50; i++) Assert.True(detector.Process(Tone(voice)));
        for (var i = 0; i < 40; i++) Assert.True(detector.Process(Noise(random, noise)));
        for (var i = 0; i < 5; i++) Assert.True(detector.Process(Tone(voice)));

        var tail = 0;
        while (detector.Process(Noise(random, noise))) Assert.True(++tail < 60);
        for (var i = 0; i < 100; i++) Assert.False(detector.Process(Noise(random, noise)));
    }

    [Fact]
    public void Detector_IgnoresClicksAndRumble()
    {
        var random = new Random(1);
        var detector = InARoom(random, 0.001);
        for (var i = 0; i < 20; i++)
        {
            Assert.False(detector.Process(Tone(0.1, 2000)));
            for (var j = 0; j < 10; j++) Assert.False(detector.Process(Noise(random, 0.001)));
        }

        for (var i = 0; i < 100; i++) Assert.False(detector.Process(Tone(0.005, 20)));
    }

    [Fact]
    public void Detector_GetsUsedToANewConstantNoise()
    {
        var random = new Random(1);
        var detector = InARoom(random, 0.001);
        for (var i = 0; i < 600; i++) detector.Process(Noise(random, 0.02));
        for (var i = 0; i < 300; i++) Assert.False(detector.Process(Noise(random, 0.02)));
    }

    // ---- Where a voice comes from ----

    private static (float Left, float Right) From(double east, double north, double? yaw = 0) =>
        ClearVoice.Gains(new Vector3(1000, 1000, 50), yaw, new Vector3(1000 + east, 1000 - north, 50));

    private static double Level((float Left, float Right) g) => Math.Sqrt(g.Left * g.Left + g.Right * g.Right);

    [Fact]
    public void Gains_FollowTheSide_AndTheHead()
    {
        var east = From(5, 0);
        Assert.True(east.Right > 5 * east.Left);
        var lookingSouth = From(5, 0, yaw: 180);
        Assert.Equal(east.Left, lookingSouth.Right, 3);
        Assert.Equal(east.Right, lookingSouth.Left, 3);

        foreach (var middle in new[] { From(0, 5), From(5, 0, yaw: 90), From(5, 0, yaw: null), From(0, -5) })
            Assert.Equal(middle.Left, middle.Right, 3);
    }

    [Fact]
    public void Gains_FallWithDistance_ToNothingAt40Meters()
    {
        Assert.Equal(1, Level(From(0, 1)), 3);
        Assert.Equal(1, Level(From(0, 2)), 3);
        Assert.Equal(0.5, Level(From(0, 4)), 3);
        Assert.Equal(0.1, Level(From(0, 20)), 3);
        Assert.InRange(Level(From(0, 39)), 0.0001, 0.01);
        Assert.Equal((0, 0), From(0, 40));
        Assert.Equal((0, 0), From(double.NaN, 0));
        Assert.Equal(1, Level(From(0, 0)), 3);
    }

    [Theory]
    [InlineData("", false, "", false, 0)]
    [InlineData("7", false, "7", false, 0)]
    [InlineData("7", false, "", false, 1)]
    [InlineData("", false, "7", false, 1)]
    [InlineData("7", false, "8", false, 2)]
    [InlineData("7", true, "", false, 0)] // the hatch is outside...
    [InlineData("7", true, "8", false, 1)]
    [InlineData(null, false, "7", false, 0)] // an old server or app
    [InlineData("7", false, null, false, 0)]
    public void Vehicles_MuffleTheVoice_ForEachBodyInBetween(string? mine, bool myHatch, string? theirs,
        bool theirHatch, int bodies)
    {
        var (level, cutoffHz) = ClearVoice.ThroughVehicles(mine, myHatch, theirs, theirHatch);
        Assert.Equal(new[] { 1, 0.32f, 0.1f }[bodies], level);
        Assert.Equal(new[] { float.PositiveInfinity, 1000, 500 }[bodies], cutoffHz);
        Assert.Equal((level, cutoffHz), ClearVoice.ThroughVehicles(theirs, theirHatch, mine, myHatch));
    }

    [Fact]
    public void Vehicles_LetSomeOfTheVoiceThroughTheirOwnHatch()
    {
        var (level, cutoffHz) = ClearVoice.ThroughVehicles("7", true, "7", false);
        Assert.InRange(level, 0.33f, 0.99f);
        Assert.InRange(cutoffHz, 1001, 10000);
    }

    // ---- The service ----

    private static async Task<(ServiceHarness Harness, OpenFreqLinkService Link, FakePlayback Playback)> LinkedAsync()
    {
        var link = new OpenFreqLinkService(NullLogger<OpenFreqLinkService>.Instance);
        var playback = new FakePlayback();
        var h = new ServiceHarness(playback: playback, link: link);
        await h.InitializeAsync();
        h.Service.MicNormalizationEnabled = false;
        link.Apply(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0"));
        link.Apply(new OpenFreqLinkWorld(true));
        link.Apply(new OpenFreqLinkPose(0, 0, 0, 0, 0, 0, YawDeg: 0));
        h.Client.IsAuthenticated.Returns(true);
        return (h, link, playback);
    }

    [Fact]
    public async Task Room_IsJoinedWhileSwitchedOnInTheWorld()
    {
        var (h, link, _) = await LinkedAsync();
        await h.Client.DidNotReceiveWithAnyArgs().JoinFrequencyAsync(default);

        (Action Off, Action On)[] switches =
        [
            (() => link.Apply(new OpenFreqLinkClearVoice(false)), () => link.Apply(new OpenFreqLinkClearVoice(true))),
            (() => link.Apply(new OpenFreqLinkWorld(false)), () => link.Apply(new OpenFreqLinkWorld(true))),
            (() => link.Disconnected(), () => { })
        ];
        link.Apply(new OpenFreqLinkClearVoice(true));
        foreach (var (off, on) in switches)
        {
            await h.Client.Received(1).JoinFrequencyAsync(ClearVoice.RoomKhz);
            await h.Client.DidNotReceiveWithAnyArgs().LeaveFrequencyAsync(default);
            off();
            await h.Client.Received(1).LeaveFrequencyAsync(ClearVoice.RoomKhz);
            h.Client.ClearReceivedCalls();
            on();
        }

        // A new link starts with it off.
        Assert.False(link.ClearVoiceOn);
    }

    [Fact]
    public async Task Room_IsLeftAfterAReconnect_IfItWasSwitchedOffMeanwhile()
    {
        var (h, link, _) = await LinkedAsync();
        link.Apply(new OpenFreqLinkClearVoice(true));
        h.Client.ClearReceivedCalls();

        h.Client.IsAuthenticated.Returns(false);
        link.Apply(new OpenFreqLinkClearVoice(false));
        await h.Client.DidNotReceiveWithAnyArgs().LeaveFrequencyAsync(default);

        h.Client.IsAuthenticated.Returns(true);
        h.Client.ConnectionStateChanged += Raise.EventWith(h.Client,
            new ConnectionStateChangedEventArgs(ConnectionState.Connected));
        await h.Client.Received(1).LeaveFrequencyAsync(ClearVoice.RoomKhz);
    }

    [Fact]
    public async Task Room_IsNotAFrequency()
    {
        var (h, _, playback) = await LinkedAsync();
        string? reason = null;
        AllPeersStatusEventArgs? shown = null;
        var joined = 0;
        h.Service.FrequencyConnectionStatusChanged += (_, e) => reason = e.Reason;
        h.Service.AllPeersStatusChanged += (_, e) => shown = e;
        h.Service.PeerJoined += (_, _) => joined++;

        await h.Service.JoinFrequencyAsync(ClearVoice.RoomKhz, Guid.NewGuid(), ServiceHarness.NewRadioStation());
        await h.Client.DidNotReceiveWithAnyArgs().JoinFrequencyAsync(default);
        Assert.Equal("Reserved for clear voice", reason);

        h.Client.AllPeersStatusUpdateReceived += Raise.EventWith(h.Client,
            new AllPeersStatusEventArgs(new() { [ClearVoice.RoomKhz] = [], [251_000] = [] }));
        Assert.Equal([251_000], shown!.AllPeers.Keys);

        h.Client.PeerJoined += Raise.EventWith(h.Client, new PeerEventArgs("p", "P", ClearVoice.RoomKhz));
        Assert.Equal(0, joined);
        Assert.Empty(playback.ClearVoice);
    }

    private static void Speak(ServiceHarness h, Vector3? position, bool in3d = true, string? vehicle = null) =>
        h.Client.AudioDataReceived += Raise.EventWith(h.Client, new AudioDataEventArgs("p", new short[] { 1, 2 },
            new AudioPacketMetadata
            {
                ClientId = "p",
                Frequencies = [new FrequencyTransmission(ClearVoice.RoomKhz, 0, 0, position, null, in3d) { Vehicle = vehicle }]
            }));

    [Fact]
    public async Task Speakers_AreHeardNearby_WhileSwitchedOn()
    {
        var (h, link, playback) = await LinkedAsync();
        var south = BmsHeightmapConverter.Default.LastRowYMeters;
        var nearby = new Vector3(5, south, 0);

        Speak(h, nearby);
        Assert.Empty(playback.ClearVoice);

        link.Apply(new OpenFreqLinkClearVoice(true));
        Speak(h, new Vector3(50, south, 0));
        Speak(h, nearby, in3d: false);
        Assert.Empty(playback.ClearVoice);

        Speak(h, nearby);
        Speak(h, null);
        Assert.Equal(2, playback.ClearVoice.Count);
        Assert.True(playback.ClearVoice[0].Right > playback.ClearVoice[0].Left);
        Assert.Equal(playback.ClearVoice[0].Right, playback.ClearVoice[1].Right);
    }

    [Fact]
    public async Task Speakers_InAnotherCar_AreMuffled()
    {
        var (h, link, playback) = await LinkedAsync();
        link.Apply(new OpenFreqLinkClearVoice(true));
        link.Apply(new OpenFreqLinkPose(0, 0, 0, 0, 0, 0, 0, Vehicle: "7"));
        var nearby = new Vector3(3, BmsHeightmapConverter.Default.LastRowYMeters, 0);

        Speak(h, nearby, vehicle: "7");
        Speak(h, nearby, vehicle: "8");
        Speak(h, null);

        Assert.Equal([float.PositiveInfinity, 500, 500], playback.ClearVoice.Select(v => v.CutoffHz));
        Assert.Equal(0.1f, playback.ClearVoice[1].Right / playback.ClearVoice[0].Right, 3);
    }

    [Fact]
    public void TheLinkedApp_IsToldWhileTheVoiceGoesOut()
    {
        var client = Substitute.For<IRtcClient>();
        client.IsAuthenticated.Returns(true);
        var link = Substitute.For<IOpenFreqLinkService>();
        link.IsConnected.Returns(true);
        link.InWorld.Returns(true);
        link.ClearVoiceOn.Returns(true);
        var told = new List<bool>();
        link.WhenForAnyArgs(l => l.SendClearVoiceState(default)).Do(c => told.Add(c.Arg<bool>()));
        var voice = new ClearVoice(link, () => new Vector3(0, 0, 0), NullLogger.Instance);
        var random = new Random(1);

        void Hear(int frames, bool speech)
        {
            for (var i = 0; i < frames; i++)
                voice.OnMicAudio(speech ? Tone(0.1) : Noise(random, 0.001), false, client);
        }

        voice.Update(client, null);
        Hear(100, speech: false);
        Assert.Empty(told);
        Hear(50, speech: true);
        Assert.Equal([true], told);
        Hear(100, speech: false);
        Assert.Equal([true, false], told);

        // Cut off in the middle of a word.
        Hear(50, speech: true);
        voice.OnMicStopped();
        Assert.Equal([true, false, true, false], told);
        Hear(100, speech: false);
        Hear(50, speech: true);
        link.ClearVoiceOn.Returns(false);
        voice.Update(client, null);
        Hear(10, speech: true);
        Assert.Equal([true, false, true, false, true, false], told);
    }

    [Fact]
    public void Mic_SendsSpeech_FromTheFirstSyllableOn()
    {
        var sent = new List<short[]>();
        var client = Substitute.For<IRtcClient>();
        client.IsAuthenticated.Returns(true);
        client.WhenForAnyArgs(c => c.SendClearVoice(default, default, default!, default, default))
            .Do(c => sent.Add(c.Arg<Memory<short>>().ToArray()));
        var link = new OpenFreqLinkService(NullLogger<OpenFreqLinkService>.Instance);
        link.Apply(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0"));
        link.Apply(new OpenFreqLinkWorld(true));
        link.Apply(new OpenFreqLinkPose(0, 0, 0, 0, 0, 0, 0, Vehicle: "7", InHatch: true));
        var voice = new ClearVoice(link, () => new Vector3(0, 0, 0), NullLogger.Instance);
        var random = new Random(1);

        voice.OnMicAudio(Tone(0.1), false, client);
        link.Apply(new OpenFreqLinkClearVoice(true));
        voice.Update(client, null);

        for (var i = 0; i < 100; i++) voice.OnMicAudio(Noise(random, 0.001), false, client);
        Assert.Empty(sent);

        // BASS delivers odd sizes.
        var speech = Enumerable.Range(0, 20).SelectMany(_ => Tone(0.1)).ToArray();
        for (var i = 0; i < speech.Length; i += 100)
            voice.OnMicAudio(speech.AsSpan(i, Math.Min(100, speech.Length - i)), false, client);

        client.Received(1).MarkClearVoiceStartTime();
        client.Received(26).SendClearVoice(Arg.Any<Memory<short>>(), ClearVoice.RoomKhz, Arg.Any<Vector3>(), "7", true);
        Assert.Equal(26, sent.Count); // 8 frames from before the start, 2 of them speech, and the other 18
        Assert.Equal(speech, sent.Skip(6).SelectMany(s => s));

        link.Apply(new OpenFreqLinkClearVoice(false));
        voice.Update(client, null);
        voice.OnMicAudio(Tone(0.1), false, client);
        Assert.Equal(26, sent.Count);
    }
}
