using log4net;
using log4net.Config;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Text.Json;
using System.Collections.Generic;
using static System.Net.Mime.MediaTypeNames;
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

            //load the source and destination queries in a list.
            string completeSourceQuery = ReadQuery("source.sql");
            string completeDestQuery = ReadQuery("dest.sql");

            //Here I need to validate the IsProcedure true or not.
            bool isProcedure = GetBooleanSetting(settings, "IsProcedure");
            if (!isProcedure)
            {
                string[] listSourceQueries = SplitAndTrim(completeSourceQuery);
                string[] listDestQueries = SplitAndTrim(completeDestQuery);


                Console.WriteLine($"The Source Queries : {listSourceQueries}");
                Console.WriteLine($"The Destination Queries : {listDestQueries}");

                //Check the count of queries on both files and throw exception to stop the copying.
                if (listSourceQueries.Length != listDestQueries.Length)
                {
                    throw new InvalidOperationException($"The Source and Destination Queries Count Mismatched!");
                }
                else
                {
                    Console.WriteLine("--Source and destination Count Matched Successfully.");
                    Logger.Info("Source and destination count Matched Successfully.");
                }

                //get total pairs
                int totalPairs = int.Parse(GetRequiredSetting(settings, "totalPairs"));
                if (listSourceQueries.Length != totalPairs)
                {
                    Console.WriteLine($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                    Logger.Info($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                    throw new InvalidOperationException($"-- The Source SQL File doesn't have {totalPairs} Queries..!");

                }
                else if (listDestQueries.Length != totalPairs)
                {
                    Console.WriteLine($"-- The Destination SQL File doesn't have {totalPairs} Queries..!");
                    Logger.Info($"-- The Destination SQL File doesn't have {totalPairs} Queries..!");
                    throw new InvalidOperationException($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                }
                else
                {
                    Console.WriteLine($"Total Query Pairs Found : {totalPairs}");
                    Logger.Info($"Total Query Pairs Found : {totalPairs}");
                }

                //Perform copying on each pair
                for (int i = 0; i < totalPairs; i++)
                {
                    Console.WriteLine($"-- Starting the Operation on Pair {i + 1}");
                    Logger.Info($"Starting the Operation on Pair {i + 1}");
                    string sourceQuery = listSourceQueries[i];
                    string destQuery = listDestQueries[i];
                    CopyBatches(sourceConnectionString, destinationConnectionString, batchSize, sourceQuery, destQuery);
                    Console.WriteLine($"-- Successfully copied the data Pair {i + 1}");
                    Logger.Info($"Successfully copied the data Pair {i + 1}");
                }
            }
            else
            {
                Console.WriteLine("--Entered the Procedure Block..!");
                Logger.Info("Entered the Procedure Block.");
                string completeSourceProcedure = ReadQuery("source.sql");
                string completeDestProcedure = ReadQuery("dest.sql");

                string[] listSourceProcedures = SplitAndTrim(completeSourceProcedure);
                string[] listDestProcedures = SplitAndTrim(completeDestProcedure);

                int totalPairs = int.Parse(GetRequiredSetting(settings, "totalPairs"));
                if (listSourceProcedures.Length != totalPairs)
                {
                    Console.WriteLine($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                    Logger.Info($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                    throw new InvalidOperationException($"-- The Source SQL File doesn't have {totalPairs} Queries..!");

                }
                else if (listDestProcedures.Length != totalPairs)
                {
                    Console.WriteLine($"-- The Destination SQL File doesn't have {totalPairs} Queries..!");
                    Logger.Info($"-- The Destination SQL File doesn't have {totalPairs} Queries..!");
                    throw new InvalidOperationException($"-- The Source SQL File doesn't have {totalPairs} Queries..!");
                }
                else
                {
                    Console.WriteLine($"Total Procedure Pairs Found : {totalPairs}");
                    Logger.Info($"Total Procedure Pairs Found : {totalPairs}");
                }

                Console.WriteLine("These are the Source Procedures : ");
                foreach(string procedure in listSourceProcedures)
                {
                    Console.WriteLine($"-- {procedure}");
                }
                Console.WriteLine("These are the Destination Procedures : ");
                foreach (string procedure in listDestProcedures)
                {
                    Console.WriteLine($"-- {procedure}");
                }

                //Perform copying on each pair
                for (int i = 0; i < totalPairs; i++)
                {
                    Console.WriteLine($"-- Starting the Operation on Pair {i + 1}");
                    Logger.Info($"Starting the Operation on Pair {i + 1}");
                    string sourceProcedure = listSourceProcedures[i];
                    string destProcedure = listDestProcedures[i];
                    //DataTable resultTable = ExecuteStoredProcedure(sourceConnectionString, sourceProcedure);
                    Console.WriteLine($"-- Successfully copied the data Pair {i + 1}");
                    Logger.Info($"Successfully copied the data Pair {i + 1}");
                    string jsonResult = ExecuteStoredProcedureAsJson(sourceConnectionString, sourceProcedure);
                    InsertJsonIntoPostgresProcedure(destinationConnectionString, "public.usp_insert_agent_interactions_archive", jsonResult);
                    Console.WriteLine($"-- Successfully Inserted the data Pair {i + 1}");
                    Logger.Info($"Successfully Inserted the data Pair {i + 1}");
                }
            }


            //Logger.Info($"Starting batch copy with a batch size of {batchSize}.");
            //CopyBatches(sourceConnectionString, destinationConnectionString, batchSize);
            //Logger.Info("Batch copy completed successfully.");
            //Console.WriteLine("[Completed]: All available source rows were copied.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Error]: {ex.Message}");
            Logger.Error("Batch copy failed.", ex);
            Environment.ExitCode = 1;
        }
    }

    public static DataTable ExecuteStoredProcedure(string connectionString, string spName)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be null or empty.", nameof(connectionString));
        }

        if (string.IsNullOrWhiteSpace(spName))
        {
            throw new ArgumentException("Stored procedure name cannot be null or empty.", nameof(spName));
        }

        DataTable resultTable = new DataTable();

        using SqlConnection connection = new SqlConnection(connectionString);
        using SqlCommand command = new SqlCommand(spName, connection);
        command.CommandType = CommandType.StoredProcedure;

        connection.Open();
        using SqlDataReader reader = command.ExecuteReader();

        // Loads schema (column names/types) and all rows automatically
        resultTable.Load(reader);

        return resultTable;
    }


    public static string ExecuteStoredProcedureAsJson(string connectionString, string spName)
    {
        var rows = new List<Dictionary<string, object?>>();

        using SqlConnection connection = new SqlConnection(connectionString);
        using SqlCommand command = new SqlCommand(spName, connection);
        command.CommandType = CommandType.StoredProcedure;

        connection.Open();
        using SqlDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(row);
        }

        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
    }

    public static int InsertJsonIntoPostgresProcedure(
        string connectionString,
        string procedureName,
        string jsonData)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(procedureName))
            throw new ArgumentException("Procedure name cannot be empty.", nameof(procedureName));

        if (string.IsNullOrWhiteSpace(jsonData))
            return 0;

        using JsonDocument doc = JsonDocument.Parse(jsonData);

        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return 0;

        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();

        using var transaction = connection.BeginTransaction();

        try
        {
            int insertedCount = 0;

            foreach (JsonElement row in doc.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;

                var values = new List<object>();
                var placeholders = new List<string>();
                int index = 1;

                foreach (JsonProperty prop in row.EnumerateObject())
                {
                    placeholders.Add($"${index++}");
                    values.Add(ConvertJsonElement(prop.Value));
                }

                if (values.Count == 0)
                    continue;

                string sql = $"CALL {procedureName}({string.Join(", ", placeholders)});";

                using var command = new NpgsqlCommand(sql, connection, transaction);
                for (int i = 0; i < values.Count; i++)
                {
                    command.Parameters.AddWithValue(values[i]);
                }

                command.ExecuteNonQuery();
                insertedCount++;
            }

            transaction.Commit();
            return insertedCount;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }

        static object ConvertJsonElement(JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => element.TryGetInt32(out int i) ? (object)i
                                    : element.TryGetInt64(out long l) ? (object)l
                                    : (object)element.GetDecimal(),
                JsonValueKind.String => DateTime.TryParse(element.GetString(), out DateTime dt)
                                    ? (object)DateTime.SpecifyKind(dt, DateTimeKind.Unspecified)
                                    : (object?)element.GetString() ?? DBNull.Value,
                _ => element.GetRawText()
            };
        }
    }

    public static string[] SplitAndTrim(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return Array.Empty<string>();
        }

        // Matches lines like --Job1, --job2, --JOB10 (case-insensitive, allowing leading/trailing spaces)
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