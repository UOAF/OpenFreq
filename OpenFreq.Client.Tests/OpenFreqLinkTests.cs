using System.Text.Json;
using FalconBmsDataService.Services;
using FalconRadioService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using OpenFreq.Client.Models;
using OpenFreq.Client.Models.OpenFreqLink;
using OpenFreq.Client.Services;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Services.Acmi;
using OpenFreqClient.Services.Interfaces;
using OpenFreqClient.ViewModels;

namespace OpenFreq.Client.Tests;

/// <summary>
/// The OpenFreq Link (protocol v1): frame parsing and writing, the link
/// state, and how the linked app's slots and PTT drive the channel cards.
/// </summary>
public class OpenFreqLinkTests
{
    private static OpenFreqLinkSlot Slot(bool on = true, long frequencyHz = 251_000_000, float volume = 1f) =>
        new("prc117f", "AN/PRC-117F", on, frequencyHz, volume, true, 10f, "JTAC");

    [Fact]
    public void Parse_ReadsEachMessageFromOpenFreqLink()
    {
        Assert.Equal(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0"),
            OpenFreqLinkProtocol.Parse("""{"type":"welcome","payload":{"protocol":1,"app":"OpenSpot","version":"0.1.0"}}"""));
        Assert.Equal(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0", 4242),
            OpenFreqLinkProtocol.Parse(
                """{"type":"welcome","payload":{"protocol":1,"app":"OpenSpot","version":"0.1.0","pid":4242}}"""));
        Assert.Equal(new OpenFreqLinkWorld(true),
            OpenFreqLinkProtocol.Parse("""{"type":"world","payload":{"in_world":true}}"""));
        Assert.Equal(new OpenFreqLinkPtt("prc117f", true),
            OpenFreqLinkProtocol.Parse("""{"type":"ptt","payload":{"slot":"prc117f","down":true}}"""));
        Assert.Equal(new OpenFreqLinkPose(1, 2, -3, 4, 5, 6),
            OpenFreqLinkProtocol.Parse(
                """{"type":"pose","payload":{"x_ft":1,"y_ft":2,"z_ft":-3,"vx_fps":4,"vy_fps":5,"vz_fps":6}}"""));

        Assert.Equal(new OpenFreqLinkPose(1, 2, -3, 4, 5, 6, 90.5, "7", true),
            OpenFreqLinkProtocol.Parse(
                """{"type":"pose","payload":{"x_ft":1,"y_ft":2,"z_ft":-3,"vx_fps":4,"vy_fps":5,"vz_fps":6,"yaw_deg":90.5,"vehicle":"7","in_hatch":true}}"""));
        Assert.Equal(new OpenFreqLinkClearVoice(true),
            OpenFreqLinkProtocol.Parse("""{"type":"clear_voice","payload":{"on":true}}"""));

        var session = (OpenFreqLinkSession)OpenFreqLinkProtocol.Parse(
            """{"type":"session","payload":{"callsign":null,"theater":{"name":"Korea KTO","new_terrain_dir":"/nt","object_dir":"/obj"}}}""")!;
        Assert.Null(session.Callsign);
        Assert.Equal(new OpenFreqLinkTheater("Korea KTO", "/nt", "/obj"), session.Theater);

        Assert.Equal(new OpenFreqLinkVoiceServer(true, "10.0.0.5:9987", "pw"),
            OpenFreqLinkProtocol.Parse("""{"type":"server","payload":{"connect":true,"address":"10.0.0.5:9987","password":"pw"}}"""));

        var radios = (OpenFreqLinkRadios)OpenFreqLinkProtocol.Parse(
            """{"type":"radios","payload":{"slots":[{"id":"prc117f","label":"AN/PRC-117F","on":true,"frequency_hz":251000000,"volume":1.0,"squelch":true,"power_w":10.0,"preset":"JTAC","later":1}]}}""")!;
        Assert.Equal([Slot()], radios.Slots);
    }

