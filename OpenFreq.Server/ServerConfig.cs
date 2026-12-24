using System.Text.Json.Serialization;
using Serilog;

namespace OpenFreqServer;

public class ServerConfig
{
    [JsonPropertyName("serverPassword")]
    public string? ServerPassword { get; set; } = string.Empty;

    [JsonPropertyName("websocketPort")]
    public int WebSocketPort { get; set; } = 9987;

    [JsonPropertyName("audioPort")]
    public int AudioPort { get; set; } = 9988;

    [JsonPropertyName("maxClientsPerChannel")]
    public int MaxClientsPerChannel { get; set; } = 50;

    [JsonPropertyName("maxChannelsPerClient")]
    public int MaxChannelsPerClient { get; set; } = 10;

    [JsonPropertyName("broadcastPeerUpdates")]
    public bool BroadcastPeerUpdates { get; set; } = true;

    /// <summary>
    /// Gets the maximum age, in days, of server log files before they are deleted.
    /// </summary>
    internal const int LogMaxAge = 30;

    internal const string DefaultConfigFileName = "OpenFreq.Server.json";

    /// <summary>
    /// Loads the server configuration from OpenFreq.Server.json.
    /// Creates and returns a default configuration when the file does not exist.
    /// </summary>
    /// <returns>The loaded configuration, or null if the configuration could not be loaded or parsed.</returns>
    public static ServerConfig? LoadConfiguration()
    {
        var configPath = Path.Combine(
            Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
            DefaultConfigFileName);

        try
        {
            if (!File.Exists(configPath))
            {
                return CreateDefaultConfiguration(configPath);
            }

            return ReadExistingConfiguration(configPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error loading configuration");
            return null;
        }
    }

    private static ServerConfig CreateDefaultConfiguration(string configPath)
    {
        Log.Information("Configuration file not found at: {ConfigPath}, creating default", configPath);

        var defaultConfig = new ServerConfig();
        var json = Json.Json.Instance.Serialize(defaultConfig);
        File.WriteAllText(configPath, json);
        Log.Information("Default configuration created at: {ConfigPath}", configPath);
        return defaultConfig;
    }

    private static ServerConfig? ReadExistingConfiguration(string configPath)
    {
        var configJson = File.ReadAllText(configPath);
        var config = Json.Json.Instance.Deserialize<ServerConfig>(configJson);

        if (config == null)
        {
            Log.Error("Failed to parse configuration file");
            return null;
        }

        return config;
    }
}
