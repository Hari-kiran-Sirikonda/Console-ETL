using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Data;

namespace SqlAgentManager;

internal sealed class AuditLogService
{
    private readonly IConfiguration _settings;

    public AuditLogService(IConfiguration settings)
    {
        _settings = settings;
    }

    public void WriteAudit(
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
    AuditDate, ExecutionMode, PairIndex, PairTotal, SourceProvider, DestinationProvider,
    BatchSize, Status, Message, SourceCommandPreview, DestinationCommandPreview,
    RowsAffected, PayloadSizeBytes, DurationMs, CreatedAtUtc
)
VALUES
(
    @AuditDate, @ExecutionMode, @PairIndex, @PairTotal, @SourceProvider, @DestinationProvider,
    @BatchSize, @Status, @Message, @SourceCommandPreview, @DestinationCommandPreview,
    @RowsAffected, @PayloadSizeBytes, @DurationMs, @CreatedAtUtc
);";

        using var connection = new SqlConnection(connectionString);
        connection.Open();

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = DatabaseUtilities.GetCommandTimeoutSeconds(_settings);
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

    public void WriteError(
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
    ErrorDate, ErrorMessage, RootCauseMessage, ExceptionType, RootExceptionType,
    ErrorSource, StackTrace, ErrorDetails, ExtraData, CreatedAtUtc
)
VALUES
(
    @ErrorDate, @ErrorMessage, @RootCauseMessage, @ExceptionType, @RootExceptionType,
    @ErrorSource, @StackTrace, @ErrorDetails, @ExtraData, @CreatedAtUtc
);";

        using var connection = new SqlConnection(connectionString);
        connection.Open();

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = DatabaseUtilities.GetCommandTimeoutSeconds(_settings);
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
}
