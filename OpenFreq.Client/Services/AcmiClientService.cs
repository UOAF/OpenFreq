using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenFreq.Common;
using OpenFreqClient.Models;

namespace OpenFreq.Services.Acmi;

/// <summary>
/// ACMI client service that tracks aircraft position data
/// </summary>
public class AcmiClientService : IAcmiClientService
{
    private const int DefaultPort = 42674;

    private readonly ILogger<AcmiClientService> _logger;
    private readonly ConcurrentDictionary<string, AcmiAircraft> _trackedAircraft = new();

    // Connect and disconnect calls come from more than one thread.
    // Each call replaces _cts and _receiveTask in one step under this lock.
    private readonly Lock _loopLock = new();

    // Cancels the connection loop in _receiveTask. Null after a disconnect.
    private CancellationTokenSource? _cts;

    // The last connection loop or disconnect. The next one waits for it to end, so only one loop runs at a time.
    private Task? _receiveTask;

    // Internal so that tests can use a short delay.
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    private DateTime _referenceTime = DateTime.UnixEpoch;
    private double _relativeTime;

    // _referenceTime keeps its value from an earlier connection, so this tells whether the current one sent it.
    private bool _hasReferenceTime;

    // In-game time of day in ticks, or -1 when unknown. Written by the receive task and read without a lock,
    // because OpenFreqService can read it while holding its signalling lock.
    private long _gameTimeOfDayTicks = -1;

    private readonly Lock _statusLock = new();
    private AcmiConnectionStatus _status = AcmiConnectionStatus.Disconnected;

    /// <summary>Fired when connection status changes</summary>
    public event EventHandler<AcmiConnectionEventArgs>? ConnectionStatusChanged;

    /// <summary>Fired when connection is established</summary>
    public event EventHandler<AcmiConnectionEventArgs>? Connected;

    /// <summary>Fired when connection is lost</summary>
    public event EventHandler<AcmiConnectionEventArgs>? ConnectionLost;

    /// <summary>Fired when a new aircraft is discovered</summary>
    public event EventHandler<AcmiAircraftDiscoveredEventArgs>? AircraftDiscovered;

    /// <summary>Removes an aircraft from tracking</summary>
    public void RemoveTrackingForAircraft(string? objectId)
    {
        if (string.IsNullOrEmpty(objectId))
            return;

        if (!_trackedAircraft.TryRemove(objectId, out var aircraft)) return;
        _logger.LogInformation("Removed tracking for aircraft: {ObjectId} ({CallSign})",
            objectId, aircraft.CallSign);
    }

    /// <summary>Current connection status</summary>
    public AcmiConnectionStatus Status
    {
        get
        {
            lock (_statusLock)
            {
                return _status;
            }
        }
        private set
        {
            lock (_statusLock)
            {
                if (_status != value)
                {
                    var oldStatus = _status;
                    _status = value;
                    _logger.LogInformation("ACMI status: {OldStatus} -> {NewStatus}", oldStatus, value);
                }
            }
        }
    }

    public AcmiClientService(ILogger<AcmiClientService> logger)
    {
        _logger = logger;
    }

    /// <summary>Connects to the ACMI server. Stops the connection loop that runs, if there is one.</summary>
    public Task<bool> ConnectAsync(string connectionString, string password = "", int maxRetries = -1)
    {
        (string ipAddress, int port) ipPort;
        try
        {
            ipPort = Util.ResolveAddress(connectionString, DefaultPort);
        }
        catch (ArgumentException ex)
        {
            _logger.LogError("Could not resolve ACMI server address \"{Address}\": {Error}", connectionString, ex.Message);
            throw;
        }
        _logger.LogInformation("Resolved ACMI server address \"{Address}\" to {IpAddress}, port {Port}",
            connectionString, ipPort.ipAddress, ipPort.port);

        string handshakePassword = string.IsNullOrEmpty(password) ? "0" : password;
        var cts = new CancellationTokenSource();
        var token = cts.Token;

        lock (_loopLock)
        {
            var previousCts = _cts;
            var previousTask = _receiveTask;
            if (previousCts != null && previousTask is { IsCompleted: false })
                _logger.LogInformation("Stopping the running ACMI connection loop before connecting again");

            previousCts?.Cancel();
            _cts = cts;
            _receiveTask = Task.Run(async () =>
            {
                await StopAsync(previousTask, previousCts);
                await ConnectionLoopAsync(ipPort.ipAddress, ipPort.port, handshakePassword, maxRetries, token);
            });
        }

        return Task.FromResult(true);
    }

