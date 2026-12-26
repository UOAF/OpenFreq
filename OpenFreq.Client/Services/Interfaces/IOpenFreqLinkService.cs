using System;
using System.Collections.Generic;
using OpenFreq.Client.Models.OpenFreqLink;

namespace OpenFreq.Client.Services.Interfaces;

/// <summary>
/// The OpenFreq Link (OpenFreq Link mode): a WebSocket client to the linked app on the loopback interface. The linked app sends
/// its radio slots, push-to-talk and the antenna position; we send our server status and what we receive.
/// </summary>
public interface IOpenFreqLinkService : IDisposable, ILifecycleService
{
    /// <summary>The linked app answered our hello.</summary>
    bool IsConnected { get; }

    /// <summary>The linked app's port on 127.0.0.1. A change applies to the next connection attempt.</summary>
    int Port { get; set; }

    /// <summary>The linked app's process ID; null while not connected, or if the app doesn't send it.</summary>
    int? ProcessId { get; }

    OpenFreqLinkSession? Session { get; }

    /// <summary>The observer is in the linked app's 3D world: our game mode.</summary>
    bool InWorld { get; }

    IReadOnlyList<OpenFreqLinkSlot> Slots { get; }

    /// <summary>Latest antenna position; null outside the world or before the first pose.</summary>
    OpenFreqLinkPose? Pose { get; }

    /// <summary>The player switched clear voice on in the linked app. False while not connected.</summary>
    bool ClearVoiceOn { get; }

    event EventHandler<bool>? ConnectionChanged;
    event EventHandler<OpenFreqLinkSession>? SessionChanged;

    /// <summary>The linked app asks to connect to, or leave, an OpenFreq server. Raised on every `server` message; the link
    /// going down raises it with Connect false.</summary>
    event EventHandler<OpenFreqLinkVoiceServer>? VoiceServerChanged;

    OpenFreqLinkVoiceServer? VoiceServer { get; }
    event EventHandler<bool>? InWorldChanged;
    event EventHandler<IReadOnlyList<OpenFreqLinkSlot>>? SlotsChanged;
    event EventHandler<OpenFreqLinkPtt>? PttChanged;
    event EventHandler<bool>? ClearVoiceChanged;

    /// <summary>Sent now if connected, and again after each reconnect.</summary>
    void SendStatus(OpenFreqLinkStatus status);

    /// <summary>Sent if connected and different from the last value sent for the slot.</summary>
    void SendRx(OpenFreqLinkRx rx);

    /// <summary>Tells the linked app whether the player's clear voice is going out. Sent if connected.</summary>
    void SendClearVoiceState(bool sending);
}
