using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Concentus.Enums;
using Concentus.Structs;
using Microsoft.Extensions.Logging;
using OpenFreq.Common.Rtp;
using OpenFreqAudio;

namespace OpenFreq.Common;

/// <summary>
/// RTP audio sender with proper sequencing and timestamps.
/// Wraps audio and metadata in RTP packets for reliable transmission.
/// </summary>
public class RtpAudioSender : IDisposable
{
    private readonly ILogger<RtpAudioSender> _logger;

    private readonly UdpClient _udpClient;
    private readonly bool _ownsUdpClient;
    public UdpClient UdpClient => _udpClient;
    private readonly IPEndPoint _serverEndpoint;

#pragma warning disable CS0618 // Do not use the factory - it does not work with Linux
    // VOIP mode enables SILK codec and in-band FEC (LBRR).
    private readonly OpusEncoder _opusEncoder = new OpusEncoder(
            AudioFormat.SampleRate,
            1,
            OpusApplication.OPUS_APPLICATION_VOIP
        );
#pragma warning restore CS0618 // Type or member is obsolete

    // RTP state
    private volatile uint _timestamp = 0;
    private volatile List<FrequencyTransmission> _frequencies = [];
    private readonly uint _ssrc;
    private readonly string _clientId;
    private const byte PAYLOAD_TYPE_OPUS = 96;

    // Sending Queue - now holds raw PCM data, encoding happens in the send thread
    private readonly SyncRope<short> _sendQueue = new();

    private readonly Thread? _sendThread;
    private readonly Timer? _heartbeatTimer;

    // Statistics
    private int _packetsSent = 0;
    private readonly long _startTimeTicks = Stopwatch.GetTimestamp();

