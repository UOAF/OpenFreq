using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Models;
using OpenFreq.Client.Models.OpenFreqLink;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Common;
using OpenFreqAudio;
using OpenFreqClient.Models;
using OpenFreqClient.Services;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreqClient.ViewModels;

/// <summary>
/// OpenFreq Link mode: one location whose cards are the linked app's radio slots. The linked app tunes them and keys them; we
/// report what each slot receives back to the linked app.
/// </summary>
public partial class ChannelCardListViewModel
{
    private const string OpenFreqLinkLocationName = "OpenFreq Link";

    private IOpenFreqLinkService? _openFreqLink;
    public LocationViewModel? OpenFreqLinkLocation { get; internal set; }

    // Slot id → card. Changed only inside the link's chain; the signal handler reads it from other threads.
    private readonly ConcurrentDictionary<string, ChannelCardViewModel> _openFreqLinkCards = new();
    private readonly HashSet<Guid> _openFreqLinkTransmitting = [];

    // Who is talking on each frequency, for the rx talker. Written on the peer activity thread.
    private readonly Dictionary<int, string?> _openFreqLinkTalkers = new();
    private readonly Lock _openFreqLinkTalkersLock = new();

    // One chain for every linked-app change (slot switches, PTT, teardown), so they run in the order the linked app sent
    // them: a PTT press right after a retune must key the new frequency.
    private readonly Lock _openFreqLinkLock = new();
    private Task _openFreqLinkTail = Task.CompletedTask;

    private void AttachOpenFreqLink(IOpenFreqLinkService? link)
    {
        _openFreqLink = link;
        if (link == null) return;
        link.SlotsChanged += OnOpenFreqLinkSlotsChanged;
        link.PttChanged += OnOpenFreqLinkPtt;
        link.ConnectionChanged += OnOpenFreqLinkConnectionChanged;
        _openFreqService.PeerActivityReceived += OnOpenFreqLinkPeerActivity;
        WeakReferenceMessenger.Default.Register<SignalStrengthTracker.SignalStrengthUpdateMessage>(this,
            (_, m) => OnOpenFreqLinkSignal(m));
    }

    private void DetachOpenFreqLink()
    {
        if (_openFreqLink == null) return;
        _openFreqLink.SlotsChanged -= OnOpenFreqLinkSlotsChanged;
        _openFreqLink.PttChanged -= OnOpenFreqLinkPtt;
        _openFreqLink.ConnectionChanged -= OnOpenFreqLinkConnectionChanged;
        _openFreqService.PeerActivityReceived -= OnOpenFreqLinkPeerActivity;
        WeakReferenceMessenger.Default.Unregister<SignalStrengthTracker.SignalStrengthUpdateMessage>(this);
    }

    /// <summary>Hands a card built outside the dispatcher to a slot, for tests (CreateChannel needs the UI thread).</summary>
    internal void AdoptOpenFreqLinkCard(string slot, ChannelCardViewModel card) => _openFreqLinkCards[slot] = card;

    /// <summary>Completes once every linked-app change queued so far has run. For tests.</summary>
    internal Task OpenFreqLinkSettled()
    {
        lock (_openFreqLinkLock) return _openFreqLinkTail;
    }

    private void OnOpenFreqLinkSlotsChanged(object? sender, IReadOnlyList<OpenFreqLinkSlot> slots) => SyncOpenFreqLinkSlots();

    /// <summary>Tunes and joins every card from the slots the linked app reports now.</summary>
    private void SyncOpenFreqLinkSlots()
    {
        if (!_settings.ModeIsOpenFreqLink) return;
        QueueOpenFreqLink("slot sync", ApplyOpenFreqLinkSlotsAsync);
    }

    private void OnOpenFreqLinkConnectionChanged(object? sender, bool connected)
    {
        if (connected || !_settings.ModeIsOpenFreqLink) return;
        // A lost link must not leave the microphone keyed or the slots joined.
        QueueOpenFreqLink("teardown", TearDownOpenFreqLinkAsync);
    }

    private void OnOpenFreqLinkPtt(object? sender, OpenFreqLinkPtt ptt)
    {
        if (!_settings.ModeIsOpenFreqLink) return;
        QueueOpenFreqLink(ptt.Down ? "PTT down" : "PTT up", async () =>
        {
            if (!_openFreqLinkCards.TryGetValue(ptt.Slot, out var card))
            {
                _logger.LogWarning("Linked app PTT for unknown slot {Slot}", ptt.Slot);
                return;
            }

            if (ptt.Down)
            {
                if (card.ConnectionStatus == Channel.ChannelConnectionStatus.Disconnected) return;
                _openFreqLinkTransmitting.Add(card.Id);
                await _openFreqService.StartTransmissionAsync(card.FrequencyKhz, card.Id);
            }
            else if (_openFreqLinkTransmitting.Remove(card.Id))
            {
                await _openFreqService.StopTransmissionAsync(card.Id);
            }
        });
    }

    private void QueueOpenFreqLink(string action, Func<Task> change)
    {
        lock (_openFreqLinkLock)
        {
            var previous = _openFreqLinkTail;
            _openFreqLinkTail = Task.Run(async () =>
            {
                // This never throws, because each change catches its own exception.
                await previous;
                try
                {
                    await change();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Linked app {Action} failed", action);
                }
            });
        }
    }

