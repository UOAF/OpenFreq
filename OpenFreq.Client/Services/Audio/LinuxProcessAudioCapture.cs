using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenFreqAudio;

namespace OpenFreqClient.Services.Audio;

/// <summary>
/// PulseAudio, or PipeWire with pipewire-pulse: finds the process's playback stream with pactl and records that
/// stream alone with parec. Both come with pulseaudio-utils (libpulse on Arch).
/// </summary>
public sealed class LinuxProcessAudioCapture(ILogger<LinuxProcessAudioCapture> logger) : IProcessAudioCapture
{
    /// <summary>How often to look for the stream while there is none.</summary>
    private static readonly TimeSpan LookupInterval = TimeSpan.FromSeconds(2);

    /// <summary>A stream that sends nothing for this long is paused or was replaced, so look again.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(3);

    /// <summary>One playback stream ("sink input") and the process it belongs to, as far as we know it.</summary>
    internal sealed record PlaybackStream(int Index, int? Pid, string? Program);

    public void Run(int pid, StereoAudioHandler onAudio, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var streams = ParseStreams(Pactl("sink-inputs"), Pactl("clients"));
            if (FindStream(streams, p => IsSameOrChild(p, pid), ProgramNames(pid)) is { } stream)
            {
                logger.LogDebug("Recording playback stream {Index} of process {Pid}", stream.Index, pid);
                Record(stream.Index, onAudio, token);
            }

            token.WaitHandle.WaitOne(LookupInterval);
        }
    }

    /// <summary>Reads pactl's JSON lists of playback streams and of clients.</summary>
    internal static List<PlaybackStream> ParseStreams(string sinkInputsJson, string clientsJson)
    {
        using var inputs = JsonDocument.Parse(sinkInputsJson);
        using var clientList = JsonDocument.Parse(clientsJson);
        var clients = new Dictionary<string, JsonElement>();
        foreach (var client in clientList.RootElement.EnumerateArray())
            clients[client.GetProperty("index").ToString()] = client;

        var streams = new List<PlaybackStream>();
        foreach (var input in inputs.RootElement.EnumerateArray())
        {
            var pid = Pid(input, "application.process.id");
            // PipeWire's ALSA plugin, which OpenSpot plays through, leaves the PID off the stream. Its client has it.
            if (pid == null && input.TryGetProperty("client", out var id) &&
                clients.TryGetValue(id.ToString(), out var client))
                pid = Pid(client, "application.process.id") ?? Pid(client, "pipewire.sec.pid");

            streams.Add(new PlaybackStream(input.GetProperty("index").GetInt32(), pid, Program(input)));
        }

        return streams;
    }

    /// <summary>
    /// The process's newest stream. A stream without a PID counts when its program name matches, and only if no
    /// stream matches by PID, since two copies of a program can't be told apart that way.
    /// </summary>
    internal static PlaybackStream? FindStream(IReadOnlyList<PlaybackStream> streams, Func<int, bool> isOurs,
        IReadOnlySet<string> programNames) =>
        streams.Where(s => s.Pid is { } pid && isOurs(pid)).MaxBy(s => s.Index) ??
        streams.Where(s => s is { Pid: null, Program: { } name } && programNames.Contains(name)).MaxBy(s => s.Index);

    private static string? Program(JsonElement input)
    {
        if (Property(input, "application.process.binary") is { } binary) return binary;
        // "PipeWire ALSA [openspot]"
        var name = Property(input, "application.name");
        var open = name?.LastIndexOf('[') ?? -1;
        return open >= 0 && name!.EndsWith(']') ? name[(open + 1)..^1] : null;
    }

    private static string? Property(JsonElement item, string name) =>
        item.TryGetProperty("properties", out var properties) && properties.TryGetProperty(name, out var value)
            ? value.ToString()
            : null;

    private static int? Pid(JsonElement item, string name) =>
        int.TryParse(Property(item, name), out var pid) ? pid : null;

    private static void Record(int index, StereoAudioHandler onAudio, CancellationToken token)
    {
        using var parec = Start("parec", $"--monitor-stream={index}", "--raw", "--format=float32le",
            $"--rate={AudioFormat.SampleRate}", "--channels=2", "--latency-msec=20");
        // Killing parec ends the read below, which could otherwise wait forever.
        using var cancelled = token.Register(() => Kill(parec));
        using var stalled = new Timer(_ => Kill(parec), null, StallTimeout, Timeout.InfiniteTimeSpan);

        const int frameBytes = 2 * sizeof(float);
        var buffer = new byte[AudioFormat.OpusSamplesPerFrame * frameBytes];
        var filled = 0;
        var output = parec.StandardOutput.BaseStream;
        int read;
        while ((read = output.Read(buffer, filled, buffer.Length - filled)) > 0 && !token.IsCancellationRequested)
        {
            stalled.Change(StallTimeout, Timeout.InfiniteTimeSpan);
            filled += read;
            var whole = filled - filled % frameBytes;
            onAudio(MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, whole)));
            buffer.AsSpan(whole, filled - whole).CopyTo(buffer);
            filled -= whole;
        }

        Kill(parec);
        parec.WaitForExit();
    }

    private static string Pactl(string list)
    {
        using var pactl = Start("pactl", "-f", "json", "list", list);
        var json = pactl.StandardOutput.ReadToEnd();
        pactl.WaitForExit();
        return pactl.ExitCode == 0
            ? json
            : throw new InvalidOperationException("pactl failed. Is PulseAudio or pipewire-pulse running?");
    }

    private static Process Start(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, UseShellExecute = false };
        info.Environment["LC_ALL"] = "C";
        try
        {
            return Process.Start(info)!;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"{file} not found, install pulseaudio-utils (libpulse on Arch)", ex);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
            // It already ended.
        }
    }

    /// <summary>The names a program can go by: its kernel name (15 characters at most) and its file name.</summary>
    private static HashSet<string> ProgramNames(int pid)
    {
        var names = new HashSet<string>();
        try
        {
            names.Add(File.ReadAllText($"/proc/{pid}/comm").Trim());
            if (File.ResolveLinkTarget($"/proc/{pid}/exe", false) is { } exe) names.Add(exe.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It ended, or belongs to someone else. We still have the PID.
        }

        return names;
    }

    private static bool IsSameOrChild(int pid, int ancestor)
    {
        for (var depth = 0; pid > 1 && depth < 32; depth++)
        {
            if (pid == ancestor) return true;
            try
            {
                // "pid (name) state ppid ...", and the name may contain spaces and brackets
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                pid = int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1]);
            }
            catch (IOException)
            {
                return false;
            }
        }

        return false;
    }
}
