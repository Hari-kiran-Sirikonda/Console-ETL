using Microsoft.Extensions.Configuration;

namespace SqlAgentManager;

internal static class ConfigurationService
{
    public static IConfiguration Load()
    {
        Dictionary<string, string?> values = LoadDotEnvValues();

        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            values[variable.Key.ToString()!] = variable.Value?.ToString();
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    public static string GetRequired(IConfiguration settings, string key)
    {
        string? value = settings[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Setting '{key}' is missing in the .env file.");

        return value;
    }

    public static bool GetBoolean(IConfiguration settings, string key)
    {
        string value = GetRequired(settings, key);
        if (!bool.TryParse(value, out bool result))
            throw new InvalidOperationException($"Setting '{key}' must be 'true' or 'false' in the .env file.");

        return result;
    }

    public static int GetBatchSize(IConfiguration settings)
    {
        if (!int.TryParse(settings["BatchSize"], out int batchSize) || batchSize <= 0)
            throw new InvalidOperationException("Setting 'BatchSize' must be a positive integer.");

        return batchSize;
    }

    public static DbProvider GetProvider(IConfiguration settings, string key)
    {
        string value = GetRequired(settings, key);
        if (!Enum.TryParse(value, ignoreCase: true, out DbProvider provider))
            throw new InvalidOperationException($"Setting '{key}' must be 'SqlServer' or 'Postgres' in the .env file.");

        return provider;
    }

    private static Dictionary<string, string?> LoadDotEnvValues()
    {
        string? dotEnvPath = FindDotEnvPath();
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (dotEnvPath is null)
            return values;

        foreach (string rawLine in File.ReadAllLines(dotEnvPath))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                line = line[7..].TrimStart();

            int separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0)
                continue;

            string key = line[..separatorIndex].Trim();
            string value = line[(separatorIndex + 1)..].Trim();

            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') ||
                 (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            if (key.Length > 0)
                values[key] = value;
        }

        return values;
    }

    private static string? FindDotEnvPath()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, ".env"),
            Path.Combine(Directory.GetCurrentDirectory(), ".env")
        };

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            candidates.Add(Path.Combine(directory.FullName, ".env"));
            directory = directory.Parent;
        }

        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(File.Exists);
    }
}
