using Xunit;

namespace DbMcp.Tests;

// A test against a real PostgreSQL server, which CI does not have: it runs only when DBMCP_TEST_POSTGRES holds the
// connection string of an account that can read, such as one of a pgvector/pgvector:pg18 container.
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "DBMCP_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to the connection string of a PostgreSQL database.";
    }
}
