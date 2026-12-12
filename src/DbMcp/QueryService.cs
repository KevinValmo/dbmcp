using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlTypes;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace DbMcp;

/// <summary>The user's answer to a change: commit it, or keep nothing and say why.</summary>
internal readonly record struct Confirmation(bool Commit, string? Reason);

internal sealed class QueryService(ConnectionStore store)
{
    public async Task<JsonObject> TestAsync(string name, CancellationToken cancellationToken)
    {
        var sql = (await store.GetAsync(name, cancellationToken)).Provider == "oracle"
            ? "SELECT 1 AS value FROM DUAL" : "SELECT 1 AS value";
        await QueryAsync(name, sql, null, 1, asCsv: false, cancellationToken);
        return new JsonObject { ["connection"] = name, ["connected"] = true };
    }

    public async Task<(JsonObject Data, string? Csv)> QueryAsync(string name, string sql,
        Dictionary<string, JsonElement>? parameters, int maxRows, bool asCsv, CancellationToken cancellationToken)
    {
        sql = SqlFilter.ValidateQuery(sql);
        if (maxRows is < 1 or > 1000)
            throw new UserFacingException("maxRows must be between 1 and 1000.");
        var boundParameters = new QueryParameters(parameters);
        return await ReadAsync(name, async (provider, connection, transaction, token) =>
        {
            await using var command = CreateCommand(connection, transaction, sql);
            boundParameters.AddTo(command);
            if (command is NpgsqlCommand postgres)
                await PostgresResults.RequestTextFormAsync(postgres, token);
            var reader = await command.ExecuteReaderAsync(token);
            var exhausted = false;
            try
            {
                var csv = asCsv ? new StringBuilder() : null;
                var columns = new JsonArray();
                var bytes = 0;
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    var columnName = reader.GetName(index);
                    if (csv is not null)
                        AppendCsvField(csv, index, columnName, protectFormula: true, ref bytes);
                    else
                        columns.Add((JsonNode)new JsonObject
                        {
                            ["name"] = columnName,
                            ["dataType"] = reader.GetDataTypeName(index)
                        });
                }
                if (csv is not null)
                    AppendCsvLineEnding(csv, ref bytes);
                else
                    bytes = Encoding.UTF8.GetByteCount(columns.ToJsonString());

                var rows = new JsonArray();
                var rowCount = 0;
                var truncated = false;
                while (await reader.ReadAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (rowCount == maxRows) { truncated = true; break; }
                    var row = new JsonArray();
                    for (var index = 0; index < reader.FieldCount; index++)
                    {
                        var (rawValue, value) = ReadCell(reader, index, provider);
                        if (csv is not null)
                            AppendCsvField(csv, index, ToCsvText(value), rawValue is string or char, ref bytes);
                        else
                            row.Add(value);
                    }
                    if (csv is not null)
                        AppendCsvLineEnding(csv, ref bytes);
                    else
                    {
                        bytes += Encoding.UTF8.GetByteCount(row.ToJsonString());
                        EnsureResultSize(bytes);
                        rows.Add((JsonNode)row);
                    }
                    rowCount++;
                }
                exhausted = !truncated;

                var data = new JsonObject { ["connection"] = name };
                if (csv is null)
                {
                    data["columns"] = columns;
                    data["rows"] = rows;
                }
                data["rowCount"] = rowCount;
                data["truncated"] = truncated;
                return (data, csv?.ToString());
            }
            finally
            {
                await CloseReaderAsync(command, reader, exhausted);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Without <paramref name="table"/>, the tables and views the account can see; with it, the columns and keys of one.
    /// dbmcp's own catalog queries, in the same read-only transaction as a query.
    /// </summary>
    public Task<JsonObject> DescribeAsync(string name, string? schema, string? table, CancellationToken cancellationToken)
    {
        if (schema is { Length: 0 or > 256 } || table is { Length: 0 or > 256 })
            throw new UserFacingException("schema and table, when given, take 1-256 characters.");
        return ReadAsync(name, (provider, connection, transaction, token) =>
        {
            var catalog = new SchemaReader(provider, connection, transaction, token);
            return table is null ? catalog.ListAsync(name, schema) : catalog.DescribeAsync(name, schema, table);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="read"/> with the connection's provider in the read-only mode of its database, in a
    /// transaction that is always rolled back, within 30 seconds.
    /// </summary>
    private async Task<T> ReadAsync<T>(string name,
        Func<string, DbConnection, DbTransaction, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        var profile = await store.GetAsync(name, cancellationToken);
        await using var connection = ConnectionFactory.Create(profile, store.Unprotect(profile));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await connection.OpenAsync(token);
        await using var transaction = connection is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await connection.BeginTransactionAsync(token);
        try
        {
            var readOnlyCommand = profile.Provider switch
            {
                "sqlite" => "PRAGMA query_only = ON",
                "postgresql" => "SET TRANSACTION READ ONLY",
                "oracle" => "SET TRANSACTION READ ONLY",
                _ => null
            };
            if (readOnlyCommand is not null)
            {
                await using var setup = CreateCommand(connection, transaction, readOnlyCommand);
                await setup.ExecuteNonQueryAsync(token);
            }
            return await read(profile.Provider, connection, transaction, token);
        }
        catch (InvalidOperationException exception) when (exception.Source == "Microsoft.Data.Sqlite")
        {
            throw new UserFacingException(
                "SQLite could not execute the command. Supply a value for every SQL parameter, including explicit nulls, and check connection settings.");
        }
        finally
        {
            // No query transaction is ever committed, including failures and cancellations.
            await transaction.RollbackAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Runs one change in a transaction, then asks <paramref name="confirm"/> with the number of affected rows and
    /// commits only on a yes. The change is made but not committed while the user decides, so its locks are held.
    /// </summary>
    public async Task<JsonObject> ChangeAsync(string name, string sql, Dictionary<string, JsonElement>? parameters,
        Func<int, CancellationToken, Task<Confirmation>> confirm, CancellationToken cancellationToken)
    {
        sql = SqlFilter.ValidateChange(sql);
        var boundParameters = new QueryParameters(parameters);
        var profile = await store.GetAsync(name, cancellationToken);
        if (!profile.AllowWrites)
            throw new UserFacingException($"Connection '{name}' does not allow writes. Only the user can allow them, " +
                "by configuring it again with allowWrites=true and overwrite=true.");
        // The filter removes a final ';', which Oracle refuses. SQL Server requires one after MERGE (error 10713), so it
        // gets it back, on a line of its own in case the statement ends with a -- comment.
        if (profile.Provider == "sqlserver")
            sql += "\n;";
        await using var connection = ConnectionFactory.Create(profile, store.Unprotect(profile), writable: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
        var decided = false;
        try
        {
            int rowsAffected;
            await using (var command = CreateCommand(connection, transaction, sql))
            {
                boundParameters.AddTo(command);
                rowsAffected = await command.ExecuteNonQueryAsync(timeout.Token);
            }
            var confirmation = await confirm(rowsAffected, cancellationToken);
            var result = new JsonObject { ["connection"] = name, ["rowsAffected"] = rowsAffected };
            if (confirmation.Commit)
            {
                // A failed commit is reported as it is: no rollback after it, the transaction's disposal ends it.
                decided = true;
                await transaction.CommitAsync(CancellationToken.None);
            }
            result["committed"] = confirmation.Commit;
            if (!confirmation.Commit)
                result["reason"] = confirmation.Reason;
            return result;
        }
        catch (InvalidOperationException exception) when (exception.Source == "Microsoft.Data.Sqlite")
        {
            throw new UserFacingException(
                "SQLite could not execute the command. Supply a value for every SQL parameter, including explicit nulls, and check connection settings.");
        }
        finally
        {
            // Declined, failed or cancelled: nothing is kept.
            if (!decided)
                await transaction.RollbackAsync(CancellationToken.None);
        }
    }

    // ODP.NET's InitialLONGFetchSize setter finds an OracleCommand property by reflection: keep the
    // public properties when the app is trimmed (Native AOT), or the setter throws NullReferenceException.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OracleCommand))]
    internal static DbCommand CreateCommand(DbConnection connection, DbTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = 30;
        if (command is OracleCommand oracle)
        {
            oracle.BindByName = true;
            // Read LONG columns (e.g. ALL_VIEWS.TEXT) whole: with the default of 0 ODP.NET can only
            // fetch them when the query also selects a ROWID or primary key.
            oracle.InitialLONGFetchSize = -1;
        }
        return command;
    }

    // Closing a reader with unread rows makes SqlClient, Npgsql and ODP.NET fetch and discard all of
    // them, which on a large table can take far longer than the query itself. Cancel the command
    // first: the rows already read are the result, so errors from the cancelled command are expected.
    // SQLite discards the rest cheaply and needs no cancellation.
    internal static async Task CloseReaderAsync(DbCommand command, DbDataReader reader, bool exhausted)
    {
        var cancel = !exhausted && command is not SqliteCommand;
        if (cancel)
        {
            try { command.Cancel(); }
            catch (DbException) { }
        }
        try
        {
            await reader.DisposeAsync();
        }
        catch (Exception exception) when (cancel && exception is DbException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The value of a cell and its JSON form. An error names the column and says what to convert it to in SQL, in the
    /// provider's own terms.
    /// </summary>
    private static (object Value, JsonNode? Json) ReadCell(DbDataReader reader, int index, string provider)
    {
        object value;
        try
        {
            value = reader.GetValue(index);
        }
        catch (Exception exception) when (exception is InvalidCastException or OverflowException or NotSupportedException)
        {
            throw new UserFacingException($"{Column(reader, index)} holds a value with no .NET equivalent" + provider switch
            {
                "oracle" => ", such as an Oracle NUMBER with more than 28 significant digits. Use ROUND or CAST in SQL.",
                "postgresql" => ", such as a numeric with more than 28 significant digits, a numeric NaN or infinity, " +
                    "or an interval with months. " + CastAdvice(provider),
                "sqlserver" => ", such as a decimal with more than 28 significant digits. " + CastAdvice(provider),
                _ => ". " + CastAdvice(provider)
            });
        }
        catch (FileNotFoundException)
        {
            // SqlClient loads the assembly of a CLR user-defined type to read its values; dbmcp does not ship them.
            throw new UserFacingException($"{Column(reader, index)} has a CLR user-defined type, " +
                "such as SQL Server hierarchyid, geometry or geography. Convert it in SQL, for example with ToString() or STAsText().");
        }
        // ODP.NET reads object types and collections (VARRAY, nested tables) only into classes mapped to them (ORA-50071).
        catch (InvalidOperationException) when (reader is OracleDataReader && reader.GetDataTypeName(index) is "Object" or "Array")
        {
            throw new UserFacingException($"{Column(reader, index)} has an Oracle object or collection type, which dbmcp " +
                "cannot read. Select its attributes, for example t.column.attribute, or its elements with TABLE(t.column).");
        }
        // ODP.NET reads SPARSE vectors through reflection-based JSON, which Native AOT leaves out.
        catch (InvalidOperationException) when (reader is OracleDataReader &&
            reader.GetDataTypeName(index).StartsWith("VECTOR", StringComparison.Ordinal))
        {
            throw new UserFacingException($"{Column(reader, index)} has an Oracle vector that dbmcp cannot read, " +
                "such as a SPARSE vector. Convert it in SQL with FROM_VECTOR(column).");
        }
        try
        {
            return (value, ToJsonValue(value));
        }
        catch (UnsupportedResultTypeException exception)
        {
            throw new UserFacingException(
                $"{Column(reader, index)} holds a value of the .NET type '{exception.TypeName}', which has no JSON form. " +
                CastAdvice(provider));
        }
    }

    private static string Column(DbDataReader reader, int index) => $"Column {index + 1} ('{reader.GetName(index)}')";

    private static string CastAdvice(string provider) => provider switch
    {
        "postgresql" => "Cast it to text in SQL, for example with column::text.",
        "sqlserver" => "Convert it in SQL, for example with CAST(column AS nvarchar(max)).",
        "oracle" => "Convert it in SQL, for example with TO_CHAR(column) or JSON_SERIALIZE.",
        _ => "Cast it to text in SQL, for example with CAST(column AS TEXT)."
    };

    // JSON text for people: in a CSV cell, an array of strings keeps its accented letters and symbols as they are.
    private static readonly JsonSerializerOptions CsvJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static string? ToCsvText(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value?.ToJsonString(CsvJson);

    private static void AppendCsvField(StringBuilder csv, int index, string? text, bool protectFormula, ref int bytes)
    {
        if (index != 0)
        {
            csv.Append(',');
            bytes++;
        }
        if (text is null)
            return;

        if (protectFormula && LooksLikeSpreadsheetFormula(text))
            text = "'" + text;

        if (text.AsSpan().IndexOfAny(",\"\r\n") >= 0)
        {
            text = text.Replace("\"", "\"\"", StringComparison.Ordinal);
            csv.Append('"').Append(text).Append('"');
            bytes += 2;
        }
        else
            csv.Append(text);

        bytes += Encoding.UTF8.GetByteCount(text);
        EnsureResultSize(bytes);
    }

    private static bool LooksLikeSpreadsheetFormula(string text)
    {
        if (text.Length > 0 && text[0] is '\t' or '\r' or '\n')
            return true;
        var trimmed = text.AsSpan().TrimStart();
        return !trimmed.IsEmpty &&
            trimmed[0] is '=' or '+' or '-' or '@' or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20';
    }

    private static void AppendCsvLineEnding(StringBuilder csv, ref int bytes)
    {
        csv.Append("\r\n");
        bytes += 2;
        EnsureResultSize(bytes);
    }

    private static void EnsureResultSize(int bytes)
    {
        if (bytes > 1_000_000)
            throw new UserFacingException("Result exceeds the 1 MB data limit. Select fewer or smaller columns.");
    }

    internal static JsonNode? ToJsonValue(object? value) => value switch
    {
        null or DBNull => null,
        string text when text.Length <= 262144 => JsonValue.Create(text),
        string => throw new UserFacingException("A result cell exceeds the 256 KiB character limit."),
        char character => JsonValue.Create(character.ToString()),
        bool boolean => JsonValue.Create(boolean),
        byte number => JsonValue.Create(number),
        sbyte number => JsonValue.Create(number),
        short number => JsonValue.Create(number),
        ushort number => JsonValue.Create(number),
        int number => JsonValue.Create(number),
        uint number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        ulong number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        float number when float.IsFinite(number) => JsonValue.Create(number),
        double number when double.IsFinite(number) => JsonValue.Create(number),
        float or double => throw new UserFacingException("Non-finite floating point values cannot be returned as JSON numbers."),
        byte[] binary when binary.Length <= 262144 => JsonValue.Create(Convert.ToBase64String(binary)),
        byte[] => throw new UserFacingException("A binary result cell exceeds 256 KiB."),
        DateTime date => JsonValue.Create(date.ToString("O", CultureInfo.InvariantCulture)),
        DateTimeOffset date => JsonValue.Create(date.ToString("O", CultureInfo.InvariantCulture)),
        DateOnly date => JsonValue.Create(date.ToString("O", CultureInfo.InvariantCulture)),
        TimeOnly time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
        TimeSpan time => JsonValue.Create(time.ToString("c", CultureInfo.InvariantCulture)),
        Guid guid => JsonValue.Create(guid.ToString()),
        // PostgreSQL arrays, and Oracle vectors: arrays of the values above, with null for a NULL element.
        Array array => ToJsonArray(array),
        // SQL Server 2025 vectors, whose text form SqlClient cannot give under Native AOT.
        SqlVector<float> vector => vector.IsNull ? null : ToJsonArray(vector.Memory.ToArray()),
        _ => throw new UnsupportedResultTypeException(value.GetType())
    };

    /// <summary>
    /// The .NET types that <see cref="ToJsonValue"/> turns into JSON values, which keep their shape: the others are
    /// arrays, or have no JSON form.
    /// </summary>
    internal static bool IsJsonScalar(Type type) => JsonScalarTypes.Contains(type);

    private static readonly HashSet<Type> JsonScalarTypes =
    [
        typeof(string), typeof(char), typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort),
        typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(decimal), typeof(float), typeof(double),
        typeof(byte[]), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan),
        typeof(Guid)
    ];

    /// <summary>
    /// A JSON array of the converted elements. A multidimensional array, which PostgreSQL keeps rectangular, becomes
    /// nested arrays; lower bounds other than 1 are lost, as they are in Npgsql. The whole cell has the 256 KiB limit,
    /// checked as the elements are converted, so that a huge array fails fast.
    /// </summary>
    private static JsonArray ToJsonArray(Array array)
    {
        const int limit = 262144;
        // Each element takes at least one character and a comma: a larger array cannot fit.
        if (array.Length > limit / 2)
            throw new UserFacingException("A result cell exceeds the 256 KiB character limit.");
        // Row-major order, for multidimensional arrays too: the last index changes fastest.
        var elements = array.GetEnumerator();
        var length = 0;
        var json = Dimension(0);
        if (json.ToJsonString(CsvJson).Length > limit)
            throw new UserFacingException("A result cell exceeds the 256 KiB character limit.");
        return json;

        JsonArray Dimension(int dimension)
        {
            var items = new JsonArray();
            length += 2;
            for (var index = 0; index < array.GetLength(dimension); index++)
            {
                JsonNode? item;
                if (dimension < array.Rank - 1)
                    item = Dimension(dimension + 1);
                else
                {
                    elements.MoveNext();
                    item = ToJsonValue(elements.Current);
                    // At least the characters of the element, quotes included: the exact count comes at the end.
                    length += item switch
                    {
                        null => 4,
                        JsonValue scalar when scalar.TryGetValue<string>(out var text) => text.Length + 2,
                        JsonArray => 0,
                        _ => 1
                    };
                }
                length++;
                if (length > limit)
                    throw new UserFacingException("A result cell exceeds the 256 KiB character limit.");
                items.Add(item);
            }
            return items;
        }
    }

    /// <summary>A value whose .NET type has no JSON form; the caller names the column.</summary>
    internal sealed class UnsupportedResultTypeException(Type type) : Exception($"Unsupported result type '{Name(type)}'.")
    {
        public string TypeName { get; } = Name(type);

        // NpgsqlRange`1 reads as NpgsqlRange.
        private static string Name(Type type) => type.Name.Split('`')[0];
    }

    private sealed class QueryParameters
    {
        private readonly Dictionary<string, (DbType Type, object Value)> values = new(StringComparer.Ordinal);

        public QueryParameters(Dictionary<string, JsonElement>? parameters)
        {
            if (parameters is null) return;
            if (parameters.Count > 100)
                throw new UserFacingException("At most 100 parameters are allowed.");
            foreach (var (name, value) in parameters)
            {
                if (name.Length is < 1 or > 64 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
                    name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
                    throw new UserFacingException("Parameter names must be ASCII identifiers without @ or : prefixes.");
                values.Add(name, value.ValueKind switch
                {
                    JsonValueKind.Null => (DbType.String, DBNull.Value),
                    JsonValueKind.String => (DbType.String, value.GetString()!),
                    JsonValueKind.True => (DbType.Boolean, true),
                    JsonValueKind.False => (DbType.Boolean, false),
                    JsonValueKind.Number when value.TryGetInt64(out var number) => (DbType.Int64, number),
                    JsonValueKind.Number when value.TryGetDecimal(out var number) => (DbType.Decimal, number),
                    _ => throw new UserFacingException("Parameter values must be strings, booleans, null or decimal-range numbers.")
                });
            }
        }

        public void AddTo(DbCommand command)
        {
            foreach (var (name, value) in values)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = command is OracleCommand ? name : "@" + name;
                parameter.DbType = value.Type;
                parameter.Value = value.Value;
                command.Parameters.Add(parameter);
            }
        }
    }
}
