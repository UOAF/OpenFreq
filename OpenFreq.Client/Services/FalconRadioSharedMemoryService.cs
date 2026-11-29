// ReSharper disable RedundantUsingDirective

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FalconBmsDataService.Models;
using FalconRadioService.Models;
using FalconRadioService.Parsers;
using FalconRadioService.Services;
using Microsoft.Extensions.Logging;
using OpenFreq.Client.NativeMethods;

namespace OpenFreq.Client.Services;

#if WINDOWS

public class FalconRadioSharedMemoryService : IFalconRadioSharedMemoryService
{
    private ServiceState _state = ServiceState.Stopped;

    // BMS writes RCC once per sim loop pass (once per frame in 3D), so the loop ticks at 60 Hz to see PTT changes within
    // about a frame. Only the PTT flags are read on every tick. Opening RCC and the full read, which parses strings and
    // allocates, still run every RccFullReadTickDivider ticks (10 Hz).
    private const double RccPollingFrequencyHz = 60.0;
    private const int RccFullReadTickDivider = 6;

    private PeriodicTimer? _rccTimer; // RCC (radio data), see RccPollingFrequencyHz
    private PeriodicTimer? _rcsTimer; // 1 Hz for RCS status updates
    private Task? _rccPollingTask;
    private Task? _rcsPollingTask;
    private CancellationTokenSource? _cts;

    // Retry loop that takes over the mutex once a conflicting client releases it
    private CancellationTokenSource? _conflictRetryCts;
    private Task? _conflictRetryTask;

    // RCS (Status) - we CREATE this
    private IntPtr _hRcsMemory = IntPtr.Zero;
    private IntPtr _lpRcsBaseAddress = IntPtr.Zero;

    // RCC (Control) - we READ this
    private IntPtr _hRccMemory = IntPtr.Zero;
    private IntPtr _lpRccBaseAddress = IntPtr.Zero;

    // Mutex for single instance
    private IntPtr _hMutex = IntPtr.Zero;

    // Current state data
    private string? _logbookName;
    private readonly Dictionary<RadioType, RadioChannel> _radioChannels = new();
    private ConnectionParameters? _connectionParameters;
    private int? _intercomVolume;

    private bool _initialReadDone = false;

    private readonly object _dataLock = new();
    private bool _disposed;
    private readonly ILogger<FalconRadioSharedMemoryService> _logger;

    // Events
    public event EventHandler<ServiceStateChangedEventArgs>? StateChanged;
    public event EventHandler<RadioFrequencyChangedEventArgs>? FrequencyChanged;
    public event EventHandler<RadioVolumeChangedEventArgs>? VolumeChanged;
    public event EventHandler<RadioPttChangedEventArgs>? PttChanged;
    public event EventHandler<RadioPowerChangedEventArgs>? PowerChanged;
    public event EventHandler<ConnectionParametersChangedEventArgs>? ConnectionParametersChanged;
    public event EventHandler<LogbookNameChangedEventArgs>? LogbookNameChanged;
    public event EventHandler? RadioClientConflict;
    public event EventHandler? RadioClientConflictResolved;

    public FalconRadioSharedMemoryService(ILogger<FalconRadioSharedMemoryService> logger)
    {
        _logger = logger;
    }

    // Latched so the UI can surface the conflict even if Start() ran (and fired RadioClientConflict)
    // before the view model subscribed — e.g. during startup config load.
    public bool HasConflict { get; private set; }

    public string? LogbookName
    {
        get
        {
            lock (_dataLock) return _logbookName;
        }
    }

    public RadioChannel? GetRadioChannel(RadioType radioType)
    {
        lock (_dataLock)
        {
            return _radioChannels.TryGetValue(radioType, out var channel)
                ? channel.Clone()
                : null;
        }
    }

    public ConnectionParameters? ConnectionParameters
    {
        get
        {
            lock (_dataLock) return _connectionParameters?.Clone();
        }
    }

    public int? IntercomVolume
    {
        get
        {
            lock (_dataLock) return _intercomVolume;
        }
    }

    public void SetClientStatus(ClientStatusFlags flags)
    {
        if (_lpRcsBaseAddress == IntPtr.Zero)
        {
            _logger.LogDebug("Skipping SetClientStatus - not RCS owner");
            return;
        }

        try
        {
            Marshal.WriteInt32(_lpRcsBaseAddress, (int)flags);
        }
        catch
        {
        }
    }

