using OpenFreq.Client.Models;
using OpenFreq.Common;
using OpenFreqAudio;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Tests that <see cref="OpenFreqClient.Services.OpenFreqService"/> gives each slot's receiver the noise figure
/// of its location's preset, which sets how much of the slot's noise is Gaussian.
/// </summary>
public class OpenFreqServiceNoiseFigureTests
{
    private const int Freq = 251_000;

    private static RadioStationData Station(RadioStationPreset preset) => new() { Preset = preset, Ppm = 0 };

    [Fact]
    public async Task Join_SendsTheNoiseFigureBeforeTheTune()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var slot = Guid.NewGuid();

        await h.Service.JoinFrequencyAsync(Freq, slot, Station(RadioStationPresets.GCI_LowTower));

        // In this order, the slot's noise generator starts with the right split.
        Received.InOrder(() =>
        {
            h.Playback.SetNoiseFigure(Freq, slot, RadioStationPresets.GCI_LowTower.NoiseFigure_dB);
            h.Playback.TuneFrequency(Freq, slot);
        });
    }

    [Fact]
    public async Task PresetChange_SendsTheNewNoiseFigureToEverySlotOfTheLocation()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var station = Station(RadioStationPresets.GCI_LowTower);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await h.Service.JoinFrequencyAsync(Freq, first, station);
        await h.Service.JoinFrequencyAsync(Freq, second, station);
        h.Playback.ClearReceivedCalls();

        station.Preset = RadioStationPresets.ATC_Major;

        h.Playback.Received(1).SetNoiseFigure(Freq, first, RadioStationPresets.ATC_Major.NoiseFigure_dB);
        h.Playback.Received(1).SetNoiseFigure(Freq, second, RadioStationPresets.ATC_Major.NoiseFigure_dB);
    }

    [Fact]
    public async Task PresetChange_AfterLeave_SendsNothing()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var station = Station(RadioStationPresets.GCI_LowTower);
        var slot = Guid.NewGuid();
        await h.Service.JoinFrequencyAsync(Freq, slot, station);
        await h.Service.LeaveFrequencyAsync(Freq, slot);
        h.Playback.ClearReceivedCalls();

        station.Preset = RadioStationPresets.ATC_Major;

        h.Playback.DidNotReceiveWithAnyArgs().SetNoiseFigure(default, default, default);
    }

    [Fact]
    public async Task PresetChange_AfterDisconnect_SendsNothing()
    {
        var h = new ServiceHarness();
        await h.InitializeAuthenticatedAsync();
        var station = Station(RadioStationPresets.GCI_LowTower);
        await h.Service.JoinFrequencyAsync(Freq, Guid.NewGuid(), station);
        h.Client.ConnectionStateChanged +=
            Raise.EventWith(new ConnectionStateChangedEventArgs(ConnectionState.Disconnected));
        h.Playback.ClearReceivedCalls();

        station.Preset = RadioStationPresets.ATC_Major;

        h.Playback.DidNotReceiveWithAnyArgs().SetNoiseFigure(default, default, default);
    }
}
