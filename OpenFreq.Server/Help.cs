namespace OpenFreqServer;

/// <summary>
/// Provides command-line usage and configuration help for the OpenFreq server.
/// </summary>
internal static class Help
{
    /// <summary>
    /// Writes server usage, options, configuration, and log information to the console.
    /// </summary>
    /// <param name="version">The server version to display in the help output.</param>
    public static void Print(string version)
    {
        Console.WriteLine($"""
            OpenFreq Server {version}
            Signaling and audio relay server for OpenFreq voice communication.

            Usage: OpenFreq.Server [options]

            Options:
              -a, --headless  Run headless (no TUI), logs to console and file
              -h, --help      Show this help and exit

            Configuration:
              Read from {ServerConfig.DefaultConfigFileName} next to the executable; a default
              config is created on first run.

            Each run writes a new log file in the logs/ directory.
            At startup, the server deletes log files older than {ServerConfig.LogMaxAge} days.
            """);
    }
}