    public ClientStatusFlags GetClientStatus()
    {
        if (_lpRcsBaseAddress == IntPtr.Zero)
            return ClientStatusFlags.AllClear;

        try
        {
            int flags = Marshal.ReadInt32(_lpRcsBaseAddress);
            return (ClientStatusFlags)flags;
        }
        catch
        {
            return ClientStatusFlags.AllClear;
        }
    }

    public void AddClientStatus(ClientStatusFlags flags)
    {
        var current = GetClientStatus();
        var next = current | flags;
        SetClientStatus(next);
        if (next != current)
            _logger.LogInformation("RCS status: {Before} → {After}", current, next);
    }

    public void RemoveClientStatus(ClientStatusFlags flags)
    {
        var current = GetClientStatus();
        var next = current & ~flags;
        SetClientStatus(next);
        if (next != current)
            _logger.LogInformation("RCS status: {Before} → {After}", current, next);
    }

    public void Start()
    {
        if (TryAcquireOwnership())
        {
            StartPollingLoops();
            return;
        }

        // Another radio client (e.g. BMS IVC, or a second OpenFreq instance) already owns the mutex.
        // We MUST own RCS to function — never fall back to read-only. Surface the IVC-active banner and
        // keep retrying so we automatically take over the moment the other client releases the mutex.
        _logger.LogError("Another radio client already owns the radio-client mutex. Retrying until released.");
        HasConflict = true;
        RadioClientConflict?.Invoke(this, EventArgs.Empty);
        StartConflictRetryLoop();
    }

    /// <summary>
    /// Attempts to grab the single-instance mutex and create the RCS shared memory.
    /// Returns true on success (we own RCS), false if another client already owns the mutex.
    /// </summary>
    private bool TryAcquireOwnership()
    {
        ServiceStateChangedEventArgs? stateChange;
        lock (_dataLock)
        {
            if (_state != ServiceState.Stopped)
                throw new InvalidOperationException($"Service already running (state: {_state})");

            // Create mutex for single instance
            _hMutex = Win32RadioMemory.CreateMutex(
                IntPtr.Zero,
                true,
                Win32RadioMemory.RADIO_CLIENT_SEMAPHORE);

            // Check if we actually got ownership (i.e., we're the first instance)
            int error = Marshal.GetLastWin32Error();
            const int ERROR_ALREADY_EXISTS = 183;

            if (error == ERROR_ALREADY_EXISTS)
            {
                // Clean up the mutex handle we got (we don't own it)
                if (_hMutex != IntPtr.Zero)
                {
                    Win32RadioMemory.CloseHandle(_hMutex);
                    _hMutex = IntPtr.Zero;
                }

                return false;
            }

            _logger.LogInformation("Mutex acquired - RCS owner");
            // We're the first/only instance - create RCS normally
            if (!CreateRcsSharedMemory())
            {
                CleanupResources();
                throw new InvalidOperationException("Failed to create RCS shared memory");
            }

            stateChange = SetState(ServiceState.RcsCreated);
        }

        Raise(StateChanged, stateChange);
        return true;
    }

    private void StartPollingLoops()
    {
        _cts = new CancellationTokenSource();

        var rccInterval = TimeSpan.FromSeconds(1.0 / RccPollingFrequencyHz);
        _rccTimer = new PeriodicTimer(rccInterval);
        _rccPollingTask = Task.Run(() => RccPollingLoop(_cts.Token));

        var rcsInterval = TimeSpan.FromSeconds(1.0);
        _rcsTimer = new PeriodicTimer(rcsInterval);
        _rcsPollingTask = Task.Run(() => RcsUpdateLoop(_cts.Token));

        _logger.LogInformation("Started");
    }

