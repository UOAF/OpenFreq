using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.Models.OpenFreqLink;
using OpenFreq.Client.Services.Interfaces;
using OpenFreq.Common;

namespace OpenFreq.Client.Services;

/// <summary>
/// Connects to the linked app while started, and retries every two seconds while the linked app is not there. Either program
/// can start first. Events are raised on the receive thread.
/// </summary>
public sealed class OpenFreqLinkService(ILogger<OpenFreqLinkService> logger) : IOpenFreqLinkService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, OpenFreqLinkRx> _lastRx = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private ClientWebSocket? _socket;
    private OpenFreqLinkStatus? _status;
    private IReadOnlyList<OpenFreqLinkSlot> _slots = [];

    public bool IsConnected { get; private set; }
    public int Port { get; set; } = OpenFreqLinkProtocol.DefaultPort;
    public int? ProcessId { get; private set; }
    public OpenFreqLinkSession? Session { get; private set; }
    public bool InWorld { get; private set; }
    public IReadOnlyList<OpenFreqLinkSlot> Slots => _slots;
    public OpenFreqLinkPose? Pose { get; private set; }
    public bool ClearVoiceOn { get; private set; }

    public event EventHandler<bool>? ConnectionChanged;
    public event EventHandler<OpenFreqLinkSession>? SessionChanged;
    public event EventHandler<OpenFreqLinkVoiceServer>? VoiceServerChanged;
    public OpenFreqLinkVoiceServer? VoiceServer { get; private set; }
    public event EventHandler<bool>? InWorldChanged;
    public event EventHandler<IReadOnlyList<OpenFreqLinkSlot>>? SlotsChanged;
    public event EventHandler<OpenFreqLinkPtt>? PttChanged;
    public event EventHandler<bool>? ClearVoiceChanged;

    public void Start()
    {
        lock (_lock)
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loop = Task.Run(() => RunAsync(token));
        }
    }

    public void Stop()
    {
        Task? loop;
        lock (_lock)
        {
            if (_cts == null) return;
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
            loop = _loop;
            _loop = null;
        }

        try
        {
            loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The loop logs its own failures.
        }
    }

    public void SendStatus(OpenFreqLinkStatus status)
    {
        _status = status;
        if (IsConnected) _ = SendAsync(OpenFreqLinkProtocol.Status(status));
    }

    public void SendRx(OpenFreqLinkRx rx)
    {
        if (!IsConnected) return;
        if (_lastRx.TryGetValue(rx.Slot, out var last) && last == rx) return;
        _lastRx[rx.Slot] = rx;
        _ = SendAsync(OpenFreqLinkProtocol.Rx(rx));
    }

    public void SendClearVoiceState(bool sending)
    {
        if (IsConnected) _ = SendAsync(OpenFreqLinkProtocol.ClearVoice(new OpenFreqLinkClearVoiceState(sending)));
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}{OpenFreqLinkProtocol.Path}"), token);
                _socket = socket;
                logger.LogInformation("OpenFreq Link connected on port {Port}", Port);
                await SendAsync(OpenFreqLinkProtocol.Hello(OpenFreqVersion.Current));
                await ReceiveAsync(socket, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await CloseAsync(socket);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or JsonException)
            {
                // The linked app isn't running (connection refused) or went away.
                logger.LogDebug("OpenFreq Link: {Message}", ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "OpenFreq Link failed");
            }
            finally
            {
                _socket = null;
                Disconnected();
            }

            try
            {
                await Task.Delay(RetryDelay, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                logger.LogInformation("Linked app closed the link: {Status} {Reason}", result.CloseStatus,
                    result.CloseStatusDescription);
                await CloseAsync(socket);
                return;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            if (result.MessageType != WebSocketMessageType.Text) continue;

            try
            {
                Apply(OpenFreqLinkProtocol.Parse(text));
            }
            catch (JsonException ex)
            {
                logger.LogWarning("OpenFreq Link: bad message: {Message}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Takes one message from the linked app into our state and raises the events. Internal for tests.
    /// </summary>
    internal void Apply(object? message)
    {
        switch (message)
        {
            case OpenFreqLinkWelcome welcome:
                logger.LogInformation("Linked app {Version} accepted protocol {Protocol}", welcome.Version,
                    welcome.Protocol);
                ProcessId = welcome.Pid;
                IsConnected = true;
                _lastRx.Clear();
                ConnectionChanged?.Invoke(this, true);
                if (_status != null) _ = SendAsync(OpenFreqLinkProtocol.Status(_status));
                break;
            case OpenFreqLinkSession session:
                Session = session;
                SessionChanged?.Invoke(this, session);
                break;
            case OpenFreqLinkVoiceServer server:
                VoiceServer = server;
                VoiceServerChanged?.Invoke(this, server);
                break;
            case OpenFreqLinkWorld world:
                if (!world.InWorld) Pose = null;
                if (world.InWorld == InWorld) break;
                InWorld = world.InWorld;
                InWorldChanged?.Invoke(this, InWorld);
                break;
            case OpenFreqLinkRadios radios:
                _slots = radios.Slots;
                SlotsChanged?.Invoke(this, _slots);
                break;
            case OpenFreqLinkPtt ptt:
                PttChanged?.Invoke(this, ptt);
                break;
            case OpenFreqLinkPose pose:
                Pose = pose;
                break;
            case OpenFreqLinkClearVoice clearVoice:
                if (clearVoice.On == ClearVoiceOn) break;
                ClearVoiceOn = clearVoice.On;
                ClearVoiceChanged?.Invoke(this, ClearVoiceOn);
                break;
            case OpenFreqLinkError error:
                logger.LogWarning("Linked app refused the link: {Code}: {Message}", error.Code, error.Message);
                break;
        }
    }

    /// <summary>
    /// Drops everything the linked app told us. Subscribers end the transmissions they started for the link, so a lost
    /// connection cannot leave the microphone keyed.
    /// </summary>
    internal void Disconnected()
    {
        var wasConnected = IsConnected;
        IsConnected = false;
        ProcessId = null;
        Pose = null;
        _slots = [];
        if (ClearVoiceOn)
        {
            ClearVoiceOn = false;
            ClearVoiceChanged?.Invoke(this, false);
        }

        if (InWorld)
        {
            InWorld = false;
            InWorldChanged?.Invoke(this, false);
        }

        if (!wasConnected) return;
        logger.LogInformation("OpenFreq Link lost");
        SlotsChanged?.Invoke(this, _slots);
        if (VoiceServer is { Connect: true })
        {
            VoiceServer = VoiceServer with { Connect = false };
            VoiceServerChanged?.Invoke(this, VoiceServer);
        }

        ConnectionChanged?.Invoke(this, false);
    }

    private async Task SendAsync(string text)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open }) return;
        await _sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            logger.LogDebug("OpenFreq Link: send failed: {Message}", ex.Message);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task CloseAsync(ClientWebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch
        {
            // don't care
        }
    }

    public void Dispose()
    {
        Stop();
        _sendLock.Dispose();
    }
}
