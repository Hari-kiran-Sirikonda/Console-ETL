using log4net;
using log4net.Config;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlAgentManager;

internal static class Program
{
    private static readonly ILog Logger = LogManager.GetLogger(typeof(Program));
    private static readonly string InputDirectory = Path.Combine(AppContext.BaseDirectory, "Input");
    private static readonly string CheckpointPath = Path.Combine(AppContext.BaseDirectory, "copy-checkpoint.json");

    private static void Main()
    {
        try
        {
            IConfiguration settings = LoadSettings();
            ConfigureLogging(settings);

            string sourceConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Source");
            string destinationConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Destination");
            int batchSize = GetBatchSize(settings);
            int totalPairs = int.Parse(GetRequiredSetting(settings, "totalPairs"));
            bool isProcedure = GetBooleanSetting(settings, "IsProcedure");

            string completeSourceText = ReadQuery("source.sql");
            string completeDestText = ReadQuery("dest.sql");

            string[] sourceItems = SplitAndTrim(completeSourceText);
            string[] destItems = SplitAndTrim(completeDestText);

            ValidatePairs(sourceItems, destItems, totalPairs);

            if (!isProcedure)
            {
                for (int i = 0; i < totalPairs; i++)
                {
                    Console.WriteLine($"-- Starting Query Operation on Pair {i + 1}");
                    Logger.Info($"Starting Query Operation on Pair {i + 1}");

                    CopyBatches(sourceConnectionString, destinationConnectionString, batchSize, sourceItems[i], destItems[i]);

                    Console.WriteLine($"-- Successfully copied data for Pair {i + 1}");
                    Logger.Info($"Successfully copied data for Pair {i + 1}");
                }
            }
            else
            {
                Console.WriteLine("-- Entered the Procedure Block..!");
                Logger.Info("Entered the Procedure Block.");

                for (int i = 0; i < totalPairs; i++)
                {
                    string sourceProcedure = sourceItems[i];
                    string destProcedure = destItems[i];

                    Console.WriteLine($"-- Starting Procedure Operation on Pair {i + 1}: {sourceProcedure} -> {destProcedure}");
                    Logger.Info($"Starting Procedure Operation on Pair {i + 1}: {sourceProcedure} -> {destProcedure}");

                    string jsonResult = ExecuteSqlScriptAsJson(sourceConnectionString, sourceProcedure);
                    Console.WriteLine(jsonResult);
                    int processedCount = InsertJsonIntoPostgresProcedure(destinationConnectionString, destProcedure, jsonResult);

                    Console.WriteLine($"-- Successfully processed {processedCount} records for Pair {i + 1}");
                    Logger.Info($"Successfully processed {processedCount} records for Pair {i + 1}");
                }
            }

            Console.WriteLine("[Completed]: All operations finished successfully.");
            Logger.Info("All operations finished successfully.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Error]: {ex.Message}");
            Logger.Error("Operation failed.", ex);
            Environment.ExitCode = 1;
        }
    }

    private static void ValidatePairs(string[] sourceItems, string[] destItems, int totalPairs)
    {
        if (sourceItems.Length != destItems.Length)
            throw new InvalidOperationException("The Source and Destination counts mismatched!");

        if (sourceItems.Length != totalPairs)
            throw new InvalidOperationException($"The Source SQL file has {sourceItems.Length} items, expected {totalPairs}.");

        if (destItems.Length != totalPairs)
            throw new InvalidOperationException($"The Destination SQL file has {destItems.Length} items, expected {totalPairs}.");

        Console.WriteLine($"Total Pairs Validated: {totalPairs}");
        Logger.Info($"Total Pairs Validated: {totalPairs}");
    }

