using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace DbMcp;

internal static class ConnectionFactory
{
    public static bool IsProvider(string? provider) =>
        provider is "sqlserver" or "postgresql" or "sqlite" or "oracle";

    /// <param name="writable">
    /// Only for execute: SQL Server without ApplicationIntent=ReadOnly, which can route to a read-only replica,
    /// and the SQLite file opened for writing. It is still never created.
    /// </param>
    public static string Normalize(string provider, string connectionString, bool writable = false)
    {
        if (!IsProvider(provider))
            throw new UserFacingException("Provider must be sqlserver, postgresql, sqlite or oracle.");
        if (string.IsNullOrWhiteSpace(connectionString) || connectionString.Length > 16384)
            throw new UserFacingException("A connection string of at most 16384 characters is required.");
        try
        {
            return provider switch
            {
                "sqlserver" => new SqlConnectionStringBuilder(connectionString)
                {
                    ApplicationIntent = writable ? ApplicationIntent.ReadWrite : ApplicationIntent.ReadOnly,
                    PersistSecurityInfo = false,
                    Enlist = false,
                    Pooling = false,
                    ConnectTimeout = 15
                }.ConnectionString,
                "postgresql" => new NpgsqlConnectionStringBuilder(connectionString)
                {
                    Enlist = false,
                    Pooling = false,
                    Timeout = 15,
                    CommandTimeout = 30,
                    PersistSecurityInfo = false,
                    // Arrays such as int[] come back as int?[], which hold NULL elements instead of failing on them.
                    ArrayNullabilityMode = ArrayNullabilityMode.Always
                }.ConnectionString,
                "oracle" => NormalizeOracle(connectionString),
                _ => NormalizeSqlite(connectionString, writable)
            };
        }
        // Unknown keywords throw ArgumentException; bad values throw FormatException (SqlClient, SQLite)
        // or OracleException (ODP.NET validates while parsing, before any connection is opened).
        catch (Exception exception) when (exception is ArgumentException or FormatException or OracleException)
        {
            throw new UserFacingException($"Invalid {provider} connection string. Check the provider's syntax.");
        }
    }

    public static DbConnection Create(ConnectionProfile profile, string savedConnectionString, bool writable = false)
    {
        var connectionString = Normalize(profile.Provider, savedConnectionString, writable);
        return profile.Provider switch
        {
            "sqlserver" => new SqlConnection(connectionString),
            "postgresql" => new NpgsqlConnection(connectionString),
            "sqlite" => new SqliteConnection(connectionString),
            "oracle" => new OracleConnection(connectionString),
            _ => throw new UserFacingException("Unsupported configured provider.")
        };
    }

    private static string NormalizeSqlite(string connectionString, bool writable)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) || !Path.IsPathFullyQualified(builder.DataSource) ||
            builder.DataSource.Contains("file:", StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException("SQLite requires an absolute path to an existing database file, not a URI.");
        builder.Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly;
        builder.Cache = SqliteCacheMode.Private;
        builder.Pooling = false;
        builder.DefaultTimeout = 30;
        return builder.ConnectionString;
    }

    private static string NormalizeOracle(string connectionString)
    {
        var builder = new OracleConnectionStringBuilder(connectionString)
        {
            Pooling = false
        };
        builder["Connection Timeout"] = 15;
        return builder.ConnectionString;
    }
}
