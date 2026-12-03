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

    public static string Normalize(string provider, string connectionString)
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
                    ApplicationIntent = ApplicationIntent.ReadOnly,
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
                    PersistSecurityInfo = false
                }.ConnectionString,
                "oracle" => NormalizeOracle(connectionString),
                _ => NormalizeSqlite(connectionString)
            };
        }
        // Unknown keywords throw ArgumentException; bad values throw FormatException (SqlClient, SQLite)
        // or OracleException (ODP.NET validates while parsing, before any connection is opened).
        catch (Exception exception) when (exception is ArgumentException or FormatException or OracleException)
        {
            throw new UserFacingException($"Invalid {provider} connection string. Check the provider's syntax.");
        }
    }

    public static DbConnection Create(ConnectionProfile profile, string savedConnectionString)
    {
        var connectionString = Normalize(profile.Provider, savedConnectionString);
        return profile.Provider switch
        {
            "sqlserver" => new SqlConnection(connectionString),
            "postgresql" => new NpgsqlConnection(connectionString),
            "sqlite" => new SqliteConnection(connectionString),
            "oracle" => new OracleConnection(connectionString),
            _ => throw new UserFacingException("Unsupported configured provider.")
        };
    }

    private static string NormalizeSqlite(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) || !Path.IsPathFullyQualified(builder.DataSource) ||
            builder.DataSource.Contains("file:", StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException("SQLite requires an absolute path to an existing database file, not a URI.");
        builder.Mode = SqliteOpenMode.ReadOnly;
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