    /// <summary>Disconnects from the ACMI server</summary>
    public Task DisconnectAsync()
    {
        lock (_loopLock)
        {
            var previousCts = _cts;
            var previousTask = _receiveTask;
            previousCts?.Cancel();
            _cts = null;
            // Run outside the lock, because the status change raises events.
            _receiveTask = Task.Run(async () =>
            {
                await StopAsync(previousTask, previousCts);
                ResetGameTime();
                Status = AcmiConnectionStatus.Disconnected;
                RaiseConnectionStatusChanged(AcmiConnectionStatus.Disconnected, "Disconnected");
            });
            return _receiveTask;
        }
    }

    /// <summary>
    /// Waits for a cancelled loop or a disconnect to end, then disposes the loop's token source.
    /// </summary>
    private async Task StopAsync(Task? task, CancellationTokenSource? cts)
    {
        if (task != null)
        {
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (task.Exception != null)
                _logger.LogError(task.Exception, "ACMI connection loop failed");
        }

        cts?.Dispose();
    }



    /// <summary>Gets an aircraft by its object ID</summary>
    public AcmiAircraft? GetAircraft(string objectId) =>
        _trackedAircraft.GetValueOrDefault(objectId);

    /// <summary>Gets all aircraft currently tracked</summary>
    public IEnumerable<AcmiAircraft> GetAllAircraft() => _trackedAircraft.Values.ToList();

    public int? GameTimeSeconds =>
        Volatile.Read(ref _gameTimeOfDayTicks) is >= 0 and var ticks ? (int)(ticks / TimeSpan.TicksPerSecond) : null;

    // Each connection must send its own ReferenceTime before its frame times give a game time.
    private void ResetGameTime()
    {
        _hasReferenceTime = false;
        Volatile.Write(ref _gameTimeOfDayTicks, -1);
    }

    public void AddTrackingForAircraft(string? objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return;
        _trackedAircraft.TryAdd(objectId, new AcmiAircraft { ObjectId = objectId });
    }

