using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlTypes;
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
    public void ToJsonValue_ArrayWithNullElements_IsJsonArrayWithNulls()
    {
        Assert.Equal("""["dotnet",null,"=cmd","a,b \u0022q\u0022"]""",
            QueryService.ToJsonValue(new[] { "dotnet", null, "=cmd", "a,b \"q\"" })!.ToJsonString());
        Assert.Equal("[1,null,3]", QueryService.ToJsonValue(new int?[] { 1, null, 3 })!.ToJsonString());
        Assert.Equal("""["6f9619ff-8b86-d011-b42d-00c04fc964ff",null]""",
            QueryService.ToJsonValue(new Guid?[] { Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), null })!.ToJsonString());
        Assert.Equal("[null]", QueryService.ToJsonValue(new int?[] { null })!.ToJsonString());
        Assert.Equal("[]", QueryService.ToJsonValue(Array.Empty<string>())!.ToJsonString());
    }

    [Fact]
    public void ToJsonValue_ArrayElements_KeepTheShapeOfTheirScalars()
    {
        var node = QueryService.ToJsonValue(new object?[]
        {
            12.50m, 12345678901234567890.123m, true, 1.5f, 0.25d, (short)-2, 4294967295u,
            new DateTime(2026, 12, 12, 9, 30, 0, DateTimeKind.Utc), new DateOnly(2026, 1, 2),
            TimeSpan.Parse("1.02:03:04.5"), new byte[] { 0xde, 0xad }, DBNull.Value
        })!;
        Assert.Equal("""[12.50,12345678901234567890.123,true,1.5,0.25,-2,4294967295,""" +
            "\"2026-12-12T09:30:00.0000000Z\",\"2026-01-02\",\"1.02:03:04.5000000\",\"3q0=\",null]", node.ToJsonString());
    }

    [Fact]
    public void ToJsonValue_MultidimensionalArray_IsNestedArrays()
    {
        Assert.Equal("[[1,2],[3,null]]", QueryService.ToJsonValue(new int?[,] { { 1, 2 }, { 3, null } })!.ToJsonString());
        Assert.Equal("""[[["a"],["b"]],[["c"],[null]]]""",
            QueryService.ToJsonValue(new string?[,,] { { { "a" }, { "b" } }, { { "c" }, { null } } })!.ToJsonString());
        Assert.Equal("[[1,2,3]]", QueryService.ToJsonValue(new int?[,] { { 1, 2, 3 } })!.ToJsonString());
    }

    [Fact]
    public void ToJsonValue_Binary_StaysBase64AndBinaryArraysHoldBase64()
    {
        Assert.Equal("3q2+7w==", QueryService.ToJsonValue(new byte[] { 0xde, 0xad, 0xbe, 0xef })!.GetValue<string>());
        Assert.Equal("""["3q2+7w==",null]""",
            QueryService.ToCsvText(QueryService.ToJsonValue(new[] { new byte[] { 0xde, 0xad, 0xbe, 0xef }, null })));
    }

    [Fact]
    public void ToJsonValue_ArrayOverCellLimit_IsRejected()
    {
        var exception = Assert.Throws<UserFacingException>(() =>
            QueryService.ToJsonValue(new[] { new string('x', 131072), new string('y', 131072) }));
        Assert.Contains("256 KiB", exception.Message);
        Assert.Throws<UserFacingException>(() => QueryService.ToJsonValue(new double?[] { 1, double.NaN }));
    }

    [Fact]
    public void ToJsonValue_LongArray_FailsBeforeConvertingEveryElement()
    {
        // 131,071 ones take 262,143 characters, within the limit; one more cannot fit.
        Assert.Equal(262143, QueryService.ToJsonValue(Enumerable.Repeat((int?)1, 131071).ToArray())!.ToJsonString().Length);
        Assert.Throws<UserFacingException>(() => QueryService.ToJsonValue(Enumerable.Repeat((int?)1, 131072).ToArray()));
        Assert.Throws<UserFacingException>(() => QueryService.ToJsonValue(new int?[5_000_000]));
        Assert.Throws<UserFacingException>(() => QueryService.ToJsonValue(new int?[400, 400]));
        // Nulls take four characters each: 60,000 of them are over the limit, found while converting.
        Assert.Throws<UserFacingException>(() => QueryService.ToJsonValue(new string?[60_000]));
    }

    [Fact]
    public void ToJsonValue_Vectors_AreArraysOfNumbers()
    {
        // SQL Server 2025 vector, and Oracle VECTOR, which ODP.NET reads as float[] or double[].
        Assert.Equal("[1,2.5,-3]", QueryService.ToJsonValue(new SqlVector<float>(new float[] { 1, 2.5f, -3 }))!.ToJsonString());
        Assert.Equal("[1,2.5,-3]", QueryService.ToJsonValue(new double[] { 1, 2.5, -3 })!.ToJsonString());
        Assert.Equal("[0.1]", QueryService.ToCsvText(QueryService.ToJsonValue(new float[] { 0.1f })));
    }

    [Fact]
    public void ToJsonValue_TypeWithoutJsonForm_IsReportedByType()
    {
        var exception = Assert.Throws<QueryService.UnsupportedResultTypeException>(() =>
            QueryService.ToJsonValue(IPAddress.Parse("192.168.1.10")));
        Assert.Equal("IPAddress", exception.TypeName);
        Assert.Equal("List", Assert.Throws<QueryService.UnsupportedResultTypeException>(() =>
            QueryService.ToJsonValue(new List<int>())).TypeName);
        Assert.Throws<QueryService.UnsupportedResultTypeException>(() =>
            QueryService.ToJsonValue(new object[] { 1, IPAddress.Parse("192.168.1.10") }));
    }

    [Theory]
    [InlineData(typeof(string), "a")]
    [InlineData(typeof(char), 'a')]
    [InlineData(typeof(bool), true)]
    [InlineData(typeof(byte), (byte)1)]
    [InlineData(typeof(sbyte), (sbyte)1)]
    [InlineData(typeof(short), (short)1)]
    [InlineData(typeof(ushort), (ushort)1)]
    [InlineData(typeof(int), 1)]
    [InlineData(typeof(uint), 1u)]
    [InlineData(typeof(long), 1L)]
    [InlineData(typeof(ulong), 1ul)]
    [InlineData(typeof(float), 1f)]
    [InlineData(typeof(double), 1d)]
    [InlineData(typeof(byte[]), new byte[] { 1 })]
    public void IsJsonScalar_EveryScalarType_ConvertsToAJsonValue(Type type, object value)
    {
        Assert.True(QueryService.IsJsonScalar(type));
        Assert.IsAssignableFrom<JsonValue>(QueryService.ToJsonValue(value));
    }

    [Fact]
    public void IsJsonScalar_ScalarsWithoutInlineData_ConvertToJsonValues()
    {
        foreach (var value in new object[] { 1m, DateTime.UnixEpoch, DateTimeOffset.UnixEpoch, DateOnly.MinValue,
                     TimeOnly.MinValue, TimeSpan.Zero, Guid.Empty })
        {
            Assert.True(QueryService.IsJsonScalar(value.GetType()));
            Assert.IsAssignableFrom<JsonValue>(QueryService.ToJsonValue(value));
        }
        foreach (var type in new[] { typeof(Array), typeof(int?[]), typeof(string[]), typeof(object), typeof(object[]),
                     typeof(IPAddress), typeof(System.Collections.BitArray), typeof(Dictionary<string, string>) })
            Assert.False(QueryService.IsJsonScalar(type), type.Name);
    }

    [Fact]
    public void ToCsvText_Array_IsReadableJsonText()
    {
        Assert.Equal("""["caffè","<b>&","a,b \"q\"",null]""",
            QueryService.ToCsvText(QueryService.ToJsonValue(new[] { "caffè", "<b>&", "a,b \"q\"", null })));
        Assert.Equal("[[1,2],[3,null]]", QueryService.ToCsvText(QueryService.ToJsonValue(new int?[,] { { 1, 2 }, { 3, null } })));
        Assert.Equal("""["line\nbreak"]""", QueryService.ToCsvText(QueryService.ToJsonValue(new[] { "line\nbreak" })));
        Assert.Null(QueryService.ToCsvText(QueryService.ToJsonValue(DBNull.Value)));
    }

    [Theory]
    [InlineData("pg_catalog", "int4", true)]
    [InlineData("pg_catalog", "text", true)]
    [InlineData("pg_catalog", "uuid", true)]
    [InlineData("pg_catalog", "timestamptz", true)]
    [InlineData("pg_catalog", "jsonb", true)]
    [InlineData("public", "citext", true)]
    [InlineData("pg_catalog", "inet", false)]
    [InlineData("pg_catalog", "int4range", false)]
    [InlineData("pg_catalog", "tsvector", false)]
    [InlineData("pg_catalog", "record", false)]
    [InlineData("public", "vector", false)]
    [InlineData("public", "int4", false)]
    public void ArrayElementHasJsonForm_OnlyKnownBuiltInTypes(string schema, string name, bool expected) =>
        Assert.Equal(expected, PostgresResults.ArrayElementHasJsonForm(schema, name));

    [Fact]
    public void Normalize_Postgres_ReturnsArraysWithNullableElements()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionFactory.Normalize("postgresql", "Host=localhost;Database=app"));
        Assert.Equal(ArrayNullabilityMode.Always, builder.ArrayNullabilityMode);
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
