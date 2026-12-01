using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OpenFreq.Client.Services.Interfaces;
using OpenFreqClient.Models;

namespace OpenFreq.Services.Acmi;

public interface IAcmiClientService : IDisposable, ILifecycleService
{
    /// <summary>Fired when connection status changes</summary>
    event EventHandler<AcmiConnectionEventArgs>? ConnectionStatusChanged;

    /// <summary>Fired when connection is established</summary>
    event EventHandler<AcmiConnectionEventArgs>? Connected;

    /// <summary>Fired when connection is lost</summary>
    event EventHandler<AcmiConnectionEventArgs>? ConnectionLost;

    /// <summary>Connects to the ACMI server. Stops the connection loop that runs, if there is one.</summary>
    Task<bool> ConnectAsync(string connectionString, string password = "", int maxRetries = -1);

    /// <summary>Disconnects from the ACMI server</summary>
    Task DisconnectAsync();

    /// <summary>Gets an aircraft by its object ID</summary>
    AcmiAircraft? GetAircraft(string objectId);

    /// <summary>Gets all aircraft currently tracked</summary>
    IEnumerable<AcmiAircraft> GetAllAircraft();

    /// <summary>
    /// Adds an object ID which will be tracked.
    /// Only this aircraft will trigger the TrackedAircraftTransformUpdated event.
    /// Pass null to stop tracking.
    /// </summary>
    void AddTrackingForAircraft(string? objectId);
    void RemoveTrackingForAircraft(string? objectId);

    /// <summary>
    /// In-game time of day in seconds, from the stream's ReferenceTime and latest frame time.
    /// Null until the current connection has reported both.
    /// </summary>
    int? GameTimeSeconds { get; }


    public AcmiConnectionStatus Status { get; }
}