    /// <summary>
    /// Polls for the mutex once per second while another client holds it. As soon as we acquire it,
    /// finishes startup and raises <see cref="RadioClientConflictResolved"/> so the UI clears the banner.
    /// </summary>
    private void StartConflictRetryLoop()
    {
        _conflictRetryCts = new CancellationTokenSource();
        var token = _conflictRetryCts.Token;

        _conflictRetryTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (!TryAcquireOwnership()) continue;

                    HasConflict = false;
                    StartPollingLoops();
                    _logger.LogInformation("Acquired radio-client mutex after the conflict cleared");
                    RadioClientConflictResolved?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by Stop()
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while retrying radio-client mutex acquisition");
            }
        }, token);
    }

    public void Stop()
    {
        _conflictRetryCts?.Cancel();
        _cts?.Cancel();
        _rccTimer?.Dispose();
        _rcsTimer?.Dispose();

        try
        {
            _conflictRetryTask?.Wait(TimeSpan.FromSeconds(2));
            _rccPollingTask?.Wait(TimeSpan.FromSeconds(5));
            _rcsPollingTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // dont care
        }

        _conflictRetryCts?.Dispose();
        _conflictRetryCts = null;
        HasConflict = false;

        CleanupResources();

        ChangeState(ServiceState.Stopped);

        _logger.LogInformation("Stopped");
    }

    private bool CreateRcsSharedMemory()
    {
        try
        {
            _logger.LogDebug("Creating RCS shared memory...");

            _hRcsMemory = Win32RadioMemory.CreateFileMapping(
                Win32RadioMemory.INVALID_HANDLE_VALUE,
                IntPtr.Zero,
                Win32RadioMemory.PAGE_READWRITE,
                0,
                Win32RadioMemory.RCS_SIZE,
                Win32RadioMemory.FALCON_RCS_SHARED_MEMORY);

            if (_hRcsMemory == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogError("CreateFileMapping failed. Error: {Error}", error);
                return false;
            }

            _lpRcsBaseAddress = Win32RadioMemory.MapViewOfFile(
                _hRcsMemory,
                Win32RadioMemory.FILE_MAP_ALL_ACCESS,
                0, 0,
                IntPtr.Zero);

            if (_lpRcsBaseAddress == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogError("MapViewOfFile failed. Error: {Error}", error);
                Win32RadioMemory.CloseHandle(_hRcsMemory);
                _hRcsMemory = IntPtr.Zero;
                return false;
            }

            // Initialize RCS: clear all flags
            SetClientStatus(ClientStatusFlags.AllClear);
            _logger.LogInformation("RCS shared memory created, flags cleared");

            // Set clientactive flag
            AddClientStatus(ClientStatusFlags.ClientActive);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception in CreateRcsSharedMemory");
            return false;
        }
    }

    private async Task RccPollingLoop(CancellationToken ct)
    {
        long tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _rccTimer!.WaitForNextTickAsync(ct);

                if (tick++ % RccFullReadTickDivider != 0)
                {
                    if (_lpRccBaseAddress != IntPtr.Zero)
                        ReadPtt();
                    continue;
                }

                // If not yet connected to RCC shared memory, try to open it
                if (_lpRccBaseAddress == IntPtr.Zero)
                {
                    if (!TryOpenRccSharedMemory())
                        continue;

                    // Read initial data BEFORE changing state to Connected
                    // This ensures data is available when StateChanged event fires
                    _logger.LogDebug("RCC opened, reading initial data...");
                    if (!TryReadRadioData())
                    {
                        _logger.LogError("Failed to read initial RCC data, closing and retrying");
                        CloseRccSharedMemory();
                        continue;
                    }

                    _logger.LogInformation("RCC shared memory opened, initial data read");

                    // Now that we have data, change state to Connected
                    ChangeState(ServiceState.Connected);

                    // Continue to next iteration to start regular polling
                    continue;
                }

                // Regular polling: read RCC data
                if (!TryReadRadioData())
                {
                    _logger.LogInformation("RCC shared memory read failed — BMS likely closed; will retry");

                    // If read fails, RCC might have been closed by BMS
                    // Close our handle and try to reopen on next iteration
                    CloseRccSharedMemory();

                    ChangeState(ServiceState.RcsCreated);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RCC polling error");
            }
        }
    }

    /// <summary>
    /// Reads only the PTT flags, between full reads. It updates the stored channels too, so the next full read doesn't
    /// report the same change again.
    /// </summary>
    private void ReadPtt()
    {
        List<RadioPttChangedEventArgs>? changes = null;
        lock (_dataLock)
        {
            // Until the first full read after RCC opens, the stored channels can be from an earlier BMS session.
            if (!_initialReadDone) return;

            foreach (var channel in _radioChannels.Values)
            {
                var pttDepressed = RadioControlParser.ParsePttDepressed(_lpRccBaseAddress, channel.RadioType);
                if (pttDepressed == channel.PttDepressed) continue;

                (changes ??= []).Add(new RadioPttChangedEventArgs(channel.RadioType, channel.PttDepressed, pttDepressed));
                channel.PttDepressed = pttDepressed;
            }
        }

        // Raised after releasing _dataLock, for the same reason as TryReadRadioData's events.
        if (changes == null) return;
        foreach (var args in changes)
            Raise(PttChanged, args);
    }

    private async Task RcsUpdateLoop(CancellationToken cancellationToken)
    {
        // This loop can be used for periodic RCS updates if needed
        // For now, it's a placeholder for future status management
        while (!cancellationToken.IsCancellationRequested && _rcsTimer != null)
        {
            try
            {
                await _rcsTimer.WaitForNextTickAsync(cancellationToken);

                // Could add periodic status checks here
                // e.g., verify clientactive flag is still set
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // dont care
            }
        }
    }

    private bool TryOpenRccSharedMemory()
    {
        if (_lpRccBaseAddress != IntPtr.Zero)
            return true; // Already open

        try
        {
            _hRccMemory = Win32RadioMemory.OpenFileMapping(
                Win32RadioMemory.FILE_MAP_READ,
                true,
                Win32RadioMemory.FALCON_RCC_SHARED_MEMORY);

            if (_hRccMemory == IntPtr.Zero)
                return false;

            _lpRccBaseAddress = Win32RadioMemory.MapViewOfFile(
                _hRccMemory,
                Win32RadioMemory.FILE_MAP_READ,
                0, 0,
                IntPtr.Zero);

            return _lpRccBaseAddress != IntPtr.Zero;
        }
        catch
        {
            CloseRccSharedMemory();
            return false;
        }
    }

    private void CloseRccSharedMemory()
    {
        if (_lpRccBaseAddress != IntPtr.Zero)
        {
            Win32RadioMemory.UnmapViewOfFile(_lpRccBaseAddress);
            _lpRccBaseAddress = IntPtr.Zero;
        }

        if (_hRccMemory != IntPtr.Zero)
        {
            Win32RadioMemory.CloseHandle(_hRccMemory);
            _hRccMemory = IntPtr.Zero;
        }

        // Reset read state so next RCC open is treated as a fresh session.
        // Without this, if BMS restarts with the same AttemptingToConnect=true,
        // DetectConnectionParameterChanges sees no change and fires no event.
        lock (_dataLock)
        {
            _initialReadDone = false;
            _connectionParameters = null;
            _intercomVolume = null;
            _logbookName = null;
        }
    }

    private bool TryReadRadioData()
    {
        if (_lpRccBaseAddress == IntPtr.Zero)
            return false;

        try
        {
            // Read logbook name
            var logbookName = RadioControlParser.ParseLogbookName(_lpRccBaseAddress);

            // Read connection parameters
            var connParams = RadioControlParser.ParseConnectionParameters(_lpRccBaseAddress);

            var intercomVolume = RadioControlParser.ParseIntercomVolume(_lpRccBaseAddress);

            // Read all radio channels
            var channels = new Dictionary<RadioType, RadioChannel>();
            foreach (RadioType radioType in Enum.GetValues<RadioType>())
            {
                var channel = RadioControlParser.ParseRadioChannel(_lpRccBaseAddress, radioType);
                channel.KnobVolume = BmsVolume.RadioKnobValue(channel.RxVolume, intercomVolume, connParams.FlightMode);
                channels[radioType] = channel;
            }

            // Update state and detect changes. Events are raised only after the lock is released: subscribers take
            // other locks (ChannelCardListViewModel's _channelImportLock) that threads calling GetRadioChannel
            // already hold, so raising them under _dataLock takes the two locks in opposite orders and can deadlock.
            var pendingEvents = new List<Action>();
            lock (_dataLock)
            {
                var previousLogbookName = _logbookName;
                _logbookName = logbookName;

                // "Wot Pilot?!" is the sentinel BMS writes in Telemetry::Init() before
                // ClientReady(); the real callsign arrives later via UpdatePlayerMap().
                // Don't fire the event for the placeholder — callers should use Nickname
                // from ConnectionParameters for the display name at connection time.
                const string BmsSentinel = "Wot Pilot?!";
                if (_initialReadDone &&
                    !string.IsNullOrEmpty(logbookName) &&
                    logbookName != BmsSentinel &&
                    logbookName != previousLogbookName)
                {
                    Task.Run(() => LogbookNameChanged?.Invoke(this,
                        new LogbookNameChangedEventArgs(previousLogbookName, logbookName)));
                }

                // Update channels and detect changes
                foreach (var kvp in channels)
                {
                    var radioType = kvp.Key;
                    var newChannel = kvp.Value;

                    if (_radioChannels.TryGetValue(radioType, out var oldChannel) && _initialReadDone)
                    {
                        DetectRadioChanges(oldChannel, newChannel, pendingEvents);
                    }

                    _radioChannels[radioType] = newChannel;
                }

                // Detect connection parameter changes
                if (_connectionParameters != null && _initialReadDone)
                {
                    DetectConnectionParameterChanges(_connectionParameters, connParams, pendingEvents);
                }
                else if (!_initialReadDone && connParams.AttemptingToConnect &&
                         !string.IsNullOrEmpty(connParams.Address))
                {
                    // Initial read with active connection request - fire event!
                    _logger.LogDebug("Initial read with active connection request - firing event");
                    var dummyOldParams = new ConnectionParameters(); // Empty old params

                    // Fire the event outside the lock
                    Task.Run(() =>
                    {
                        ConnectionParametersChanged?.Invoke(this,
                            new ConnectionParametersChangedEventArgs(dummyOldParams, connParams.Clone()));
                    });
                }
                else
                {
                    _logger.LogDebug("Skipping change detection: ConnectionParameters={HasConnectionParameters}, InitialReadDone={InitialReadDone}",
                        _connectionParameters != null, _initialReadDone);
                }

                _connectionParameters = connParams;
                _intercomVolume = intercomVolume;

                if (!_initialReadDone)
                {
                    _initialReadDone = true;
                    _logger.LogDebug("Initial read completed");
                }
            }

            foreach (var raise in pendingEvents)
                raise();

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TryReadRadioData Error: {ex.message}", ex.Message);
            return false;
        }
    }

    // Queues an event for each change. The caller raises them after releasing _dataLock.
    private void DetectRadioChanges(RadioChannel oldChannel, RadioChannel newChannel, List<Action> pendingEvents)
    {
        var radioType = oldChannel.RadioType;

        if (oldChannel.Frequency != newChannel.Frequency)
        {
            var args = new RadioFrequencyChangedEventArgs(radioType, oldChannel.Frequency, newChannel.Frequency);
            pendingEvents.Add(() => Raise(FrequencyChanged, args));
        }

        // The knob volume can change alone, when the intercom volume or the 3D state changes.
        if (oldChannel.RxVolume != newChannel.RxVolume || oldChannel.KnobVolume != newChannel.KnobVolume)
        {
            var args = new RadioVolumeChangedEventArgs(radioType, oldChannel.RxVolume, newChannel.RxVolume);
            pendingEvents.Add(() => Raise(VolumeChanged, args));
        }

        if (oldChannel.PttDepressed != newChannel.PttDepressed)
        {
            var args = new RadioPttChangedEventArgs(radioType, oldChannel.PttDepressed, newChannel.PttDepressed);
            pendingEvents.Add(() => Raise(PttChanged, args));
        }

        if (oldChannel.IsOn != newChannel.IsOn)
        {
            var args = new RadioPowerChangedEventArgs(radioType, oldChannel.IsOn, newChannel.IsOn);
            pendingEvents.Add(() => Raise(PowerChanged, args));
        }
    }

    private void DetectConnectionParameterChanges(ConnectionParameters oldParams, ConnectionParameters newParams,
        List<Action> pendingEvents)
    {
        // Check if any significant parameters changed
        if (oldParams.Address != newParams.Address ||
            oldParams.Port != newParams.Port ||
            oldParams.Password != newParams.Password ||
            oldParams.Nickname != newParams.Nickname ||
            oldParams.ReadyToTransmit != newParams.ReadyToTransmit ||
            oldParams.AttemptingToConnect != newParams.AttemptingToConnect ||
            oldParams.TerminateClient != newParams.TerminateClient)
        {
            // Queued after this read's radio events, so its handlers start once those have run. Fired via Task.Run so
            // the polling thread isn't blocked: the handler calls ConnectWithTimeoutAsync(...).Wait(), which takes
            // up to 2.5 s.
            var args = new ConnectionParametersChangedEventArgs(oldParams, newParams);
            pendingEvents.Add(() => Task.Run(() => ConnectionParametersChanged?.Invoke(this, args)));
        }
    }

    private void CleanupResources()
    {
        // Clear clientactive before closing
        if (_lpRcsBaseAddress != IntPtr.Zero)
        {
            RemoveClientStatus(ClientStatusFlags.ClientActive);
        }

        CloseRccSharedMemory();

        if (_lpRcsBaseAddress != IntPtr.Zero)
        {
            Win32RadioMemory.UnmapViewOfFile(_lpRcsBaseAddress);
            _lpRcsBaseAddress = IntPtr.Zero;
        }

        if (_hRcsMemory != IntPtr.Zero)
        {
            Win32RadioMemory.CloseHandle(_hRcsMemory);
            _hRcsMemory = IntPtr.Zero;
        }

        if (_hMutex != IntPtr.Zero)
        {
            Win32RadioMemory.CloseHandle(_hMutex);
            _hMutex = IntPtr.Zero;
        }
    }

    // Takes _dataLock itself and raises StateChanged after releasing it, so don't call it with the lock held.
    private void ChangeState(ServiceState newState)
    {
        ServiceStateChangedEventArgs? stateChange;
        lock (_dataLock)
        {
            stateChange = SetState(newState);
        }

        Raise(StateChanged, stateChange);
    }

    // Requires _dataLock. Returns the change, or null if there wasn't one, for the caller to raise after releasing
    // the lock.
    private ServiceStateChangedEventArgs? SetState(ServiceState newState)
    {
        var oldState = _state;
        if (oldState == newState)
            return null;

        _state = newState;
        _logger.LogInformation("State: {OldState} → {NewState}", oldState, newState);
        return new ServiceStateChangedEventArgs(oldState, newState);
    }

    // Raises an event with _dataLock released, one subscriber at a time. A subscriber that throws is logged and the
    // rest still run; letting it escape the RCC read would make the polling loop treat it as BMS closing.
    private void Raise<TArgs>(EventHandler<TArgs>? handler, TArgs? args,
        [CallerArgumentExpression(nameof(handler))] string eventName = "") where TArgs : class
    {
        if (handler == null || args == null)
            return;

        foreach (EventHandler<TArgs> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Event} subscriber threw", eventName);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Stop();
        _cts?.Dispose();
        _rccTimer?.Dispose();
        _rcsTimer?.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}