    public static string ExecuteSqlScriptAsJson(string connectionString, string sqlScript)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(sqlScript))
            throw new ArgumentException("SQL script cannot be empty.", nameof(sqlScript));

        // Remove standalone 'GO' lines in case they exist in source.sql
        string cleanedScript = Regex.Replace(
            sqlScript,
            @"^\s*GO\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline).Trim();

        var rows = new List<Dictionary<string, object?>>();

        using var connection = new SqlConnection(connectionString);
        using var command = new SqlCommand(cleanedScript, connection)
        {
            CommandType = CommandType.Text
        };

        connection.Open();
        using SqlDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(row);
        }

        return JsonSerializer.Serialize(rows);
    }

    public static int InsertJsonIntoPostgresProcedure(
    string connectionString,
    string destQuery,
    string jsonData)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(destQuery))
            throw new ArgumentException("Destination query cannot be empty.", nameof(destQuery));

        if (string.IsNullOrWhiteSpace(jsonData))
            return 0;

        using JsonDocument doc = JsonDocument.Parse(jsonData);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("JSON root must be an array.", nameof(jsonData));

        int rowCount = doc.RootElement.GetArrayLength();
        if (rowCount == 0)
            return 0;

        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();

        using var transaction = connection.BeginTransaction();
        try
        {
            using var command = new NpgsqlCommand(destQuery, connection, transaction);

            // Bind JSONB parameter if the query in dest.sql uses $1 or @p0
            if (destQuery.Contains("$1"))
            {
                command.Parameters.Add(new NpgsqlParameter
                {
                    Value = jsonData,
                    NpgsqlDbType = NpgsqlDbType.Jsonb
                });
            }
            else if (destQuery.Contains("@p0", StringComparison.OrdinalIgnoreCase))
            {
                command.Parameters.Add(new NpgsqlParameter("p0", NpgsqlDbType.Jsonb)
                {
                    Value = jsonData
                });
            }

            command.ExecuteNonQuery();

            transaction.Commit();
            return rowCount;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public static string[] SplitAndTrim(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return Array.Empty<string>();

        string pattern = @"^\s*--job\d+\s*$";

        return Regex.Split(input, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline)
                    .Select(query => query.Trim())
                    .Where(query => !string.IsNullOrWhiteSpace(query))
                    .ToArray();
    }

    private static IConfiguration LoadSettings()
    {
        string configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"Configuration file was not found: {configPath}");

        return new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .Build();
    }

    private static void ConfigureLogging(IConfiguration settings)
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
            throw new FileNotFoundException($"Logging configuration file was not found: {logConfigPath}");

        XmlConfigurator.Configure(new FileInfo(logConfigPath));
    }

    private static void CopyBatches(
        string sourceConnectionString,
        string destinationConnectionString,
        int batchSize,
        string sourceQuery,
        string destinationQuery)
    {
        CopyCheckpoint checkpoint = LoadCheckpoint();
        int offset = checkpoint.NextOffset;
        int totalCopied = 0;

        if (offset > 0)
            Logger.Info($"Resuming copy from source offset {offset}.");

        using var sourceConnection = new SqlConnection(sourceConnectionString);
        using var destinationConnection = new NpgsqlConnection(destinationConnectionString);
        sourceConnection.Open();
        destinationConnection.Open();

        while (true)
        {
            DataTable batch = ReadSourceBatch(sourceConnection, sourceQuery, offset, batchSize);
            if (batch.Rows.Count == 0)
            {
                DeleteCheckpoint();
                break;
            }

            int copiedInBatch = InsertDestinationBatch(destinationConnection, destinationQuery, batch);
            offset += batch.Rows.Count;
            totalCopied += copiedInBatch;
            SaveCheckpoint(new CopyCheckpoint(offset));

            Console.WriteLine($"[Progress]: Read {batch.Rows.Count} rows; inserted {copiedInBatch}; total inserted {totalCopied}.");
            Logger.Info($"Processed batch at offset {offset}. Read {batch.Rows.Count}, inserted {copiedInBatch}.");

            if (batch.Rows.Count < batchSize)
            {
                DeleteCheckpoint();
                break;
            }
        }
    }

    private static CopyCheckpoint LoadCheckpoint()
    {
        if (!File.Exists(CheckpointPath))
            return new CopyCheckpoint(0);

        string content = File.ReadAllText(CheckpointPath);
        CopyCheckpoint? checkpoint = JsonSerializer.Deserialize<CopyCheckpoint>(content);
        if (checkpoint is null || checkpoint.NextOffset < 0)
            throw new InvalidOperationException($"Checkpoint file is invalid: {CheckpointPath}");

        return checkpoint;
    }

    private static void SaveCheckpoint(CopyCheckpoint checkpoint)
    {
        string temporaryPath = CheckpointPath + ".tmp";
        string content = JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temporaryPath, content);
        File.Move(temporaryPath, CheckpointPath, overwrite: true);
    }

    private static void DeleteCheckpoint()
    {
        if (File.Exists(CheckpointPath))
            File.Delete(CheckpointPath);
    }

    private static DataTable ReadSourceBatch(SqlConnection connection, string query, int offset, int batchSize)
    {
        using var command = new SqlCommand(query, connection);
        command.Parameters.Add("@Offset", SqlDbType.Int).Value = offset;
        command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = batchSize;

        using var reader = command.ExecuteReader();
        var batch = new DataTable();
        batch.Load(reader);
        return batch;
    }

    private static int InsertDestinationBatch(NpgsqlConnection connection, string query, DataTable batch)
    {
        bool usePositionalParameters = query.Contains("@p0", StringComparison.OrdinalIgnoreCase);

        using NpgsqlTransaction transaction = connection.BeginTransaction();
        try
        {
            int inserted = 0;
            foreach (DataRow row in batch.Rows)
            {
                using var command = new NpgsqlCommand(query, connection, transaction);
                for (int columnIndex = 0; columnIndex < batch.Columns.Count; columnIndex++)
                {
                    DataColumn column = batch.Columns[columnIndex];
                    string parameterName = usePositionalParameters ? $"@p{columnIndex}" : $"@{column.ColumnName}";
                    AddParameter(command, parameterName, GetPostgresType(column.DataType), row[column]);
                }

                inserted += command.ExecuteNonQuery();
            }

            transaction.Commit();
            return inserted;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void AddParameter(NpgsqlCommand command, string name, NpgsqlDbType type, object value)
    {
        command.Parameters.Add(name, type).Value = value == DBNull.Value ? DBNull.Value : value;
    }

    private static NpgsqlDbType GetPostgresType(Type dataType)
    {
        Type type = Nullable.GetUnderlyingType(dataType) ?? dataType;

        return type switch
        {
            _ when type == typeof(bool) => NpgsqlDbType.Boolean,
            _ when type == typeof(byte) => NpgsqlDbType.Smallint,
            _ when type == typeof(short) => NpgsqlDbType.Smallint,
            _ when type == typeof(int) => NpgsqlDbType.Integer,
            _ when type == typeof(long) => NpgsqlDbType.Bigint,
            _ when type == typeof(float) => NpgsqlDbType.Real,
            _ when type == typeof(double) => NpgsqlDbType.Double,
            _ when type == typeof(decimal) => NpgsqlDbType.Numeric,
            _ when type == typeof(Guid) => NpgsqlDbType.Uuid,
            _ when type == typeof(DateTime) => NpgsqlDbType.Timestamp,
            _ when type == typeof(DateTimeOffset) => NpgsqlDbType.TimestampTz,
            _ when type == typeof(DateOnly) => NpgsqlDbType.Date,
            _ when type == typeof(TimeOnly) => NpgsqlDbType.Time,
            _ when type == typeof(TimeSpan) => NpgsqlDbType.Interval,
            _ when type == typeof(byte[]) => NpgsqlDbType.Bytea,
            _ when type == typeof(string) => NpgsqlDbType.Text,
            _ => throw new NotSupportedException(
                $"Source column type '{type.FullName}' is not supported by the generic PostgreSQL mapping.")
        };
    }

    private static string ReadQuery(string fileName)
    {
        string path = Path.Combine(InputDirectory, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Query file was not found: {path}");

        return File.ReadAllText(path).Trim();
    }

    private static int GetBatchSize(IConfiguration settings)
    {
        if (!int.TryParse(settings["BatchSize"], out int batchSize) || batchSize <= 0)
            throw new InvalidOperationException("Setting 'BatchSize' must be a positive integer.");

        return batchSize;
    }

    private static string GetRequiredSetting(IConfiguration settings, string key)
    {
        string? value = settings[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Setting '{key}' is missing in appsettings.json.");

        return value;
    }

    private static bool GetBooleanSetting(IConfiguration settings, string key)
    {
        string value = GetRequiredSetting(settings, key);
        if (!bool.TryParse(value, out bool result))
            throw new InvalidOperationException($"Setting '{key}' must be 'true' or 'false' in appsettings.json.");

        return result;
    }

    private sealed record CopyCheckpoint(int NextOffset);
}