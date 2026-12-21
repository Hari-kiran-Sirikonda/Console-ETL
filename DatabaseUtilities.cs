using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace SqlAgentManager;

internal static class DatabaseUtilities
{
    public static DbConnection CreateConnection(DbProvider provider, string connectionString)
    {
        return provider switch
        {
            DbProvider.SqlServer => new SqlConnection(connectionString),
            DbProvider.Postgres => new NpgsqlConnection(connectionString),
            _ => throw new NotSupportedException($"Unsupported database provider: {provider}")
        };
    }

    public static void ApplyCommandTimeout(DbCommand command, IConfiguration settings)
    {
        command.CommandTimeout = GetCommandTimeoutSeconds(settings);
    }

    public static int GetCommandTimeoutSeconds(IConfiguration settings)
    {
        return int.TryParse(settings["DatabaseCommandTimeoutSeconds"], out int timeout) && timeout > 0
            ? timeout
            : 300;
    }

    public static string StripSqlServerGoStatements(string sql)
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
            return [];

        const string pattern = @"^\s*--job\d+\s*$";
        return Regex.Split(input, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline)
            .Select(query => query.Trim())
            .Where(query => !string.IsNullOrWhiteSpace(query))
            .ToArray();
    }
}
