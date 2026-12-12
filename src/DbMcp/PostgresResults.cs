using System.Data;
using Npgsql;
using Npgsql.PostgresTypes;

namespace DbMcp;

/// <summary>
/// PostgreSQL columns with no JSON form are read in PostgreSQL's own text form, the one psql shows: the types of
/// extensions, such as pgvector's vector, which Npgsql cannot read, and the types that Npgsql returns as .NET objects
/// with no JSON equivalent, such as inet, ranges, tsvector, geometric types, bit strings and hstore.
/// </summary>
internal static class PostgresResults
{
    /// <summary>
    /// Describes the query without running it (Parse and Describe: one more round trip), then asks PostgreSQL for the
    /// text form of the columns with no JSON form. The other columns are read as before, and keep their JSON shape.
    /// </summary>
    public static async Task RequestTextFormAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        bool[] text;
        await using (var schema = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken))
        {
            text = new bool[schema.FieldCount];
            for (var index = 0; index < text.Length; index++)
                text[index] = !HasJsonForm(schema, index);
        }
        if (Array.IndexOf(text, true) >= 0)
            command.UnknownResultTypeList = text;
    }

    private static bool HasJsonForm(NpgsqlDataReader schema, int index)
    {
        Type type;
        try
        {
            type = schema.GetFieldType(index);
        }
        // A type that Npgsql cannot read, such as pgvector's vector or a table's row type.
        catch (Exception exception) when (exception is InvalidCastException or NotSupportedException)
        {
            return false;
        }
        // Npgsql reports every array as System.Array, whatever its elements: their type decides.
        if (type == typeof(Array))
            return schema.GetPostgresType(index) is PostgresArrayType array && ElementHasJsonForm(array.Element);
        return QueryService.IsJsonScalar(type);
    }

    private static bool ElementHasJsonForm(PostgresType element)
    {
        while (element is PostgresDomainType domain)
            element = domain.BaseType;
        return element is PostgresEnumType || ArrayElementHasJsonForm(element.Namespace, element.InternalName);
    }

    /// <summary>
    /// Whether Npgsql reads the arrays of this element type as arrays of values with a JSON form. Enums aside, which
    /// Npgsql reads as strings: the arrays of any other type are read as text.
    /// </summary>
    internal static bool ArrayElementHasJsonForm(string schema, string internalName) =>
        schema == "pg_catalog" ? JsonArrayElements.Contains(internalName) : internalName == "citext";

    // Built-in types that Npgsql reads as types of QueryService.ToJsonValue.
    private static readonly HashSet<string> JsonArrayElements = new(StringComparer.Ordinal)
    {
        "bool", "int2", "int4", "int8", "float4", "float8", "numeric", "money", "oid", "xid", "xid8", "cid",
        "text", "varchar", "bpchar", "char", "name", "json", "jsonb", "jsonpath", "xml", "uuid", "bytea",
        "date", "time", "timetz", "timestamp", "timestamptz", "interval"
    };
}
