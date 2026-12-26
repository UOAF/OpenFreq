using FalconBmsDataService.Services;
using FalconRadioService.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenFreq.Client.Models;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Common;
using OpenFreq.Services.Acmi;
using OpenFreqAudio;
using OpenFreqClient.Models;
using OpenFreqClient.Services;
using OpenFreqClient.Services.Audio;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Builds a real <see cref="OpenFreqService"/> wired to substituted dependencies. The network client
/// (<see cref="IRtcClient"/>) and BASS playback (<see cref="IPlaybackService"/>) are NSubstitute fakes,
/// so the service runs fully in-process with no sockets or audio device.
/// </summary>
internal sealed class ServiceHarness
{
    public IRtcClient Client { get; } = Substitute.For<IRtcClient>();
    public IPlaybackService Playback { get; }
    public ISignalCalculator SignalCalculator { get; } = Substitute.For<ISignalCalculator>();
    /// <summary>Gives <see cref="SignalCalculator"/> for any files, unless a test changes it</summary>
    public ISignalCalculatorFactory SignalCalculatorFactory { get; } = Substitute.For<ISignalCalculatorFactory>();
    public IFalconSharedMemoryService Falcon { get; } = Substitute.For<IFalconSharedMemoryService>();
    public IFalconRadioSharedMemoryService FalconRadio { get; } = Substitute.For<IFalconRadioSharedMemoryService>();
    public IAcmiClientService Acmi { get; } = Substitute.For<IAcmiClientService>();

    public OpenFreqService Service { get; }

    /// <summary>Builds the service on fresh substitutes.</summary>
    /// <param name="logger">The service's logger. Defaults to a null logger.</param>
    /// <param name="gameAudio">The linked app's sound. Defaults to none.</param>
    /// <param name="playback">Playback. Defaults to a substitute.</param>
    /// <param name="link">The OpenFreq Link. Defaults to none.</param>
    public ServiceHarness(ILogger<OpenFreqService>? logger = null, IGameAudioService? gameAudio = null,
        IPlaybackService? playback = null, IOpenFreqLinkService? link = null)
    {
        Playback = playback ?? Substitute.For<IPlaybackService>();
        var rtcFactory = Substitute.For<IRtcClientFactory>();
        rtcFactory.Create(default!, default!, default!, default).ReturnsForAnyArgs(Client);

        var playbackFactory = Substitute.For<IPlaybackServiceFactory>();
        playbackFactory.Create(default!, default).ReturnsForAnyArgs(Playback);

        SignalCalculatorFactory.Create(default!, default!).ReturnsForAnyArgs(SignalCalculator);

        Service = new OpenFreqService(
            Falcon, FalconRadio, logger ?? NullLogger<OpenFreqService>.Instance, NullLoggerFactory.Instance, Acmi,
            rtcFactory, playbackFactory, SignalCalculatorFactory, link, gameAudio);
    }

    /// <summary>Run Initialize() with sane defaults (GCI mode, device 0).</summary>
    public Task InitializeAsync(IOpenFreqService.Mode mode = IOpenFreqService.Mode.GCI)
    {
        var settings = new OpenFreqSettings
        {
            OpenFreqServerAddress = "localhost",
            OpenFreqPassword = "",
            DisplayName = "Tester",
            OwnPositionMode = mode
        };
        return Service.Initialize(settings, recordingDeviceIndex: 0, playbackDeviceIndex: 0);
    }

    /// <summary>Initialize + mark the fake client authenticated so join/leave proceed.</summary>
    public async Task InitializeAuthenticatedAsync()
    {
        await InitializeAsync();
        Client.IsAuthenticated.Returns(true);
    }

    public static RadioStationData NewRadioStation() =>
        new() { Preset = RadioStationPresets.FighterF16, Ppm = 0 };
}