    private async Task ConnectionLoopAsync(string ipAddress, int port, string password, int maxRetries,
        CancellationToken cancellationToken)
    {
        int retryCount = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Status = AcmiConnectionStatus.Connecting;
                RaiseConnectionStatusChanged(AcmiConnectionStatus.Connecting,
                    $"Connecting (attempt {retryCount + 1})");

                _logger.LogInformation("Connecting to {Address}:{Port}", ipAddress, port);

                using var client = new TcpClient();
                await client.ConnectAsync(ipAddress, port, cancellationToken);
                var stream = client.GetStream();
                // A new reader for each connection, so no bytes from an earlier connection come before the handshake.
                var reader = new AcmiLineReader(stream, _logger);

                if (!await PerformHandshakeAsync(stream, reader, password, cancellationToken))
                {
                    _logger.LogError("Handshake failed");
                    Status = AcmiConnectionStatus.Failed;
                    RaiseConnectionStatusChanged(AcmiConnectionStatus.Failed, "Handshake failed");
                    await Task.Delay(RetryDelay, cancellationToken);
                    retryCount++;
                    continue;
                }

                _logger.LogInformation("ACMI handshake successful");
                Status = AcmiConnectionStatus.Connected;
                RaiseConnectionStatusChanged(AcmiConnectionStatus.Connected, "Connected");
                RaiseConnected("Connected to ACMI server");

                retryCount = 0;

                await ProcessDataStreamAsync(reader, cancellationToken);

                Status = AcmiConnectionStatus.Disconnected;
                RaiseConnectionLost("Connection lost");
                RaiseConnectionStatusChanged(AcmiConnectionStatus.Disconnected, "Connection lost");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Connection error");
                Status = AcmiConnectionStatus.Failed;
                RaiseConnectionStatusChanged(AcmiConnectionStatus.Failed, $"Error: {ex.Message}");

                retryCount++;
                if (maxRetries > 0 && retryCount >= maxRetries)
                {
                    _logger.LogError("Max retries ({Max}) reached", maxRetries);
                    break;
                }

                try
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                ResetGameTime();
            }
        }
    }

    private async Task<bool> PerformHandshakeAsync(NetworkStream stream, AcmiLineReader reader, string password,
        CancellationToken cancellationToken)
    {
        try
        {
            string handshakeMsg = $"XtraLib.Stream.0\nTacview.RealTimeTelemetry.0\nOpenFreq\n{password}\0";
            byte[] handshakeBytes = Encoding.UTF8.GetBytes(handshakeMsg);

            _logger.LogDebug("Sending handshake: {Length} bytes", handshakeBytes.Length);
            _logger.LogDebug("Handshake content: {Content}",
                handshakeMsg.Replace("\0", "\\0").Replace("\n", "\\n"));

            await stream.WriteAsync(handshakeBytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);

            _logger.LogDebug("Waiting for handshake response...");
            var response = await reader.ReadUntilAsync('\0', cancellationToken);

            if (response == null)
            {
                _logger.LogError("No handshake response received");
                return false;
            }

            _logger.LogDebug("Received handshake response: {Length} bytes", response.Length);
            _logger.LogDebug("Response content: {Content}",
                response.Replace("\0", "\\0").Replace("\n", "\\n"));

            if (response.StartsWith("XtraLib.Stream.0\nTacview.RealTimeTelemetry.0\n"))
            {
                _logger.LogInformation("Handshake accepted");
                return true;
            }

            _logger.LogError("Invalid handshake response. Expected to start with 'XtraLib.Stream.0\\nTacview.RealTimeTelemetry.0\\n'");
            _logger.LogError("Actual response: {Response}",
                response.Length > 100 ? response.Substring(0, 100) + "..." : response);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handshake error");
            return false;
        }
    }

    private async Task ProcessDataStreamAsync(AcmiLineReader reader, CancellationToken cancellationToken)
    {
        int lineCount = 0;
        int validLines = 0;
        int invalidLines = 0;
        int lastLogLine = 0;

        try
        {
            _logger.LogDebug("Starting ACMI data stream processing");

            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadUntilAsync('\n', cancellationToken);
                if (line == null)
                {
                    _logger.LogWarning("Connection closed by server (received null line)");
                    break;
                }

                lineCount++;
                bool wasValid = ProcessLine(line);

                if (wasValid)
                    validLines++;
                else
                    invalidLines++;

                // Log every 1000 lines or if we've accumulated 10+ invalid lines since last log
                if (lineCount % 1000 == 0 || (invalidLines - lastLogLine >= 10 && invalidLines % 10 == 0))
                {
                    _logger.LogDebug("Processed {Count} lines ({Valid} valid, {Invalid} invalid), {Aircraft} aircraft, buffer: {BufferSize} bytes",
                        lineCount, validLines, invalidLines, _trackedAircraft.Count, reader.BufferedBytes);
                    lastLogLine = invalidLines;
                }
            }

            if (invalidLines > 0)
            {
                _logger.LogInformation(
                    "Stream ended: {Total} lines processed, {Invalid} invalid lines skipped ({Percent:F1}% error rate)",
                    lineCount, invalidLines, (invalidLines * 100.0 / lineCount));
            }
            else
            {
                _logger.LogInformation("Stream ended: {Total} lines processed, all valid", lineCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Data stream cancelled (clean disconnect)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Data stream error");
            throw;
        }
    }

    internal bool ProcessLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return false;

        // Skip file headers
        if (line.StartsWith("FileType") || line.StartsWith("FileVersion"))
            return true;  // Valid but ignored

        // Time update
        if (line[0] == '#')
        {
            if (double.TryParse(line.AsSpan(1), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double time))
            {
                _relativeTime = time;
                if (_hasReferenceTime)
                    Volatile.Write(ref _gameTimeOfDayTicks, _referenceTime.AddSeconds(time).TimeOfDay.Ticks);
                return true;
            }
            return false;
        }

        // Object removal
        if (line[0] == '-')
        {
            string removeId = line.Substring(1).Trim();
            if (IsValidObjectId(removeId))
            {
                _trackedAircraft.TryRemove(removeId, out _);
                return true;
            }
            _logger.LogWarning("Invalid removal ID: {Id}", removeId);
            return false;
        }

        // Object update - must have comma
        var span = line.AsSpan();
        int firstComma = span.IndexOf(',');
        if (firstComma < 0)
        {
            // No comma found - completely malformed line
            _logger.LogDebug("Malformed line (no comma): {Line}",
                line.Length > 80 ? line.Substring(0, 80) + "..." : line);
            return false;
        }

        // Extract object ID (everything before first comma)
        var objectIdSpan = span.Slice(0, firstComma);

        // Check for empty or whitespace-only object ID
        if (objectIdSpan.IsWhiteSpace() || objectIdSpan.Length == 0)
        {
            _logger.LogWarning("Empty object ID in line: {Line}",
                line.Length > 80 ? line.Substring(0, 80) + "..." : line);
            return false;
        }

        var objectId = objectIdSpan.ToString().Trim();

        // Check if "object ID" looks like a property instead (missing object ID)
        // Properties have format: PropertyName=Value
        if (objectId.Contains('='))
        {
            _logger.LogWarning("Line appears to be missing object ID (starts with property): {Line}",
                line.Length > 80 ? line.Substring(0, 80) + "..." : line);
            return false;
        }

        // Check if "object ID" looks like transform data (contains pipes)
        if (objectId.Contains('|'))
        {
            _logger.LogWarning("Line appears to be corrupted (object ID contains pipes): {Line}",
                line.Length > 80 ? line.Substring(0, 80) + "..." : line);
            return false;
        }

        // Validate object ID format (decimal or hexadecimal)
        if (!IsValidObjectId(objectId))
        {
            _logger.LogWarning("Invalid object ID format '{ObjectId}': {Line}",
                objectId, line.Length > 80 ? line.Substring(0, 80) + "..." : line);
            return false;
        }

        // Global properties (objectId = 0)
        if (objectId == "0")
        {
            ParseGlobalProperties(span.Slice(firstComma + 1));
            return true;
        }

        // Update or create aircraft
        var isNewAircraft = false;
        AcmiAircraft? aircraftData;

        if (_trackedAircraft.ContainsKey(objectId))
        {
            _trackedAircraft.TryGetValue(objectId, out aircraftData);

            // this should never happen but let's be sure
            if (aircraftData == null)
            {
                aircraftData = new AcmiAircraft { ObjectId = objectId };
                _trackedAircraft[objectId] = aircraftData;
                isNewAircraft = true;
            }
        }
        else
        {
            // New aircraft discovered
            aircraftData = new AcmiAircraft { ObjectId = objectId };
            _trackedAircraft[objectId] = aircraftData;
            isNewAircraft = true;
        }

        ParseAircraftProperties(aircraftData, span.Slice(firstComma + 1));

        // Fire discovery event for new aircraft
        if (isNewAircraft && !string.IsNullOrEmpty(aircraftData.CallSign))
        {
            RaiseAircraftDiscovered(aircraftData);
        }

        return true;
    }

    private static bool IsValidObjectId(string objectId)
    {
        if (string.IsNullOrEmpty(objectId))
            return false;

        // Object ID can be decimal (9341) or hexadecimal (ff000079b4)
        // Valid characters: 0-9, a-f, A-F
        foreach (char c in objectId)
        {
            if (!char.IsDigit(c) &&
                !((c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }

        return true;
    }

    private void ParseGlobalProperties(ReadOnlySpan<char> properties)
    {
        // Only care about ReferenceTime
        int refTimeStart = properties.IndexOf("ReferenceTime=".AsSpan());
        if (refTimeStart >= 0)
        {
            refTimeStart += 14; // Length of "ReferenceTime="
            int refTimeEnd = properties.Slice(refTimeStart).IndexOf(',');
            var refTimeSpan = refTimeEnd < 0
                ? properties.Slice(refTimeStart)
                : properties.Slice(refTimeStart, refTimeEnd);

            if (DateTime.TryParseExact(refTimeSpan, "yyyy-M-dTHH:mm:ssZ",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var refTime))
            {
                _referenceTime = refTime.ToUniversalTime();
                _hasReferenceTime = true;
            }
        }
    }

    private void ParseAircraftProperties(AcmiAircraft aircraft, ReadOnlySpan<char> properties)
    {
        aircraft.LastUpdate = _referenceTime.AddSeconds(_relativeTime);

        // Parse only essential properties
        int pos = 0;
        while (pos < properties.Length)
        {
            int nextComma = properties.Slice(pos).IndexOf(',');
            int propEnd = nextComma < 0 ? properties.Length : pos + nextComma;
            var prop = properties.Slice(pos, propEnd - pos);

            int equals = prop.IndexOf('=');
            if (equals > 0)
            {
                var key = prop.Slice(0, equals);
                var value = prop.Slice(equals + 1);

                // Only parse essential fields
                if (key.SequenceEqual("T".AsSpan()))
                {
                    ParseTransform(aircraft.Transform, value);
                }
                else if (key.SequenceEqual("Name".AsSpan()))
                {
                    aircraft.Name = value.ToString().Replace('+', ' ');
                }
                else if (key.SequenceEqual("Pilot".AsSpan()))
                {
                    aircraft.Pilot = value.ToString();
                }
                else if (key.SequenceEqual("CallSign".AsSpan()))
                {
                    aircraft.CallSign = value.ToString();
                }
                else if (key.SequenceEqual("Type".AsSpan()))
                {
                    aircraft.Type = value.ToString();
                }
                else if (key.SequenceEqual("Coalition".AsSpan()))
                {
                    aircraft.Coalition = value.ToString();
                }
                else if (key.SequenceEqual("Mach".AsSpan()))
                {
                    if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mach))
                        aircraft.Mach = mach;
                }
                // Skip all other properties (IAS, CAS, AOA, Health, etc.)
            }

            pos = propEnd + 1;
        }
    }

    private void ParseTransform(AircraftTransform transform, ReadOnlySpan<char> tValue)
    {
        int pipeCount = 0;
        foreach (var t in tValue)
        {
            if (t == '|')
                pipeCount++;
        }

        try
        {
            Span<Range> ranges = stackalloc Range[10];
            int partCount = tValue.Split(ranges, '|');

            switch (pipeCount)
            {
                case 4: // Simple flat: lon|lat|alt|u|v
                    if (partCount >= 5)
                    {
                        if (TryParseIfPresent(tValue[ranges[0]], out var lon)) transform.Longitude = lon;
                        if (TryParseIfPresent(tValue[ranges[1]], out var lat)) transform.Latitude = lat;
                        if (TryParseIfPresent(tValue[ranges[2]], out var alt)) transform.Altitude = alt;
                        if (TryParseIfPresent(tValue[ranges[3]], out var u)) transform.U = u;
                        if (TryParseIfPresent(tValue[ranges[4]], out var v)) transform.V = v;
                    }
                    break;

                case 5: // Spherical (or flat with extra pipe)
                    if (partCount >= 5)
                    {
                        if (TryParseIfPresent(tValue[ranges[0]], out var lon)) transform.Longitude = lon;
                        if (TryParseIfPresent(tValue[ranges[1]], out var lat)) transform.Latitude = lat;
                        if (TryParseIfPresent(tValue[ranges[2]], out var alt)) transform.Altitude = alt;
                        if (TryParseIfPresent(tValue[ranges[3]], out var u)) transform.U = u;
                        if (TryParseIfPresent(tValue[ranges[4]], out var v)) transform.V = v;
                    }
                    break;

                case 8: // Complex: lon|lat|alt|roll|pitch|yaw|u|v|heading
                    if (partCount >= 9)
                    {
                        if (TryParseIfPresent(tValue[ranges[0]], out var lon)) transform.Longitude = lon;
                        if (TryParseIfPresent(tValue[ranges[1]], out var lat)) transform.Latitude = lat;
                        if (TryParseIfPresent(tValue[ranges[2]], out var alt)) transform.Altitude = alt;
                        if (TryParseIfPresent(tValue[ranges[3]], out var roll)) transform.Roll = roll;
                        if (TryParseIfPresent(tValue[ranges[4]], out var pitch)) transform.Pitch = pitch;
                        if (TryParseIfPresent(tValue[ranges[5]], out var yaw)) transform.Yaw = yaw;
                        if (TryParseIfPresent(tValue[ranges[6]], out var u)) transform.U = u;
                        if (TryParseIfPresent(tValue[ranges[7]], out var v)) transform.V = v;
                        if (TryParseIfPresent(tValue[ranges[8]], out var heading)) transform.Heading = heading;
                    }
                    break;
            }

        }
        catch
        {
            // Ignore parse errors
        }
    }

    /// <summary>
    /// Attempts to parse a double value only if the span is non-empty.
    /// This preserves previous values when the compressed stream omits unchanged data.
    /// </summary>
    /// <returns>True if a value was present and successfully parsed</returns>
    private static bool TryParseIfPresent(ReadOnlySpan<char> span, out double result)
    {
        // Skip empty fields - compressed stream only sends changed values
        if (!span.IsEmpty && !span.IsWhiteSpace())
            return double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        result = 0;
        return false;

    }

    /// <summary>Reads separator-terminated strings from the stream of one connection</summary>
    private sealed class AcmiLineReader(NetworkStream stream, ILogger logger)
    {
        private readonly List<byte> _buffer = new();

        public int BufferedBytes => _buffer.Count;

        public async Task<string?> ReadUntilAsync(char separator, CancellationToken cancellationToken)
        {
            byte separatorByte = (byte)separator;
            byte[] readBuffer = new byte[4096];

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    // First, check if we already have a complete line in our buffer
                    int separatorIndex = _buffer.IndexOf(separatorByte);

                    if (separatorIndex >= 0)
                    {
                        // We have a complete line!
                        byte[] lineBytes = _buffer.GetRange(0, separatorIndex).ToArray();

                        // Remove the line and separator from buffer
                        _buffer.RemoveRange(0, separatorIndex + 1);

                        // Convert to string
                        string line = Encoding.UTF8.GetString(lineBytes);

                        // For regular lines (\n separator), trim whitespace
                        // For handshake (\0 separator), don't trim
                        if (separator == '\n')
                        {
                            line = line.Replace("\r", "").Trim();

                            // Skip empty lines
                            if (string.IsNullOrEmpty(line))
                                continue; // Check buffer again for next line
                        }

                        return line;
                    }

                    // No complete line in buffer, read more data
                    int bytesRead = await stream.ReadAsync(readBuffer, 0, readBuffer.Length, cancellationToken);

                    if (bytesRead == 0)
                    {
                        // Connection closed
                        return null;
                    }

                    // Add new data to the buffer
                    for (int i = 0; i < bytesRead; i++)
                    {
                        _buffer.Add(readBuffer[i]);
                    }

                    // Loop back to check if we now have a complete line
                }

                return null;
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "I/O error while reading stream");
                return null;
            }
        }
    }

    private void RaiseConnectionStatusChanged(AcmiConnectionStatus status, string message)
    {
        ConnectionStatusChanged?.Invoke(this, new AcmiConnectionEventArgs
        {
            Status = status,
            Message = message,
            Timestamp = DateTime.UtcNow
        });
    }

    private void RaiseConnected(string message)
    {
        Connected?.Invoke(this, new AcmiConnectionEventArgs
        {
            Status = AcmiConnectionStatus.Connected,
            Message = message,
            Timestamp = DateTime.UtcNow
        });
    }

    private void RaiseConnectionLost(string message)
    {
        Status = AcmiConnectionStatus.Disconnected;
        ConnectionLost?.Invoke(this, new AcmiConnectionEventArgs
        {
            Status = AcmiConnectionStatus.Disconnected,
            Message = message,
            Timestamp = DateTime.UtcNow
        });
    }

    private void RaiseAircraftDiscovered(AcmiAircraft aircraft)
    {
        AircraftDiscovered?.Invoke(this, new AcmiAircraftDiscoveredEventArgs
        {
            Aircraft = aircraft,
            Timestamp = DateTime.UtcNow
        });

        _logger.LogDebug("New aircraft discovered: {ObjectId} - {CallSign} ({Name})",
            aircraft.ObjectId, aircraft.CallSign ?? "Unknown", aircraft.Name ?? "Unknown");
    }

    public void Dispose()
    {
        DisconnectAsync().Wait(500);
        Status = AcmiConnectionStatus.Disconnected;
        GC.SuppressFinalize(this);
    }

    public void Start()
    {
        // not used, we connect explicitly
    }

    public void Stop()
    {
        DisconnectAsync().Wait(500);
        Status = AcmiConnectionStatus.Disconnected;
    }
}

/// <summary>
/// Event args for when a new aircraft is discovered
/// </summary>
public class AcmiAircraftDiscoveredEventArgs : EventArgs
{
    public required AcmiAircraft Aircraft { get; init; }
    public DateTime Timestamp { get; init; }
}
