using log4net;
using log4net.Config;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlAgentManager;

internal enum DbProvider
{
    SqlServer,
    Postgres
}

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
            DbProvider sourceProvider = GetProviderSetting(settings, "DatabaseProviders:Source");
            DbProvider destProvider = GetProviderSetting(settings, "DatabaseProviders:Destination");

            int batchSize = GetBatchSize(settings);
            int totalPairs = int.Parse(GetRequiredSetting(settings, "totalPairs"));
            bool isProcedure = GetBooleanSetting(settings, "IsProcedure");

            Console.WriteLine($"-- Pipeline Direction: {sourceProvider} -> {destProvider}");
            Logger.Info($"Pipeline Direction: {sourceProvider} -> {destProvider}");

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

                    CopyBatches(
                        sourceProvider,
                        sourceConnectionString,
                        destProvider,
                        destinationConnectionString,
                        batchSize,
                        sourceItems[i],
                        destItems[i]);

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
                    string sourceScript = sourceItems[i];
                    string destScript = destItems[i];

                    Console.WriteLine($"-- Starting Procedure Operation on Pair {i + 1}");
                    Logger.Info($"Starting Procedure Operation on Pair {i + 1}");

                    string jsonResult = ExecuteSourceScriptAsJson(sourceProvider, sourceConnectionString, sourceScript);
                    Logger.Info($"Serialized JSON payload for Pair {i + 1}: {jsonResult}");

                    int processedCount = ExecuteDestinationJsonScript(destProvider, destinationConnectionString, destScript, jsonResult);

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

    private static DbConnection CreateConnection(DbProvider provider, string connectionString)
    {
        return provider switch
        {
            DbProvider.SqlServer => new SqlConnection(connectionString),
            DbProvider.Postgres => new NpgsqlConnection(connectionString),
            _ => throw new NotSupportedException($"Unsupported database provider: {provider}")
        };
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

    public static string ExecuteSourceScriptAsJson(DbProvider provider, string connectionString, string sqlScript)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(sqlScript))
            throw new ArgumentException("SQL script cannot be empty.", nameof(sqlScript));

        string cleanedScript = provider == DbProvider.SqlServer
            ? StripSqlServerGoStatements(sqlScript)
            : sqlScript.Trim();

        var rows = new List<Dictionary<string, object?>>();

        using DbConnection connection = CreateConnection(provider, connectionString);
        using DbCommand command = connection.CreateCommand();
        command.CommandText = cleanedScript;
        command.CommandType = CommandType.Text;

        connection.Open();
        using DbDataReader reader = command.ExecuteReader();

        do
        {
            if (reader.FieldCount == 0)
                continue;

            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    object? val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    if (val is DateTime dt && dt.TimeOfDay == TimeSpan.Zero)
                    {
                        val = dt.ToString("yyyy-MM-dd");
                    }
                    row[reader.GetName(i)] = val;
                }
                rows.Add(row);
            }
        } while (reader.NextResult());

        return JsonSerializer.Serialize(rows);
    }

    public static int ExecuteDestinationJsonScript(
        DbProvider provider,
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

        string cleanedQuery = provider == DbProvider.SqlServer
            ? StripSqlServerGoStatements(destQuery)
            : destQuery.Trim();

        using DbConnection connection = CreateConnection(provider, connectionString);
        connection.Open();

        using DbTransaction transaction = connection.BeginTransaction();
        try
        {
            using DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = cleanedQuery;
            command.CommandType = CommandType.Text;

            BindJsonParameter(provider, command, cleanedQuery, jsonData);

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

    private static void BindJsonParameter(DbProvider provider, DbCommand command, string query, string jsonData)
    {
        if (provider == DbProvider.Postgres)
        {
            if (query.Contains("$1"))
            {
                command.Parameters.Add(new NpgsqlParameter
                {
                    Value = jsonData,
                    NpgsqlDbType = NpgsqlDbType.Text
                });
            }
            else if (Regex.IsMatch(query, @"@JsonData\b", RegexOptions.IgnoreCase))
            {
                command.Parameters.Add(new NpgsqlParameter("JsonData", NpgsqlDbType.Text)
                {
                    Value = jsonData
                });
            }
        }
        else if (provider == DbProvider.SqlServer)
        {
            // Only bind @JsonData if it is used in the script and NOT already declared via T-SQL DECLARE
            bool usesJsonData = Regex.IsMatch(query, @"@JsonData\b", RegexOptions.IgnoreCase);
            bool declaresJsonData = Regex.IsMatch(query, @"\bDECLARE\s+@JsonData\b", RegexOptions.IgnoreCase);

            if (usesJsonData && !declaresJsonData)
            {
                command.Parameters.Add(new SqlParameter("@JsonData", SqlDbType.NVarChar, -1)
                {
                    Value = jsonData
                });
            }

            // If @startTime is referenced in dest.sql without a T-SQL DECLARE, supply it automatically
            bool usesStartTime = Regex.IsMatch(query, @"@startTime\b", RegexOptions.IgnoreCase);
            bool declaresStartTime = Regex.IsMatch(query, @"\bDECLARE\s+@startTime\b", RegexOptions.IgnoreCase);

            if (usesStartTime && !declaresStartTime)
            {
                command.Parameters.Add(new SqlParameter("@startTime", SqlDbType.DateTime2)
                {
                    Value = DateTime.UtcNow
                });
            }
        }
    }

    private static void CopyBatches(
        DbProvider sourceProvider,
        string sourceConnectionString,
        DbProvider destProvider,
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

        using DbConnection sourceConnection = CreateConnection(sourceProvider, sourceConnectionString);
        using DbConnection destinationConnection = CreateConnection(destProvider, destinationConnectionString);
        sourceConnection.Open();
        destinationConnection.Open();

        while (true)
        {
            DataTable batch = ReadSourceBatch(sourceProvider, sourceConnection, sourceQuery, offset, batchSize);
            if (batch.Rows.Count == 0)
            {
                DeleteCheckpoint();
                break;
            }

            int copiedInBatch = InsertDestinationBatch(destProvider, destinationConnection, destinationQuery, batch);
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

    private static DataTable ReadSourceBatch(
        DbProvider provider,
        DbConnection connection,
        string query,
        int offset,
        int batchSize)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = provider == DbProvider.SqlServer ? StripSqlServerGoStatements(query) : query;

        AddGenericParameter(provider, command, "@Offset", offset, typeof(int));
        AddGenericParameter(provider, command, "@BatchSize", batchSize, typeof(int));

        using DbDataReader reader = command.ExecuteReader();
        var batch = new DataTable();
        batch.Load(reader);
        return batch;
    }

    private static int InsertDestinationBatch(
        DbProvider provider,
        DbConnection connection,
        string query,
        DataTable batch)
    {
        bool usePositionalParameters = query.Contains("@p0", StringComparison.OrdinalIgnoreCase);

        using DbTransaction transaction = connection.BeginTransaction();
        try
        {
            int inserted = 0;
            foreach (DataRow row in batch.Rows)
            {
                using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = query;

                for (int columnIndex = 0; columnIndex < batch.Columns.Count; columnIndex++)
                {
                    DataColumn column = batch.Columns[columnIndex];
                    string parameterName = usePositionalParameters ? $"@p{columnIndex}" : $"@{column.ColumnName}";
                    AddGenericParameter(provider, command, parameterName, row[column], column.DataType);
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

    private static void AddGenericParameter(
        DbProvider provider,
        DbCommand command,
        string name,
        object value,
        Type dataType)
    {
        object dbValue = value == DBNull.Value ? DBNull.Value : value;

        if (provider == DbProvider.Postgres && command is NpgsqlCommand npgsqlCmd)
        {
            npgsqlCmd.Parameters.Add(name, GetPostgresType(dataType)).Value = dbValue;
        }
        else if (provider == DbProvider.SqlServer && command is SqlCommand sqlCmd)
        {
            sqlCmd.Parameters.Add(name, GetSqlServerType(dataType)).Value = dbValue;
        }
    }

    private static SqlDbType GetSqlServerType(Type dataType)
    {
        Type type = Nullable.GetUnderlyingType(dataType) ?? dataType;

        return type switch
        {
            _ when type == typeof(bool) => SqlDbType.Bit,
            _ when type == typeof(byte) => SqlDbType.TinyInt,
            _ when type == typeof(short) => SqlDbType.SmallInt,
            _ when type == typeof(int) => SqlDbType.Int,
            _ when type == typeof(long) => SqlDbType.BigInt,
            _ when type == typeof(float) => SqlDbType.Real,
            _ when type == typeof(double) => SqlDbType.Float,
            _ when type == typeof(decimal) => SqlDbType.Decimal,
            _ when type == typeof(Guid) => SqlDbType.UniqueIdentifier,
            _ when type == typeof(DateTime) => SqlDbType.DateTime2,
            _ when type == typeof(DateTimeOffset) => SqlDbType.DateTimeOffset,
            _ when type == typeof(DateOnly) => SqlDbType.Date,
            _ when type == typeof(TimeOnly) => SqlDbType.Time,
            _ when type == typeof(TimeSpan) => SqlDbType.Time,
            _ when type == typeof(byte[]) => SqlDbType.VarBinary,
            _ when type == typeof(string) => SqlDbType.NVarChar,
            _ => throw new NotSupportedException(
                $"Source column type '{type.FullName}' is not supported by the generic SQL Server mapping.")
        };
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

    private static string StripSqlServerGoStatements(string sql)
    {
        return Regex.Replace(
            sql,
            @"^\s*GO\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline).Trim();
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

    private static DbProvider GetProviderSetting(IConfiguration settings, string key)
    {
        string value = GetRequiredSetting(settings, key);
        if (!Enum.TryParse(value, ignoreCase: true, out DbProvider provider))
            throw new InvalidOperationException($"Setting '{key}' must be 'SqlServer' or 'Postgres' in appsettings.json.");

        return provider;
    }

    private sealed record CopyCheckpoint(int NextOffset);
}