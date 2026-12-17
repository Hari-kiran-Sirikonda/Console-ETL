using log4net;
using log4net.Config;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClassLibrary1;
using System.Diagnostics;

namespace SqlAgentManager;

internal enum DbProvider
{
    SqlServer,
    Postgres
}

internal static class Program
{
    private static IConfiguration settings = LoadSettings();
    private static string auditConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Audit");
    private static string errorLogConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Error");
    private static readonly ILog Logger = LogManager.GetLogger(typeof(Program));
    private static readonly HttpClient EmailHttpClient = new();
    private static readonly string InputDirectory = Path.Combine(AppContext.BaseDirectory, "Input");
    private static readonly string CheckpointPath = Path.Combine(AppContext.BaseDirectory, "copy-checkpoint.json");
    //private static int totalPairsInserted = 0;
    //private static int totalPairsFailed = 0;
    public static string[] emailRecievers = ["hsirikonda@voxai.com"];

    private static void Main()
    {
        try
        {
            Class1 obj = new Class1();
            ConfigureLogging(settings);

            //sendMailAsync(emailRecievers, emailSubject, emailbody).GetAwaiter().GetResult();

            string sourceConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Source");
            string destinationConnectionString = GetRequiredSetting(settings, "ConnectionStrings:Destination");
            DbProvider sourceProvider = GetProviderSetting(settings, "DatabaseProviders:Source");
            DbProvider destProvider = GetProviderSetting(settings, "DatabaseProviders:Destination");

            int batchSize = GetBatchSize(settings);
            int totalPairs = int.Parse(GetRequiredSetting(settings, "totalPairs"));
            bool isProcedure = GetBooleanSetting(settings, "IsProcedure");

            Console.WriteLine($"-- Pipeline Direction: {sourceProvider} -> {destProvider}");
            Logger.Info($"Pipeline Direction: {sourceProvider} -> {destProvider}");

            string configurationSourceQuery = obj.configurationSourceSql;
            string[] sourceItems = obj.sourceQueriesList;
            string[] destItems = obj.destinationQueriesList;

            if (!isProcedure)
            {
                //IsProcedure = false
                ValidatePairs(sourceItems, destItems, totalPairs);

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
                //IsProcedure = true
                Console.WriteLine("-- Entered the Procedure Block..!");
                Logger.Info("Entered the Procedure Block.");
                //totalPairsInserted = 0;
                //totalPairsFailed = 0;

                Console.WriteLine("Executing the Configuration Table's ETL.");
                Logger.Info("Executing the Configuration Table's ETL.");

                var configWatch = Stopwatch.StartNew();
                string jsonResult = ExecuteSourceScriptAsJsonConfigTables(sourceProvider, sourceConnectionString, configurationSourceQuery);
                Logger.Info($"Read the data for Configuration ETL : {jsonResult}");
                Console.WriteLine($"Read the data for Configuration ETL");

                object[] insertedResult = ExecuteDestinationJsonInsertsConfigTables(destProvider, destinationConnectionString, jsonResult);
                Logger.Info($"Total Inserted Rows : {insertedResult[0]}");
                Console.WriteLine($"Total Inserted Rows : {insertedResult[0]}");

                configWatch.Stop();
                long timeTakenConfigMs = configWatch.ElapsedMilliseconds;

                WriteAudit(
                        connectionString: auditConnectionString,
                        executionMode: "ProcedureJson",
                        sourceProvider: sourceProvider.ToString(),
                        destinationProvider: destProvider.ToString(),
                        status: "Succeeded",
                        message: $"Inserted Configurations successfully.",
                        pairIndex: 0,
                        pairTotal: sourceItems.Length,
                        batchSize: batchSize,
                        durationMs: timeTakenConfigMs,
                        sourceCommandPreview: configurationSourceQuery,
                        payloadSizeBytes: System.Text.Encoding.UTF8.GetByteCount(jsonResult ?? string.Empty));

                if ((sourceItems.Length != totalPairs) || (destItems.Length != totalPairs))
                    throw new InvalidOperationException($"The Source and Total ETLs count mistached, expected {totalPairs} pairs.");

                sendMailAsync(emailRecievers, "Configuration Completed Status", $"All the Configuration Table ETL's are successfully executed {insertedResult[1]}").GetAwaiter().GetResult();

                for (int i = 0; i < sourceItems.Length; i++)
                {
                    Console.WriteLine($"-- Starting Procedure Operation on Pair {i + 1}");
                    Logger.Info($"Starting Procedure Operation on Pair {i + 1}");
                    var ETLWatch = Stopwatch.StartNew();

                    string sourceScript = sourceItems[i];
                    string destScript = destItems[i];

                    string result = ExecuteSourceScriptAsJson(
                        sourceProvider,
                        sourceConnectionString,
                        sourceScript);
                    Logger.Info($"Json Result : {result}");

                    ExecuteDestinationJsonScript(
                        destProvider,
                        destinationConnectionString,
                        destScript,
                        result);

                    ETLWatch.Stop();
                    long timeTakenETLMs = ETLWatch.ElapsedMilliseconds;

                    Console.WriteLine($"-- Inserted Pair {i + 1} successfully.");
                    Logger.Info($"Inserted Pair {i + 1} successfully.");
                    //totalPairsInserted += 1;
                    WriteAudit(
                        connectionString: auditConnectionString,
                        executionMode: "ProcedureJson",
                        sourceProvider: sourceProvider.ToString(),
                        destinationProvider: destProvider.ToString(),
                        status: "Succeeded",
                        message: $"Inserted Pair {i + 1} successfully.",
                        pairIndex: i + 1,
                        pairTotal: sourceItems.Length,
                        batchSize: batchSize,
                        durationMs: timeTakenETLMs,
                        sourceCommandPreview: sourceScript,
                        destinationCommandPreview: destScript,
                        payloadSizeBytes: System.Text.Encoding.UTF8.GetByteCount(result ?? string.Empty));
                }
                sendMailAsync(emailRecievers, "Batch Completion Mail", "All the ETLs have been Executed Successfully.").GetAwaiter().GetResult();
            }

            Console.WriteLine("[Completed]: All operations finished successfully.");
            Logger.Info("All operations finished successfully.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Error]: {ex.Message}");
            Logger.Error("Operation failed.", ex);
            WriteError(
                connectionString: errorLogConnectionString,
                errorMessage: ex.Message,
                rootCauseMessage: ex.GetBaseException().Message,
                exceptionType: ex.GetType().FullName,
                rootExceptionType: ex.GetBaseException().GetType().FullName,
                errorSource: ex.Source,
                stackTrace: ex.StackTrace,
                errorDetails: ex.ToString());
            sendMailAsync(emailRecievers, "Error Email", $"{ex.Message}").GetAwaiter().GetResult();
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

    // Returns only array of arrays.
    public static string ExecuteSourceScriptAsJson(DbProvider provider, string connectionString, string sqlScript)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(sqlScript))
            throw new ArgumentException("SQL script cannot be empty.", nameof(sqlScript));

        string cleanedScript = provider == DbProvider.SqlServer
            ? StripSqlServerGoStatements(sqlScript)
            : sqlScript.Trim();

        var allRows = new List<Dictionary<string, object?>>();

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
                allRows.Add(row);
            }

        } while (reader.NextResult());

        return JsonSerializer.Serialize(allRows);
    }

    // Returns array of single-key dictionaries: [ { "destTableName1": [rows] }, { "destTableName2": [rows] } ]
    public static string ExecuteSourceScriptAsJsonConfigTables(DbProvider provider, string connectionString, string sqlScript)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(sqlScript))
            throw new ArgumentException("SQL script cannot be empty.", nameof(sqlScript));

        string cleanedScript = provider == DbProvider.SqlServer
            ? StripSqlServerGoStatements(sqlScript)
            : sqlScript.Trim();

        var allResultSets = new List<Dictionary<string, List<Dictionary<string, object?>>>>();

        using DbConnection connection = CreateConnection(provider, connectionString);
        using DbCommand command = connection.CreateCommand();
        command.CommandText = cleanedScript;
        command.CommandType = CommandType.Text;

        connection.Open();
        using DbDataReader reader = command.ExecuteReader();

        int resultSetIndex = 0;

        do
        {
            if (reader.FieldCount == 0)
                continue;

            resultSetIndex++;
            var currentTableRows = new List<Dictionary<string, object?>>();
            string? destTableName = null;

            int tableNameOrdinal = -1;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (string.Equals(reader.GetName(i), "TableName", StringComparison.OrdinalIgnoreCase))
                {
                    tableNameOrdinal = i;
                    break;
                }
            }

            if (tableNameOrdinal == -1)
                throw new InvalidOperationException($"Result set #{resultSetIndex} is missing the required 'TableName' column.");

            while (reader.Read())
            {
                if (destTableName == null && !reader.IsDBNull(tableNameOrdinal))
                {
                    destTableName = reader.GetValue(tableNameOrdinal)?.ToString()?.Trim();
                }

                var row = new Dictionary<string, object?>(reader.FieldCount - 1);

                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (i == tableNameOrdinal)
                        continue;

                    object? val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    if (val is DateTime dt && dt.TimeOfDay == TimeSpan.Zero)
                    {
                        val = dt.ToString("yyyy-MM-dd");
                    }
                    row[reader.GetName(i)] = val;
                }

                currentTableRows.Add(row);
            }

            if (currentTableRows.Count == 0)
                continue;

            if (string.IsNullOrWhiteSpace(destTableName))
                throw new InvalidOperationException($"Result set #{resultSetIndex} returned {currentTableRows.Count} rows, but 'TableName' was NULL or empty.");

            allResultSets.Add(new Dictionary<string, List<Dictionary<string, object?>>>
            {
                [destTableName] = currentTableRows
            });

        } while (reader.NextResult());

        return JsonSerializer.Serialize(allResultSets);
    }

    public static object [] ExecuteDestinationJsonInsertsConfigTables(
    DbProvider provider,
    string connectionString,
    string jsonPayload,
    int logInterval = 500,
    int? batchSize = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));

        if (string.IsNullOrWhiteSpace(jsonPayload))
            throw new ArgumentException("JSON payload cannot be empty.", nameof(jsonPayload));

        int effectiveBatchSize = ResolveBatchSize(batchSize);

        // Expected shape: [ { "adm.BusinessUnit": [ { ... }, ... ] }, ... ]
        var tableBlocks = JsonSerializer.Deserialize<List<Dictionary<string, List<Dictionary<string, JsonElement>>>>>(jsonPayload)
            ?? throw new InvalidOperationException("Failed to deserialize JSON payload into table blocks.");

        int totalInsertedRows = 0;
        List<string> completedEtls = new List<string>();

        using DbConnection connection = CreateConnection(provider, connectionString);
        connection.Open();

        using DbTransaction transaction = connection.BeginTransaction();

        try
        {
            for (int blockIndex = 0; blockIndex < tableBlocks.Count; blockIndex++)
            {
                var block = tableBlocks[blockIndex];

                foreach (var (rawTableName, rows) in block)
                {
                    if (string.IsNullOrWhiteSpace(rawTableName) || rows == null || rows.Count == 0)
                        continue;

                    string destTable = FormatTableName(provider, rawTableName);

                    var columns = new List<string>();
                    var seenColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var row in rows)
                    {
                        foreach (string col in row.Keys)
                        {
                            if (!string.Equals(col, "TableName", StringComparison.OrdinalIgnoreCase) && seenColumns.Add(col))
                            {
                                columns.Add(col);
                            }
                        }
                    }

                    if (columns.Count == 0)
                        continue;

                    // Delete existing records from the destination table before inserting new ones
                    int deletedRows = DeleteAllRows(connection, transaction, destTable);
                    Console.WriteLine($"[Table {blockIndex + 1}/{tableBlocks.Count}] Deleted {deletedRows} existing rows from {destTable}.");
                    Logger.Info($"[Table {blockIndex + 1}/{tableBlocks.Count}] Deleted {deletedRows} existing rows from {destTable}.");

                    Console.WriteLine($"[Table {blockIndex + 1}/{tableBlocks.Count}] Starting bulk insert into {destTable} ({rows.Count} rows, BatchSize: {effectiveBatchSize})...");
                    Logger.Info($"[Table {blockIndex + 1}/{tableBlocks.Count}] Starting bulk insert into {destTable} ({rows.Count} rows, BatchSize: {effectiveBatchSize})...");

                    bool hasIdentityColumn = false;
                    if (provider == DbProvider.SqlServer)
                    {
                        hasIdentityColumn = TableHasIdentityColumn(connection, transaction, rawTableName);
                    }

                    var destinationTypes = GetDestinationColumnTypes(connection, transaction, provider, rawTableName);

                    int tableInsertedRows = 0;
                    int rowsSinceLastLog = 0;

                    if (provider == DbProvider.SqlServer && connection is SqlConnection sqlConn && transaction is SqlTransaction sqlTx)
                    {
                        DataTable batchTable = CreateBatchDataTable(destTable, columns);

                        SqlBulkCopyOptions copyOptions = hasIdentityColumn
                            ? SqlBulkCopyOptions.KeepIdentity
                            : SqlBulkCopyOptions.Default;

                        using var bulkCopy = new SqlBulkCopy(sqlConn, copyOptions, sqlTx)
                        {
                            DestinationTableName = destTable,
                            BatchSize = effectiveBatchSize,
                            BulkCopyTimeout = 0
                        };

                        foreach (string col in columns)
                        {
                            bulkCopy.ColumnMappings.Add(col, col);
                        }

                        int batchStartIndex = 0;

                        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
                        {
                            DataRow dr = batchTable.NewRow();
                            var row = rows[rowIndex];

                            for (int i = 0; i < columns.Count; i++)
                            {
                                destinationTypes.TryGetValue(columns[i], out string? destinationType);
                                object? dbValue = row.TryGetValue(columns[i], out JsonElement elem)
                                    ? ConvertJsonElement(elem, provider, destinationType)
                                    : DBNull.Value;

                                dr[i] = dbValue ?? DBNull.Value;
                            }

                            batchTable.Rows.Add(dr);

                            bool isBatchFull = batchTable.Rows.Count >= effectiveBatchSize;
                            bool isLastRow = rowIndex == rows.Count - 1;

                            if (isBatchFull || isLastRow)
                            {
                                int currentBatchCount = batchTable.Rows.Count;
                                try
                                {
                                    bulkCopy.WriteToServer(batchTable);
                                    tableInsertedRows += currentBatchCount;
                                    totalInsertedRows += currentBatchCount;
                                    rowsSinceLastLog += currentBatchCount;

                                    if (logInterval > 0 && rowsSinceLastLog >= logInterval && tableInsertedRows < rows.Count)
                                    {
                                        Console.WriteLine($"  -> {destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows})");
                                        Logger.Info($"{destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows})");
                                        rowsSinceLastLog = 0;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(
                                        $"Failed bulk inserting batch [{batchStartIndex}..{rowIndex}] ({currentBatchCount} rows) into {destTable} (Table rows copied so far: {tableInsertedRows}).",
                                        ex);
                                    throw new InvalidOperationException(
                                        $"Failed bulk inserting batch [{batchStartIndex}..{rowIndex}] into {destTable} | Error: {ex.Message}",
                                        ex);
                                }

                                batchTable.Clear();
                                batchStartIndex = rowIndex + 1;
                            }
                        }
                    }
                    else
                    {
                        string insertSql = BuildInsertSql(provider, destTable, columns);

                        using DbCommand cmd = connection.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.CommandText = insertSql;
                        cmd.CommandType = CommandType.Text;

                        var parameters = new DbParameter[columns.Count];
                        for (int i = 0; i < columns.Count; i++)
                        {
                            DbParameter param = cmd.CreateParameter();
                            param.ParameterName = $"@p{i}";
                            cmd.Parameters.Add(param);
                            parameters[i] = param;
                        }

                        int batchCount = 0;
                        int batchStartIndex = 0;

                        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
                        {
                            var row = rows[rowIndex];

                            for (int i = 0; i < columns.Count; i++)
                            {
                                destinationTypes.TryGetValue(columns[i], out string? destinationType);
                                object? dbValue = row.TryGetValue(columns[i], out JsonElement elem)
                                    ? ConvertJsonElement(elem, provider, destinationType)
                                    : DBNull.Value;

                                parameters[i].ResetDbType();
                                parameters[i].Value = dbValue ?? DBNull.Value;
                            }

                            try
                            {
                                int affected = cmd.ExecuteNonQuery();
                                tableInsertedRows += affected;
                                totalInsertedRows += affected;
                                rowsSinceLastLog += affected;
                                batchCount++;

                                if (batchCount >= effectiveBatchSize || rowIndex == rows.Count - 1)
                                {
                                    if (logInterval > 0 && rowsSinceLastLog >= logInterval && tableInsertedRows < rows.Count)
                                    {
                                        Console.WriteLine($"  -> {destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows})");
                                        Logger.Info($"{destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows})");
                                        rowsSinceLastLog = 0;
                                    }

                                    batchCount = 0;
                                    batchStartIndex = rowIndex + 1;
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(
                                    $"Failed inserting into {destTable} at row index {rowIndex} in batch starting at {batchStartIndex} (Table rows copied so far: {tableInsertedRows}).",
                                    ex);
                                throw new InvalidOperationException(
                                    $"Failed inserting into {destTable} at row index {rowIndex}. SQL: {insertSql} | Error: {ex.Message}",
                                    ex);
                            }
                        }
                    }

                    Console.WriteLine($"[Table {blockIndex + 1}/{tableBlocks.Count}] Completed {destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows}).");
                    Logger.Info($"[Table {blockIndex + 1}/{tableBlocks.Count}] Completed {destTable}: {tableInsertedRows}/{rows.Count} rows copied (Total: {totalInsertedRows}).");
                    completedEtls.Add($"{destTable}");
                }
            }

            transaction.Commit();
            Logger.Info($"Transaction committed. Total rows copied across all tables: {totalInsertedRows}.");
            return new object[] { totalInsertedRows, completedEtls};
        }
        catch
        {
            try
            {
                transaction.Rollback();
                Logger.Warn("Transaction rolled back due to an error.");
            }
            catch
            {
                // Preserve the original insert exception if rollback also fails
            }
            throw;
        }
    }

    private static int DeleteAllRows(DbConnection connection, DbTransaction transaction, string formattedTableName)
    {
        using DbCommand deleteCmd = connection.CreateCommand();
        deleteCmd.Transaction = transaction;
        deleteCmd.CommandText = $"DELETE FROM {formattedTableName};";
        deleteCmd.CommandType = CommandType.Text;
        deleteCmd.CommandTimeout = 0;
        return deleteCmd.ExecuteNonQuery();
    }

    private static int ResolveBatchSize(int? overrideBatchSize)
    {
        if (overrideBatchSize.HasValue && overrideBatchSize.Value > 0)
            return overrideBatchSize.Value;

        try
        {
            IConfiguration config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .Build();

            if (int.TryParse(config["BatchSize"], out int configuredBatchSize) && configuredBatchSize > 0)
                return configuredBatchSize;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not read BatchSize from appsettings.json; falling back to 5000. Reason: {ex.Message}");
        }

        return 5000;
    }

    private static DataTable CreateBatchDataTable(string tableName, List<string> columns)
    {
        var table = new DataTable(tableName);
        foreach (string col in columns)
        {
            table.Columns.Add(col, typeof(object));
        }
        return table;
    }

    private static bool TableHasIdentityColumn(DbConnection connection, DbTransaction transaction, string rawTableName)
    {
        using DbCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
            SELECT COUNT(1)
            FROM sys.columns
            WHERE object_id = OBJECT_ID(@TableName)
              AND is_identity = 1;";

        DbParameter param = cmd.CreateParameter();
        param.ParameterName = "@TableName";
        param.Value = rawTableName;
        cmd.Parameters.Add(param);

        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static Dictionary<string, string> GetDestinationColumnTypes(
        DbConnection connection,
        DbTransaction transaction,
        DbProvider provider,
        string rawTableName)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;

        if (provider == DbProvider.SqlServer)
        {
            command.CommandText = @"
                SELECT c.name, TYPE_NAME(c.user_type_id)
                FROM sys.columns c
                WHERE c.object_id = OBJECT_ID(@TableName);";

            DbParameter tableParameter = command.CreateParameter();
            tableParameter.ParameterName = "@TableName";
            tableParameter.Value = rawTableName;
            command.Parameters.Add(tableParameter);
        }
        else
        {
            string normalized = rawTableName.Replace("[", "").Replace("]", "").Replace("\"", "").Trim();
            string[] parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string tableSchema = parts.Length > 1 ? parts[^2] : "public";
            string tableName = parts[^1];

            command.CommandText = @"
                SELECT column_name, data_type
                FROM information_schema.columns
                WHERE table_schema = @SchemaName
                  AND table_name = @TableName;";

            DbParameter schemaParameter = command.CreateParameter();
            schemaParameter.ParameterName = "@SchemaName";
            schemaParameter.Value = tableSchema;
            command.Parameters.Add(schemaParameter);

            DbParameter tableParameter = command.CreateParameter();
            tableParameter.ParameterName = "@TableName";
            tableParameter.Value = tableName;
            command.Parameters.Add(tableParameter);
        }

        using DbDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private static void ExecuteNonQueryCommand(DbConnection connection, DbTransaction transaction, string sql)
    {
        using DbCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;
        cmd.ExecuteNonQuery();
    }

    private static string FormatTableName(DbProvider provider, string rawTableName)
    {
        string normalized = rawTableName.Replace("[", "").Replace("]", "").Trim();
        string[] parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return provider == DbProvider.SqlServer
            ? string.Join(".", parts.Select(p => $"[{p.Replace("]", "]]")}]"))
            : string.Join(".", parts.Select(p => $"\"{p.Replace("\"", "\"\"")}\""));
    }

    private static string BuildInsertSql(DbProvider provider, string destTable, List<string> columns)
    {
        var colList = new StringBuilder();
        var paramList = new StringBuilder();

        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                colList.Append(", ");
                paramList.Append(", ");
            }

            string cleanCol = columns[i].Replace("[", "").Replace("]", "").Trim();
            colList.Append(provider == DbProvider.SqlServer
                ? $"[{cleanCol.Replace("]", "]]")}]"
                : $"\"{cleanCol.Replace("\"", "\"\"")}\"");

            paramList.Append($"@p{i}");
        }

        return $"INSERT INTO {destTable} ({colList}) VALUES ({paramList});";
    }

    private static object? ConvertJsonElement(JsonElement element, DbProvider provider, string? destinationType = null)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return DBNull.Value;

        if (element.ValueKind == JsonValueKind.True)
            return true;

        if (element.ValueKind == JsonValueKind.False)
            return false;

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out int i32)) return i32;
            if (element.TryGetInt64(out long i64)) return i64;
            if (element.TryGetDecimal(out decimal dec)) return dec;
            return element.GetDouble();
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            string? str = element.GetString();
            if (str == null)
                return DBNull.Value;

            string normalizedDestinationType = destinationType?.Trim().ToLowerInvariant() ?? string.Empty;

            bool isTextDestination = normalizedDestinationType is
                "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" or
                "character varying" or "character" or "citext";

            if (isTextDestination)
                return str;

            if (Guid.TryParse(str, out Guid guidVal))
                return guidVal;

            if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                if (provider == DbProvider.Postgres && dt.Kind == DateTimeKind.Unspecified)
                {
                    return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                }
                return dt;
            }

            return str;
        }

        return element.GetRawText();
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
            bool usesJsonData = Regex.IsMatch(query, @"@JsonData\b", RegexOptions.IgnoreCase);
            bool declaresJsonData = Regex.IsMatch(query, @"\bDECLARE\s+@JsonData\b", RegexOptions.IgnoreCase);

            if (usesJsonData && !declaresJsonData)
            {
                command.Parameters.Add(new SqlParameter("@JsonData", SqlDbType.NVarChar, -1)
                {
                    Value = jsonData
                });
            }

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
        command.CommandTimeout = GetDatabaseCommandTimeoutSeconds(settings);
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
        using DbCommand command = connection.CreateCommand();
        command.CommandTimeout = GetDatabaseCommandTimeoutSeconds(settings);
        command.Transaction = transaction;
        command.CommandText = query;

        try
        {
            int inserted = 0;
            foreach (DataRow row in batch.Rows)
            {
                for (int columnIndex = 0; columnIndex < batch.Columns.Count; columnIndex++)
                {
                    DataColumn column = batch.Columns[columnIndex];
                    string parameterName = usePositionalParameters ? $"@p{columnIndex}" : $"@{column.ColumnName}";
                    SetGenericParameter(provider, command, parameterName, row[column], column.DataType);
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

    private static void SetGenericParameter(
        DbProvider provider,
        DbCommand command,
        string name,
        object value,
        Type dataType)
    {
        object dbValue = value == DBNull.Value ? DBNull.Value : value;

        if (command.Parameters.Contains(name))
        {
            command.Parameters[name].Value = dbValue;
            return;
        }

        AddGenericParameter(provider, command, name, dbValue, dataType);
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
        Dictionary<string, string?> dotEnvValues = LoadDotEnvValues();

        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: !File.Exists(configPath), reloadOnChange: false)
            .AddInMemoryCollection(dotEnvValues)
            .AddEnvironmentVariables();

        return builder.Build();
    }

    private static Dictionary<string, string?> LoadDotEnvValues()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? dotEnvPath = FindDotEnvPath();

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
            {
                string configurationKey = key.Replace("__", ":", StringComparison.Ordinal);
                values[configurationKey] = value;
            }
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

        return candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(File.Exists);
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

    private static int GetDatabaseCommandTimeoutSeconds(IConfiguration settings)
    {
        int timeout = int.TryParse(settings["DatabaseCommandTimeoutSeconds"], out int parsedTimeout) && parsedTimeout > 0
            ? parsedTimeout
            : 300;

        return timeout;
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

    private static void WriteAudit(
    string connectionString,
    string? executionMode,
    string? sourceProvider,
    string? destinationProvider,
    string status,
    string message,
    int? pairIndex = null,
    int? pairTotal = null,
    int? batchSize = null,
    string? sourceCommandPreview = null,
    string? destinationCommandPreview = null,
    long? rowsAffected = null,
    long? payloadSizeBytes = null,
    long? durationMs = null)
    {
        const string sql = @"
    INSERT INTO dbo.EtlAuditLog
    (
        AuditDate,
        ExecutionMode,
        PairIndex,
        PairTotal,
        SourceProvider,
        DestinationProvider,
        BatchSize,
        Status,
        Message,
        SourceCommandPreview,
        DestinationCommandPreview,
        RowsAffected,
        PayloadSizeBytes,
        DurationMs,
        CreatedAtUtc
    )
    VALUES
    (
        @AuditDate,
        @ExecutionMode,
        @PairIndex,
        @PairTotal,
        @SourceProvider,
        @DestinationProvider,
        @BatchSize,
        @Status,
        @Message,
        @SourceCommandPreview,
        @DestinationCommandPreview,
        @RowsAffected,
        @PayloadSizeBytes,
        @DurationMs,
        @CreatedAtUtc
    );";

        using var connection = new SqlConnection(connectionString);
        connection.Open();

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = GetDatabaseCommandTimeoutSeconds(settings);
        command.Parameters.Add("@AuditDate", SqlDbType.DateTime).Value = DateTime.Now;
        command.Parameters.Add("@ExecutionMode", SqlDbType.VarChar, 20).Value = (object?)executionMode ?? "Unknown";
        command.Parameters.Add("@PairIndex", SqlDbType.Int).Value = (object?)pairIndex ?? DBNull.Value;
        command.Parameters.Add("@PairTotal", SqlDbType.Int).Value = (object?)pairTotal ?? DBNull.Value;
        command.Parameters.Add("@SourceProvider", SqlDbType.VarChar, 50).Value = (object?)sourceProvider ?? "Unknown";
        command.Parameters.Add("@DestinationProvider", SqlDbType.VarChar, 50).Value = (object?)destinationProvider ?? "Unknown";
        command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = (object?)batchSize ?? DBNull.Value;
        command.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = status;
        command.Parameters.Add("@Message", SqlDbType.NVarChar, 500).Value = message;
        command.Parameters.Add("@SourceCommandPreview", SqlDbType.NVarChar, -1).Value = (object?)sourceCommandPreview ?? DBNull.Value;
        command.Parameters.Add("@DestinationCommandPreview", SqlDbType.NVarChar, -1).Value = (object?)destinationCommandPreview ?? DBNull.Value;
        command.Parameters.Add("@RowsAffected", SqlDbType.BigInt).Value = (object?)rowsAffected ?? DBNull.Value;
        command.Parameters.Add("@PayloadSizeBytes", SqlDbType.BigInt).Value = (object?)payloadSizeBytes ?? DBNull.Value;
        command.Parameters.Add("@DurationMs", SqlDbType.BigInt).Value = (object?)durationMs ?? DBNull.Value;
        command.Parameters.Add("@CreatedAtUtc", SqlDbType.DateTime2).Value = DateTime.UtcNow;

        int inserted = command.ExecuteNonQuery();
        Console.WriteLine($"{inserted} audit row(s) inserted.");
    }

    private static void WriteError(
    string connectionString,
    string errorMessage,
    string? rootCauseMessage = null,
    string? exceptionType = null,
    string? rootExceptionType = null,
    string? errorSource = null,
    string? stackTrace = null,
    string? errorDetails = null,
    string? extraData = null)
    {
        const string sql = @"
            INSERT INTO dbo.EtlErrorLog
            (
                ErrorDate,
                ErrorMessage,
                RootCauseMessage,
                ExceptionType,
                RootExceptionType,
                ErrorSource,
                StackTrace,
                ErrorDetails,
                ExtraData,
                CreatedAtUtc
            )
            VALUES
            (
                @ErrorDate,
                @ErrorMessage,
                @RootCauseMessage,
                @ExceptionType,
                @RootExceptionType,
                @ErrorSource,
                @StackTrace,
                @ErrorDetails,
                @ExtraData,
                @CreatedAtUtc
            );";

        using var connection = new SqlConnection(connectionString);
        connection.Open();

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = GetDatabaseCommandTimeoutSeconds(settings);
        command.Parameters.Add("@ErrorDate", SqlDbType.DateTime).Value = DateTime.Now;
        command.Parameters.Add("@ErrorMessage", SqlDbType.NVarChar, 2000).Value = errorMessage;
        command.Parameters.Add("@RootCauseMessage", SqlDbType.NVarChar, 2000).Value = (object?)rootCauseMessage ?? DBNull.Value;
        command.Parameters.Add("@ExceptionType", SqlDbType.NVarChar, 255).Value = (object?)exceptionType ?? DBNull.Value;
        command.Parameters.Add("@RootExceptionType", SqlDbType.NVarChar, 255).Value = (object?)rootExceptionType ?? DBNull.Value;
        command.Parameters.Add("@ErrorSource", SqlDbType.NVarChar, 255).Value = (object?)errorSource ?? DBNull.Value;
        command.Parameters.Add("@StackTrace", SqlDbType.NVarChar, -1).Value = (object?)stackTrace ?? DBNull.Value;
        command.Parameters.Add("@ErrorDetails", SqlDbType.NVarChar, -1).Value = (object?)errorDetails ?? DBNull.Value;
        command.Parameters.Add("@ExtraData", SqlDbType.NVarChar, -1).Value = (object?)extraData ?? DBNull.Value;
        command.Parameters.Add("@CreatedAtUtc", SqlDbType.DateTime2).Value = DateTime.UtcNow;

        int inserted = command.ExecuteNonQuery();
        Console.WriteLine($"{inserted} error row(s) inserted.");
    }

    private static async Task sendMailAsync(string[] emailRecievers, string subject, string body)
    {
        var emailClient = new EmailServiceClient(EmailHttpClient, settings);
        try
        {
            var message = new EmailMessageRequest(
                To: emailRecievers,
                Subject: subject,
                Text: body);

            string responseJson = await emailClient.SendMailAsync(message);
            Console.WriteLine(responseJson);
        }
        catch (EmailServiceException ex)
        {
            Console.Error.WriteLine($"[{ex.Code}] {ex.Message}");
        }
    }
}