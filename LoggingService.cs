using log4net;
using log4net.Config;
using Microsoft.Extensions.Configuration;

namespace SqlAgentManager;

internal static class LoggingService
{
    public static void Configure(IConfiguration settings)
    {
        string configuredDirectory = settings["LogDirectory"] ?? string.Empty;
        string logDirectory = string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : configuredDirectory;

        Directory.CreateDirectory(logDirectory);
        GlobalContext.Properties["LogDirectory"] = logDirectory;
        GlobalContext.Properties["LogFilePath"] = Path.Combine(logDirectory, "Logfile.txt");

        string logConfigPath = Path.Combine(AppContext.BaseDirectory, "log4net.config");
        if (!File.Exists(logConfigPath))
            throw new FileNotFoundException("Logging configuration file was not found: {logConfigPath}");

        XmlConfigurator.Configure(new FileInfo(logConfigPath));
    }
}
