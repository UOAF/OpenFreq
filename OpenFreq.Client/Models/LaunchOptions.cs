using System;
using System.CommandLine;
using OpenFreqClient.Services.Interfaces;

namespace OpenFreqClient.Models;

/// <summary>
/// Options passed on the command line - they always override the saved configuration
/// </summary>
public sealed record LaunchOptions(IOpenFreqService.Mode? Mode)
{
    public static LaunchOptions Empty { get; } = new((IOpenFreqService.Mode?)null);

    /// <summary>
    /// Parses <c>--mode bms|gci</c> (also <c>--mode=...</c>). Unknown arguments are ignored, invalid values are
    /// reported through <paramref name="warn"/> and dropped.
    /// </summary>
    public static LaunchOptions Parse(string[] args, Action<string>? warn = null)
    {
        // I miss getopt()...
        var modeOption = new Option<IOpenFreqService.Mode?>("--mode")
        {
            Description = "Connection mode: bms or gci",
            CustomParser = result =>
            {
                var value = result.Tokens.Count > 0 ? result.Tokens[^1].Value : null;
                if (Enum.TryParse<IOpenFreqService.Mode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode))
                    return mode;
                result.AddError($"Ignoring invalid --mode value '{value}'. Expected 'bms' or 'gci'.");
                return null;
            },
        };

        // Avalonia sees the same args, so anything we don't know is left alone rather than rejected.
        var root = new RootCommand { modeOption };
        root.TreatUnmatchedTokensAsErrors = false;

        var parsed = root.Parse(args);
        foreach (var error in parsed.Errors)
            warn?.Invoke(error.Message);

        return new LaunchOptions(parsed.Errors.Count == 0 ? parsed.GetValue(modeOption) : null);
    }
}