    /// <summary>
    /// Create RTP audio sender
    /// </summary>
    public RtpAudioSender(ILogger<RtpAudioSender> logger, string serverHost, int serverPort, string clid)
        : this(logger, new UdpClient(), true, new IPEndPoint(IPAddress.Parse(serverHost), serverPort), clid)
    {
        SendKeepalive();
        _heartbeatTimer = new Timer(_ => SendKeepalive(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// A second, independent audio stream of the same client. It sends from the socket of
    /// <paramref name="main"/>, because the server knows a client by its one endpoint. Dispose it first.
    /// </summary>
    public RtpAudioSender(ILogger<RtpAudioSender> logger, RtpAudioSender main)
        : this(logger, main._udpClient, false, main._serverEndpoint, main._clientId)
    {
    }

    private RtpAudioSender(ILogger<RtpAudioSender> logger, UdpClient udpClient, bool ownsUdpClient,
        IPEndPoint serverEndpoint, string clid)
    {
        _logger = logger;
        _serverEndpoint = serverEndpoint;
        _udpClient = udpClient;
        _ownsUdpClient = ownsUdpClient;

        // Generate unique SSRC (synchronization source identifier)
        _ssrc = (uint)Random.Shared.Next();
        _clientId = clid;

        _opusEncoder.Bitrate = 24000;
        _opusEncoder.Complexity = 8;
        _opusEncoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        _opusEncoder.UseInbandFEC = true;
        _opusEncoder.PacketLossPercent = 15;

        _sendThread = new Thread(SendThreadProc);
        _sendThread.Start();

        _logger.LogInformation("Initialized");
        _logger.LogInformation("  Server: {Server}", serverEndpoint);
        _logger.LogInformation("  SSRC: 0x{Ssrc:X8}", _ssrc);
    }

    /// <summary>
    /// Call on the start of a new transmission to clear any stale samples
    /// and to ensure packet timestamps reflect the gap.
    /// </summary>
    private void SendKeepalive()
    {
        var metadata = new AudioPacketMetadata { ClientId = _clientId, Frequencies = [] };
        var metadataBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(metadata, OpenFreqJsonContext.Default.AudioPacketMetadata));
        var packet = new RtpPacket
        {
            Version = 2,
            PayloadType = PAYLOAD_TYPE_OPUS,
            SequenceNumber = 0,
            Timestamp = 0,
            Ssrc = _ssrc,
            ExtensionProfile = RtpPacket.OpenFreqProfile,
            ExtensionData = metadataBytes,
            Payload = []
        };
        _udpClient.Send(packet.ToBytes(), _serverEndpoint);
    }

    public void MarkTransmitStartTime()
    {
        _sendQueue.Clear();
        var now = Stopwatch.GetTimestamp();
        var dt = now - _startTimeTicks;
        // Loses some precision for large dt - if timestamps are wonky,
        // consider (double)((decimal)dt / Stopwatch.Frequency)
        double dtSeconds = (double)dt / Stopwatch.Frequency;
        double dtSamples = dtSeconds * AudioFormat.SampleRate;
        _timestamp = (uint)(dtSamples % uint.MaxValue);
    }

    /// <summary>
    /// Send audio packet with metadata
    /// </summary>
    /// <param name="audioData">Raw PCM audio data (16-bit, mono, 48kHz)</param>
    /// <param name="frequencyTransmissions">List of FrequencyTransmissions</param>
    ///
    public void SendAudio(Memory<short> audioData, List<FrequencyTransmission> frequencyTransmissions)
    {
        _frequencies = frequencyTransmissions;
        _sendQueue.Fill(audioData);
    }

    private void SendThreadProc()
    {
        ushort sequence = 0;
        var drainbuf = new short[AudioFormat.OpusSamplesPerFrame];
        var encoded = new byte[AudioFormat.OpusSamplesPerFrame * 2];
        var encspan = new Memory<byte>();

        while (true)
        {
            var dspan = new Memory<short>(drainbuf);
            if (!_sendQueue.DrainExactly(dspan.Span)) return;

            // Encode audio (happens here, not in audio callback)
            encspan = new Memory<byte>(encoded);
            var opusBytes = _opusEncoder.Encode(dspan.Span, dspan.Length, encspan.Span, encspan.Length);
            if (opusBytes <= 0)
            {
                throw new Exception("Opus encode failed");
            }
            encspan = encspan[..opusBytes];

            // Build metadata
            var metadata = new AudioPacketMetadata
            {
                ClientId = _clientId,
                Frequencies = _frequencies,
            };

            var metadataJson = JsonSerializer.Serialize(metadata, OpenFreqJsonContext.Default.AudioPacketMetadata);
            var metadataBytes = Encoding.UTF8.GetBytes(metadataJson);

            // Build RTP packet — metadata in header extension, payload is pure audio
            var rtpPacket = new RtpPacket
            {
                Version = 2,
                PayloadType = PAYLOAD_TYPE_OPUS,
                SequenceNumber = sequence,
                Timestamp = _timestamp,
                Ssrc = _ssrc,
                ExtensionProfile = RtpPacket.OpenFreqProfile,
                ExtensionData = metadataBytes,
                Payload = encspan.ToArray()
            };

            // Send the packet
            var rtpBytes = rtpPacket.ToBytes();
            try
            {
                _udpClient.Send(rtpBytes, rtpBytes.Length, _serverEndpoint);
                _packetsSent++;
            }
            catch (SocketException ex)
            {
                // Transient network loss (e.g. 10051 network unreachable, 10054 reset).
                // Drop this packet and keep the send thread alive.
                _logger.LogWarning("Dropped RTP packet, transient socket error {Error}: {Message}",
                    ex.SocketErrorCode, ex.Message);
            }
            catch (ObjectDisposedException)
            {
                // Socket closed during shutdown — exit cleanly.
                return;
            }
            _timestamp += AudioFormat.OpusSamplesPerFrame;
            sequence++;
        }
    }

    /// <summary>
    /// Get sender statistics
    /// </summary>
    public (int packetsSent, TimeSpan uptime, double packetsPerSecond) GetStatistics()
    {
        var uptime = Stopwatch.GetElapsedTime(_startTimeTicks);
        var pps = uptime.TotalSeconds > 0 ? _packetsSent / uptime.TotalSeconds : 0;
        return (_packetsSent, uptime, pps);
    }

    public void Dispose()
    {
        _heartbeatTimer?.Dispose();
        _sendQueue.ClearAndClose(); // Sentinel kills the thread
        _sendThread?.Join();
        if (_ownsUdpClient) _udpClient.Dispose();
        _opusEncoder?.Dispose();

        var stats = GetStatistics();
        _logger.LogInformation(
            "Disposed. Sent {PacketsSent} packets over {UptimeSeconds:F1}s ({PacketsPerSecond:F1} pps)",
            stats.packetsSent, stats.uptime.TotalSeconds, stats.packetsPerSecond);
    }
}