    [Fact]
    public void Parse_IgnoresUnknownTypes_AndRejectsFramesWithoutAType()
    {
        Assert.Null(OpenFreqLinkProtocol.Parse("""{"type":"something_new","payload":{"x":1}}"""));
        Assert.Throws<JsonException>(() => OpenFreqLinkProtocol.Parse("""{"payload":{}}"""));
    }

    [Fact]
    public void Frames_UseTheSignalingEnvelopeInSnakeCase()
    {
        Assert.Equal("""{"type":"rx","payload":{"slot":"prc117f","signal":0.5,"talker":"VIPER 1"}}""",
            OpenFreqLinkProtocol.Rx(new OpenFreqLinkRx("prc117f", 0.5f, "VIPER 1")));
        Assert.Equal("""{"type":"status","payload":{"server":"authenticated","error":null,"display_name":"JAWS"}}""",
            OpenFreqLinkProtocol.Status(new OpenFreqLinkStatus("authenticated", null, "JAWS")));
        Assert.Equal("""{"type":"clear_voice","payload":{"sending":true}}""",
            OpenFreqLinkProtocol.ClearVoice(new OpenFreqLinkClearVoiceState(true)));
        Assert.StartsWith("""{"type":"hello","payload":{"protocol":1,"client":"OpenFreq",""",
            OpenFreqLinkProtocol.Hello("1.0.0"));
    }

    [Theory]
    [InlineData(251_000_000, 251_000)]
    [InlineData(30_006_250, 30_006)]
    [InlineData(30_012_500, 30_013)]
    public void SlotFrequency_RoundsToWholeKhz(long hz, int khz) =>
        Assert.Equal(khz, Slot(frequencyHz: hz).FrequencyKhz);

    [Fact]
    public void Gain_IsSilentAtZero_AndFullAtOne()
    {
        Assert.Equal(0f, ChannelCardListViewModel.OpenFreqLinkGain(0f));
        Assert.Equal(1f, ChannelCardListViewModel.OpenFreqLinkGain(1f), 3);
        Assert.Equal(0.1f, ChannelCardListViewModel.OpenFreqLinkGain(0.5f), 3);
    }

    [Fact]
    public void Link_TracksStateAndDropsItOnDisconnect()
    {
        var link = new OpenFreqLinkService(NullLogger<OpenFreqLinkService>.Instance);
        var connection = new List<bool>();
        var world = new List<bool>();
        link.ConnectionChanged += (_, c) => connection.Add(c);
        link.InWorldChanged += (_, w) => world.Add(w);

        var servers = new List<OpenFreqLinkVoiceServer>();
        link.VoiceServerChanged += (_, s) => servers.Add(s);
        link.Apply(new OpenFreqLinkWelcome(1, "OpenSpot", "0.1.0"));
        link.Apply(new OpenFreqLinkVoiceServer(true, "10.0.0.5:9987", ""));
        link.Apply(new OpenFreqLinkWorld(true));
        link.Apply(new OpenFreqLinkRadios([Slot()]));
        link.Apply(new OpenFreqLinkPose(1, 2, 3, 0, 0, 0));
        Assert.True(link.IsConnected);
        Assert.True(link.InWorld);
        Assert.Single(link.Slots);
        Assert.NotNull(link.Pose);

        link.Disconnected();
        Assert.False(link.IsConnected);
        Assert.False(link.InWorld);
        Assert.Empty(link.Slots);
        Assert.Null(link.Pose);
        Assert.Equal([true, false], connection);
        Assert.Equal([true, false], world);
        // A lost link takes us off the server, as BMS ending its session does.
        Assert.Equal([new OpenFreqLinkVoiceServer(true, "10.0.0.5:9987", ""), new OpenFreqLinkVoiceServer(false, "10.0.0.5:9987", "")], servers);
    }

