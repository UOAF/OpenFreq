using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenFreqClient.Models;

namespace OpenFreqClient.Services;

public class ConfigurationService(ILogger<ConfigurationService> logger) : IConfigurationService
{
    private static readonly string ConfigFilePath =
        Path.Combine(
            Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
            "OpenFreq.Client.json");

    private readonly Json.Json _json = new(logger);

    public async Task<AppConfiguration> LoadConfigurationAsync()
    {
        try
        {
            if (!File.Exists(ConfigFilePath))
            {
                return new AppConfiguration();
            }

            var json = await File.ReadAllTextAsync(ConfigFilePath);
            return _json.Deserialize<AppConfiguration>(json)
                   ?? new AppConfiguration();
        }
        catch (Exception ex)
        {
            logger.LogError("Failed to load configuration: {ExMessage}", ex.Message);
            return new AppConfiguration();
        }
    }

    public async Task SaveConfigurationAsync(AppConfiguration config)
    {
        try
        {
            var json = _json.Serialize(config);
            await File.WriteAllTextAsync(ConfigFilePath, json);
            logger.LogInformation("Saved configuration: {ConfigFilePath}", ConfigFilePath);
        }
        catch (Exception ex)
        {
            logger.LogError("Failed to save configuration: {ExMessage}", ex.Message);
        }
    }

    public void Dispose()
    {
        // nothing to do yet
    }
}
