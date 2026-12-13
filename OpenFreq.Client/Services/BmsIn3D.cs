namespace OpenFreq.Client.Services;

/// <summary>
/// Decides whether BMS is in 3D from its shared memory.
/// </summary>
/// <remarks>
/// The primary signal is <c>In3D</c> in the Intellivibe area which is only controlled by the BMS SimLoop.
/// The HSI Flying bit is the fallback for when the Intellivibe area isn't mapped (shouldn't be the case).
/// BMS rewrites that bit whenever any session's fly state changes, so a host  that sees a client disconnect
/// has it cleared while still in 3D, and it stays clear until the next 3D entry (BMS bug).
/// </remarks>
internal static class BmsIn3D
{
    // "FalconIntellivibeSharedMemoryArea" (Tools/SharedMem/IVibeData.h, BMS 4.38, default alignment):
    // six unsigned char counters, int CollisionCounter at 8, then the bools IsFiringGun (12), IsEndFlight (13),
    // IsEjecting (14), In3D (15), etc. -> 52 bytes in total.
    public const string IntellivibeSharedMemory = "FalconIntellivibeSharedMemoryArea";
    public const int OffsetIn3D = 15;

    // FlightData::hsiBits Flying: true while the player is attached to an aircraft.
    public const uint HsiFlyingBit = 0x80000000;

    /// <summary>
    /// Returns whether our local BMS session is in 3D (==flying) or still in the menu
    /// </summary>
    /// <param name="intellivibeIn3D">The Intellivibe <c>In3D</c> byte, or null when that area isn't mapped.</param>
    /// <param name="hsiBits">FlightData hsiBits.</param>
    public static bool IsIn3D(byte? intellivibeIn3D, uint hsiBits) =>
        intellivibeIn3D is { } in3D ? in3D != 0 : (hsiBits & HsiFlyingBit) != 0;
}