    private async Task ApplyOpenFreqLinkSlotsAsync()
    {
        if (_openFreqLink == null || !_settings.ModeIsOpenFreqLink) return;
        var slots = _openFreqLink.Slots;

        if (OpenFreqLinkLocation == null)
        {
            if (slots.Count == 0) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Our own copy of the preset: the linked app sets the transmit power on it.
                OpenFreqLinkLocation = CreateLocation(OpenFreqLinkLocationName, CopyPreset(RadioStationPresets.JTAC),
                    RadioStationData.RadioStationType.OPENFREQLINK);
                SelectedLocation ??= OpenFreqLinkLocation;
            });
        }

        var location = OpenFreqLinkLocation!;
        foreach (var gone in _openFreqLinkCards.Keys.Except(slots.Select(s => s.Id)).ToList())
        {
            var card = _openFreqLinkCards[gone];
            _openFreqLinkCards.TryRemove(gone, out _);
            await StopOpenFreqLinkTransmissionAsync(card);
            await location.ApplySlotStateAsync(card, card.FrequencyKhz, false);
            await Dispatcher.UIThread.InvokeAsync(() => location.Channels.Remove(card));
        }

        foreach (var slot in slots)
        {
            if (!_openFreqLinkCards.TryGetValue(slot.Id, out var card))
            {
                card = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var created = location.CreateChannel(slot.FrequencyKhz, slot.Label, false);
                    created.IsEditable = false;
                    return created;
                });
                _openFreqLinkCards[slot.Id] = card;
            }

            ApplyOpenFreqLinkPreset(location.RadioStationData.Preset, slot);

            // An off radio may report no frequency; the card keeps showing the last one.
            var frequencyKhz = slot.FrequencyKhz > 0 ? slot.FrequencyKhz : card.FrequencyKhz;
            if (frequencyKhz != card.FrequencyKhz || !slot.On)
                await StopOpenFreqLinkTransmissionAsync(card);

            card.IsSquelchEnabled = slot.Squelch;
            await location.ApplySlotStateAsync(card, frequencyKhz, slot.On && frequencyKhz > 0);
            if (slot.On && frequencyKhz > 0)
                _openFreqService.SetVolume(frequencyKhz, card.Id, OpenFreqLinkGain(slot.Volume));
        }
    }

    private async Task TearDownOpenFreqLinkAsync()
    {
        foreach (var card in _openFreqLinkCards.Values)
            await StopOpenFreqLinkTransmissionAsync(card);
        _openFreqLinkCards.Clear();
        lock (_openFreqLinkTalkersLock) _openFreqLinkTalkers.Clear();

        if (OpenFreqLinkLocation is { } location)
        {
            OpenFreqLinkLocation = null;
            await DeleteLocation(location);
        }
    }

    private async Task StopOpenFreqLinkTransmissionAsync(ChannelCardViewModel card)
    {
        if (_openFreqLinkTransmitting.Remove(card.Id))
            await _openFreqService.StopTransmissionAsync(card.Id);
    }

    /// <summary>
    /// The linked app sends the volume knob position 0–1. It maps to -40 dB … 0 dB, and 0 is silent, like a radio knob.
    /// </summary>
    internal static float OpenFreqLinkGain(float volume) =>
        volume <= 0 ? 0f : (float)Math.Pow(10, 2 * (Math.Min(volume, 1f) - 1));

    private static RadioStationPreset CopyPreset(RadioStationPreset p) =>
        new(p.Name ?? "JTAC", p.Category ?? "", p.AntennaElevation_m, p.TxPower_W, p.NoiseFigure_dB, p.MinPpm,
            p.MaxPpm, p.AmbientNoiseType, p.Description ?? "");

    /// <summary>The linked app's transmit power replaces the preset's.</summary>
    private static void ApplyOpenFreqLinkPreset(RadioStationPreset preset, OpenFreqLinkSlot slot)
    {
        if (slot.PowerW <= 0) return;
        preset.TxPower_W = slot.PowerW;
    }

    private void OnOpenFreqLinkPeerActivity(object? sender, PeerActivityEventArgs e)
    {
        if (!_settings.ModeIsOpenFreqLink) return;
        lock (_openFreqLinkTalkersLock)
        {
            _openFreqLinkTalkers[e.FrequencyKhz] = e.PeerData.Status == PeerData.PeerStatus.Transmitting
                ? e.PeerData.Name
                : null;
        }
    }

    private void OnOpenFreqLinkSignal(SignalStrengthTracker.SignalStrengthUpdateMessage message)
    {
        if (_openFreqLink is not { IsConnected: true } link || !_settings.ModeIsOpenFreqLink) return;
        string? talker;
        lock (_openFreqLinkTalkersLock) _openFreqLinkTalkers.TryGetValue(message.FrequencyKhz, out talker);

        // The cards are read off the chain here; a stale read only delays one meter update.
        foreach (var (slot, card) in _openFreqLinkCards.ToArray())
        {
            if (card.FrequencyKhz != message.FrequencyKhz) continue;
            var signal = (float)Math.Round(Math.Clamp(message.StrengthPercent / 100f, 0f, 1f), 2);
            link.SendRx(new OpenFreqLinkRx(slot, signal, signal > 0 ? talker : null));
        }
    }
}
