using System;
using FalconBmsDataService.Models;
using FalconRadioService.Models;
using OpenFreq.Client.Services.Interfaces;

namespace FalconRadioService.Services;

public interface IFalconRadioSharedMemoryService : IDisposable, ILifecycleService
{
    // True while another client (IVC or another OpenFreq instance) owns the radio mutex, so we don't.
    bool HasConflict { get; }

    // Current data (thread-safe)
    string? LogbookName { get; }
    RadioChannel? GetRadioChannel(RadioType radioType);
    ConnectionParameters? ConnectionParameters { get; }

    // The RCC intercom volume, see BmsVolume.RadioKnobValue. Null until the first RCC read.
    int? IntercomVolume { get; }

    // Client status management
    ClientStatusFlags GetClientStatus();
    void SetClientStatus(ClientStatusFlags flags);
    void AddClientStatus(ClientStatusFlags flags);
    void RemoveClientStatus(ClientStatusFlags flags);

    // State change events
    event EventHandler<ServiceStateChangedEventArgs>? StateChanged;

    // Radio change events (fired only on subsequent changes)
    event EventHandler<RadioFrequencyChangedEventArgs>? FrequencyChanged;
    event EventHandler<RadioVolumeChangedEventArgs>? VolumeChanged;
    event EventHandler<RadioPttChangedEventArgs>? PttChanged;
    event EventHandler<RadioPowerChangedEventArgs>? PowerChanged;

    // Connection parameter changes
    event EventHandler<ConnectionParametersChangedEventArgs>? ConnectionParametersChanged;

    // Logbook name change (mPlayerMap[0].LogBookName — populated once in-game)
    event EventHandler<LogbookNameChangedEventArgs>? LogbookNameChanged;

    // Raised when another radio client owns the mutex on Start()
    event EventHandler? RadioClientConflict;
    event EventHandler? RadioClientConflictResolved;

    // BMS parks a radio on a dummy frequency that nobody can transmit to. The names come from
    // FALCLIB/RadioSpectrum.cpp: UHF_GUARD_OFF and VHF_GUARD_OFF.
    public const int BmsRadioOffFrequency = 9999;
    public const int BmsVhfRadioOffFrequency = 9998;

    public static bool IsBmsParkingFrequency(int frequencyKhz) =>
        frequencyKhz is BmsRadioOffFrequency or BmsVhfRadioOffFrequency;
}
