using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenFreq.Services.Acmi;
using OpenFreqClient.Models;

namespace OpenFreq.Client.Tests;

/// <summary>
/// Tests for the game time <see cref="AcmiClientService"/> reads from a Tacview stream,
/// and for how it connects and reconnects to a Tacview real-time server.
/// </summary>
public class AcmiClientServiceTests
{
    private const string ServerHandshake = "XtraLib.Stream.0\nTacview.RealTimeTelemetry.0\nfake\n0\0";

    [Fact]
    public void FrameTime_BeforeReferenceTime_GivesNoGameTime()
    {
        using var acmi = new AcmiClientService(NullLogger<AcmiClientService>.Instance);

        acmi.ProcessLine("#12.5");

        Assert.Null(acmi.GameTimeSeconds);
    }

    [Fact]
    public void FrameTime_AfterReferenceTime_GivesTimeOfDay()
    {
        using var acmi = new AcmiClientService(NullLogger<AcmiClientService>.Instance);

        acmi.ProcessLine("0,ReferenceTime=2026-09-12T08:00:00Z");
        acmi.ProcessLine("#12.5");

        Assert.Equal(8 * 3600 + 12, acmi.GameTimeSeconds);
    }

    [Fact]
    public void FrameTime_PastMidnight_WrapsToTheNextDay()
    {
        using var acmi = new AcmiClientService(NullLogger<AcmiClientService>.Instance);

        acmi.ProcessLine("0,ReferenceTime=2026-09-12T23:59:50Z");
        acmi.ProcessLine("#15");

        Assert.Equal(5, acmi.GameTimeSeconds);
    }

    [Fact]
    public async Task ConnectAsync_WhileRetrying_StopsTheOldLoop()
    {
        // The first connection gets no handshake reply, so its loop goes to Failed and waits before it retries.
        using var server = new FakeAcmiServer(async (number, stream, ct) =>
        {
            if (number == 1)
                return;
            await SendAsync(stream, ServerHandshake + "FileType=text/acmi/tacview\nFileVersion=2.1\n", ct);
            await WaitForCloseAsync(stream, ct);
        });
        using var acmi = new AcmiClientService(NullLogger<AcmiClientService>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(300),
        };

        await acmi.ConnectAsync(server.Address);
        await WaitUntilAsync(() => acmi.Status == AcmiConnectionStatus.Failed);
        await acmi.ConnectAsync(server.Address);
        await WaitUntilAsync(() => acmi.Status == AcmiConnectionStatus.Connected);

        // If the old loop still ran, it would connect again after its retry delay.
        await Task.Delay(acmi.RetryDelay * 3);

        Assert.Equal(2, server.Connections);
        Assert.Equal(AcmiConnectionStatus.Connected, acmi.Status);
    }

    [Fact]
    public async Task Reconnect_AfterPartialLine_HandshakeSucceeds()
    {
        using var server = new FakeAcmiServer(async (number, stream, ct) =>
        {
            await SendAsync(stream, ServerHandshake, ct);
            if (number == 1)
            {
                // The first connection ends in the middle of a line.
                await SendAsync(stream, "#1\n1,T=19.1|42.2|10", ct);
                return;
            }
            await SendAsync(stream, "#2\n2,T=19.1|42.2|1000,Name=F-16C\n", ct);
            await WaitForCloseAsync(stream, ct);
        });
        using var acmi = new AcmiClientService(NullLogger<AcmiClientService>.Instance);
        var statuses = new ConcurrentQueue<AcmiConnectionStatus>();
        acmi.ConnectionStatusChanged += (_, e) => statuses.Enqueue(e.Status);

        await acmi.ConnectAsync(server.Address);
        await WaitUntilAsync(() => acmi.GetAircraft("2") != null);

        Assert.DoesNotContain(AcmiConnectionStatus.Failed, statuses);
        Assert.Equal(2, server.Connections);
    }

    private static Task SendAsync(NetworkStream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

    // Keeps the connection open until the client closes it or the server stops.
    private static async Task WaitForCloseAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[256];
        while (await stream.ReadAsync(buffer, ct) > 0)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition did not become true in time");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// A Tacview real-time server on localhost.
    /// It reads each client handshake, then gives the connection and its 1-based number to a callback.
    /// The server closes the connection when the callback returns.
    /// </summary>
    private sealed class FakeAcmiServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, NetworkStream, CancellationToken, Task> _serve;
        private int _connections;

        public FakeAcmiServer(Func<int, NetworkStream, CancellationToken, Task> serve)
        {
            _serve = serve;
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    int number = Interlocked.Increment(ref _connections);
                    _ = ServeAsync(client, number);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The server stopped.
            }
        }

        private async Task ServeAsync(TcpClient client, int number)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    await ReadClientHandshakeAsync(stream, _cts.Token);
                    await _serve(number, stream, _cts.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or SocketException)
                {
                    // The client closed the connection, or the server stopped.
                }
            }
        }

        // The client handshake ends with a NUL. Read all of it, so that closing the socket sends no reset.
        private static async Task ReadClientHandshakeAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[1];
            do
            {
                if (await stream.ReadAsync(buffer, ct) == 0)
                    throw new IOException("The client closed the connection during its handshake");
            }
            while (buffer[0] != 0);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }
}