#else
[SuppressMessage("ReSharper", "UnassignedGetOnlyAutoProperty")]
[SuppressMessage("ReSharper", "ReturnTypeCanBeNotNullable")]

// Stub implementation for non-Windows platforms
public class FalconRadioSharedMemoryService : IFalconRadioSharedMemoryService
{
    public bool HasConflict => false;
    public string? LogbookName { get; }
    public RadioChannel? GetRadioChannel(RadioType radioType)
    {
        throw new NotImplementedException();
    }

    public ConnectionParameters? ConnectionParameters { get; }
    public int? IntercomVolume { get; }
    public ClientStatusFlags GetClientStatus()
    {
        throw new NotImplementedException();
    }

    public void SetClientStatus(ClientStatusFlags flags)
    {
        throw new NotImplementedException();
    }

    public void AddClientStatus(ClientStatusFlags flags)
    {
        throw new NotImplementedException();
    }

    public void RemoveClientStatus(ClientStatusFlags flags)
    {
        throw new NotImplementedException();
    }

#pragma warning disable CS0067
    public event EventHandler<ServiceStateChangedEventArgs>? StateChanged;
    public event EventHandler<RadioFrequencyChangedEventArgs>? FrequencyChanged;
    public event EventHandler<RadioVolumeChangedEventArgs>? VolumeChanged;
    public event EventHandler<RadioPttChangedEventArgs>? PttChanged;
    public event EventHandler<RadioPowerChangedEventArgs>? PowerChanged;
    public event EventHandler<ConnectionParametersChangedEventArgs>? ConnectionParametersChanged;
    public event EventHandler<LogbookNameChangedEventArgs>? LogbookNameChanged;
    public event EventHandler? RadioClientConflict;
    public event EventHandler? RadioClientConflictResolved;
#pragma warning restore CS0067

    public void Start()
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
#endif
