using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Threading;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// WASAPI process loopback: the audio of one process and its child processes, whatever device it plays on.
/// Microsoft documents it for Windows 10 build 20348 and later.
/// The COM interfaces are source-generated, since the client is built without the runtime's COM interop.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WindowsProcessAudioCapture : IProcessAudioCapture
{
    private const string ProcessLoopbackDevice = @"VAD\Process_Loopback";
    private const int ActivationTypeProcessLoopback = 1;
    private const int IncludeProcessTree = 0;
    private const ushort VtBlob = 65;
    private const ushort WaveFormatIeeeFloat = 3;
    private const uint StreamFlags = 0x00020000 // loopback
                                     | 0x00040000 // event callback
                                     | 0x80000000 // convert to our format
                                     | 0x08000000; // with the default resampler quality
    private const uint BufferFlagSilent = 2;
    private const long BufferDuration100Ns = 200_000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int Type;
        public uint Pid;
        public int Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint Size;
        public void* Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat
    {
        public ushort Tag;
        public ushort Channels;
        public uint SampleRate;
        public uint BytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [LibraryImport("Mmdevapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ActivateAudioInterfaceAsync(string path, in Guid iid, PropVariantBlob* parameters,
        IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation operation);

    public void Run(int pid, StereoAudioHandler onAudio, CancellationToken token)
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        try
        {
            client = Activate((uint)pid);
            var format = new WaveFormat
            {
                Tag = WaveFormatIeeeFloat,
                Channels = 2,
                SampleRate = AudioFormat.SampleRate,
                BytesPerSecond = AudioFormat.SampleRate * 2 * sizeof(float),
                BlockAlign = 2 * sizeof(float),
                BitsPerSample = 8 * sizeof(float)
            };
            Check(client.Initialize(0, StreamFlags, BufferDuration100Ns, 0, &format, null), "Initialize");

            using var ready = new AutoResetEvent(false);
            Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            Check(client.GetService(typeof(IAudioCaptureClient).GUID, out var service), "GetService");
            capture = Wrap<IAudioCaptureClient>(service);

            Check(client.Start(), "Start");
            try
            {
                WaitHandle[] wake = [ready, token.WaitHandle];
                while (!token.IsCancellationRequested)
                {
                    WaitHandle.WaitAny(wake, 200);
                    Drain(capture, onAudio, token);
                }
            }
            finally
            {
                _ = client.Stop();
            }
        }
        finally
        {
            Release(capture);
            Release(client);
        }
    }

    private static void Drain(IAudioCaptureClient capture, StereoAudioHandler onAudio, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Check(capture.GetNextPacketSize(out var nextFrames), "GetNextPacketSize");
            if (nextFrames == 0) return;

            Check(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _), "GetBuffer");
            // A silent packet's data isn't valid, but its duration still counts.
            onAudio((flags & BufferFlagSilent) != 0
                ? new float[frames * 2]
                : new ReadOnlySpan<float>(data, (int)frames * 2));
            Check(capture.ReleaseBuffer(frames), "ReleaseBuffer");
        }
    }

    private static IAudioClient Activate(uint pid)
    {
        var parameters = new ActivationParams
        {
            Type = ActivationTypeProcessLoopback,
            Pid = pid,
            Mode = IncludeProcessTree
        };
        var variant = new PropVariantBlob { Vt = VtBlob, Size = (uint)sizeof(ActivationParams), Data = &parameters };

        var handler = new ActivationHandler();
        Check(ActivateAudioInterfaceAsync(ProcessLoopbackDevice, typeof(IAudioClient).GUID, &variant, handler,
            out var operation), "ActivateAudioInterfaceAsync");
        if (!handler.Completed.Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Windows did not finish activating the process audio capture");

        operation.GetActivateResult(out var result, out var activated);
        Check(result, "Activation");
        return Wrap<IAudioClient>(activated);
    }

    /// <summary>Takes over the caller's reference to <paramref name="unknown"/>.</summary>
    private static T Wrap<T>(nint unknown)
    {
        try
        {
            return (T)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(unknown,
                CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    private static void Release(object? com) => (com as ComObject)?.FinalRelease();

    private static void Check(int hresult, string call)
    {
        if (hresult < 0)
            throw new InvalidOperationException($"{call} failed: 0x{hresult:X8} {Marshal.GetExceptionForHR(hresult)?.Message}");
    }
}

// Must be agile: Windows calls it back on a thread of its own.
[GeneratedComClass]
internal sealed partial class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    public ManualResetEventSlim Completed { get; } = new();
    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Completed.Set();
}

[GeneratedComInterface, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
internal partial interface IAgileObject;

[GeneratedComInterface, Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
internal partial interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
}

[GeneratedComInterface, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
internal partial interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int result, out nint activated);
}

// The methods of both interfaces are in vtable order. Don't reorder or remove any.
[GeneratedComInterface, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal unsafe partial interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, void* format, Guid* session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, void* format, void** closest);
    [PreserveSig] int GetMixFormat(void** format);
    [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(nint handle);
    [PreserveSig] int GetService(in Guid iid, out nint service);
}

[GeneratedComInterface, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal unsafe partial interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out float* data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
