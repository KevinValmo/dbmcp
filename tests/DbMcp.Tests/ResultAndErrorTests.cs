using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace DbMcp.Tests;

public sealed class ResultAndErrorTests
{
    [Theory]
    [InlineData((sbyte)-5, "-5", "-5")]
    [InlineData((ushort)65535, "65535", "65535")]
    [InlineData(4294967295u, "4294967295", "4294967295")]
    [InlineData(18446744073709551615ul, "18446744073709551615", "18446744073709551615")]
    [InlineData('r', "\"r\"", "r")]
    public void ToJsonValue_UnsignedIntegersAndChar_AreScalars(object value, string json, string csv)
    {
        var node = QueryService.ToJsonValue(value);
        Assert.Equal(json, node!.ToJsonString());
        Assert.Equal(csv, QueryService.ToCsvText(node));
    }

    [Fact]
    public void DescribeError_Sqlite_ReportsCodesWithoutMessage()
    {
        var description = DatabaseTools.DescribeError(new SqliteException("secret message", 8, 1032));
        Assert.Equal("SqliteException, SQLite error 8 (extended 1032)", description);
    }

    [Fact]
    public void DescribeError_Postgres_ReportsSqlStateWithoutMessage()
    {
        var description = DatabaseTools.DescribeError(
            new PostgresException("secret message", "ERROR", "ERROR", "42P01"));
        Assert.Equal("PostgresException, SQLSTATE 42P01", description);
    }

    [Fact]
    public void DescribeError_NetworkFailure_ReportsSocketError()
    {
        var description = DatabaseTools.DescribeError(new NpgsqlException("secret message",
            new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal("NpgsqlException, SocketException ConnectionRefused", description);
    }
}
