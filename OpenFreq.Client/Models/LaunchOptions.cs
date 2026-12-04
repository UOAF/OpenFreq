using System;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreqClient.Models;

/// <summary>
/// Options passed on the command line - they always override the saved configuration
/// </summary>
public sealed record LaunchOptions(IOpenFreqService.Mode? Mode)
{
    public static LaunchOptions Empty { get; } = new((IOpenFreqService.Mode?)null);

    /// <summary>
    /// Parses <c>--mode bms|gci</c> (also <c>--mode=...</c>). Unknown arguments are ignored.
    /// </summary>
    public static LaunchOptions Parse(string[] args, Action<string>? warn = null)
    {
        IOpenFreqService.Mode? mode = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string? value;

            if (arg.StartsWith("--mode=", StringComparison.OrdinalIgnoreCase))
                value = arg["--mode=".Length..];
            else if (arg.Equals("--mode", StringComparison.OrdinalIgnoreCase))
                value = i + 1 < args.Length ? args[++i] : null;
            else
                continue;

            if (value != null && Enum.TryParse<IOpenFreqService.Mode>(value, ignoreCase: true, out var parsed) &&
                Enum.IsDefined(parsed))
                mode = parsed;
            else
                warn?.Invoke($"Ignoring invalid --mode value '{value}'. Expected 'bms' or 'gci'.");
        }

        return new LaunchOptions(mode);
    }
}