    [Fact]
    public async Task Slots_TuneTheCard_PttKeysIt_AndALostLinkUnkeysIt()
    {
        var openFreq = VmFactory.OpenFreq();
        openFreq.IsAuthenticated.Returns(true);
        var joined = new HashSet<(int, Guid)>();
        openFreq.JoinFrequencyAsync(default, default, default!).ReturnsForAnyArgs(ci =>
        {
            joined.Add((ci.ArgAt<int>(0), ci.ArgAt<Guid>(1)));
            return Task.CompletedTask;
        });
        openFreq.LeaveFrequencyAsync(default, default).ReturnsForAnyArgs(ci =>
        {
            joined.Remove((ci.ArgAt<int>(0), ci.ArgAt<Guid>(1)));
            return Task.CompletedTask;
        });
        openFreq.IsFrequencyJoined(default, default).ReturnsForAnyArgs(ci =>
            joined.Contains((ci.ArgAt<int>(0), ci.ArgAt<Guid>(1))));
        openFreq.GetJoinedFrequencies(default).ReturnsForAnyArgs(ci =>
            (IReadOnlyList<int>)joined.Where(j => j.Item2 == ci.ArgAt<Guid>(0)).Select(j => j.Item1).ToList());

        var link = Substitute.For<IOpenFreqLinkService>();
        var settings = VmFactory.Settings(openFreq);
        settings.ConnectionMode = IOpenFreqService.Mode.Link;
        var vm = new ChannelCardListViewModel(openFreq, VmFactory.Hotkey(), Substitute.For<IAcmiClientService>(),
            NullLogger<ChannelCardListViewModel>.Instance, Substitute.For<IFalconRadioSharedMemoryService>(),
            Substitute.For<IFalconSharedMemoryService>(), settings, link);

        // CreateChannel adds the card through the UI dispatcher, which doesn't run in tests.
        var location = VmFactory.Location(RadioStationData.RadioStationType.OPENFREQLINK, openFreq);
        var card = new ChannelCardViewModel(VmFactory.Hotkey(), "AN/PRC-117F", 0, false, location.RadioStationData,
            location, location.Settings);
        location.Channels.Add(card);
        vm.OpenFreqLinkLocation = location;
        vm.AdoptOpenFreqLinkCard("prc117f", card);

        link.Slots.Returns([Slot()]);
        link.SlotsChanged += Raise.Event<EventHandler<IReadOnlyList<OpenFreqLinkSlot>>>(link, link.Slots);
        await vm.OpenFreqLinkSettled();
        Assert.Equal(251_000, card.FrequencyKhz);
        Assert.Contains((251_000, card.Id), joined);
        Assert.Equal(10.0, location.RadioStationData.Preset.TxPower_W);

        link.PttChanged += Raise.Event<EventHandler<OpenFreqLinkPtt>>(link, new OpenFreqLinkPtt("prc117f", true));
        await vm.OpenFreqLinkSettled();
        await openFreq.Received(1).StartTransmissionAsync(251_000, card.Id);

        // Retuning while keyed unkeys the old frequency before joining the new one.
        link.Slots.Returns([Slot(frequencyHz: 254_250_000)]);
        link.SlotsChanged += Raise.Event<EventHandler<IReadOnlyList<OpenFreqLinkSlot>>>(link, link.Slots);
        await vm.OpenFreqLinkSettled();
        await openFreq.Received(1).StopTransmissionAsync(card.Id);
        Assert.Equal([(254_250, card.Id)], joined.ToList());

        link.PttChanged += Raise.Event<EventHandler<OpenFreqLinkPtt>>(link, new OpenFreqLinkPtt("prc117f", true));
        await vm.OpenFreqLinkSettled();
        await openFreq.Received(1).StartTransmissionAsync(254_250, card.Id);

        // The teardown ends with deleting the location on the UI thread, which doesn't run here; the
        // transmission must already be over by then.
        link.ConnectionChanged += Raise.Event<EventHandler<bool>>(link, false);
        await Task.Delay(200);
        await openFreq.Received(2).StopTransmissionAsync(card.Id);
    }
}
