using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace DbMcp;

/// <summary>
/// The schema as each database's catalog describes it: the tables and views the account can see, and the columns and
/// keys of one of them. Only the SQL written here runs, with the names as parameters, in the caller's read-only
/// transaction. The schema is the owner on Oracle and main on SQLite.
/// </summary>
internal sealed class SchemaReader(string provider, DbConnection connection, DbTransaction transaction, CancellationToken token)
{
    public const int MaxObjects = 1000;

    private readonly record struct DatabaseObject(string Schema, string Name, string Type);

    public async Task<JsonObject> ListAsync(string connectionName, string? schema)
    {
        var objects = await FindAsync(schema, null, MaxObjects + 1);
        var schemas = new JsonArray();
        foreach (var group in objects.Take(MaxObjects).GroupBy(o => o.Schema, StringComparer.Ordinal))
            schemas.Add((JsonNode)new JsonObject
            {
                ["name"] = group.Key,
                ["tables"] = Names(group.Where(o => o.Type == "table").Select(o => o.Name)),
                ["views"] = Names(group.Where(o => o.Type == "view").Select(o => o.Name))
            });
        return new JsonObject
        {
            ["connection"] = connectionName,
            ["schemas"] = schemas,
            ["truncated"] = objects.Count > MaxObjects
        };
    }

    public async Task<JsonObject> DescribeAsync(string connectionName, string? schema, string table)
    {
        var found = await ResolveAsync(schema, table);
        // schema.table in one argument, when no object has that whole name.
        if (found is null && schema is null && table.IndexOf('.') is var dot and > 0 && dot < table.Length - 1)
            found = await ResolveAsync(table[..dot], table[(dot + 1)..]);
        var (objectSchema, objectName, objectType) = found ?? throw new UserFacingException(
            $"No table or view named '{table}'{(schema is null ? "" : $" in schema '{schema}'")} that this account can see. " +
            "Call describe without table to list them.");

        var columns = new JsonArray();
        await ReadAsync(ColumnsSql, objectSchema, objectName, record =>
        {
            var column = new JsonObject
            {
                ["name"] = Text(record, 0),
                ["type"] = Text(record, 1),
                ["nullable"] = Flag(record, 2)
            };
            if (Text(record, 3)?.Trim() is { Length: > 0 } defaultValue)
                column["default"] = defaultValue;
            if (Flag(record, 4))
                column["identity"] = true;
            columns.Add((JsonNode)column);
        });

        var primaryKey = new JsonArray();
        await ReadAsync(PrimaryKeySql, objectSchema, objectName, record => primaryKey.Add((JsonNode?)Text(record, 0)));

        // One row per column of a foreign key, in order: the rows of a key are consecutive.
        var foreignKeys = new JsonArray();
        string? lastKey = null;
        await ReadAsync(ForeignKeysSql, objectSchema, objectName, record =>
        {
            var key = Text(record, 0);
            if (key != lastKey || foreignKeys.Count == 0)
            {
                lastKey = key;
                var foreignKey = new JsonObject();
                if (Text(record, 1) is { } constraintName)
                    foreignKey["name"] = constraintName;
                foreignKey["columns"] = new JsonArray();
                foreignKey["references"] = new JsonObject
                {
                    ["schema"] = Text(record, 3),
                    ["table"] = Text(record, 4),
                    ["columns"] = new JsonArray()
                };
                foreignKeys.Add((JsonNode)foreignKey);
            }
            var current = foreignKeys[^1]!;
            current["columns"]!.AsArray().Add((JsonNode?)Text(record, 2));
            current["references"]!["columns"]!.AsArray().Add((JsonNode?)Text(record, 5));
        });

        return new JsonObject
        {
            ["connection"] = connectionName,
            ["schema"] = objectSchema,
            ["name"] = objectName,
            ["type"] = objectType,
            ["columns"] = columns,
            ["primaryKey"] = primaryKey,
            ["foreignKeys"] = foreignKeys
        };
    }

    /// <summary>The one object a name designates: names match case-insensitively, and an exact match wins.</summary>
    private async Task<DatabaseObject?> ResolveAsync(string? schema, string table)
    {
        var matches = await FindAsync(schema, table, 50);
        var exact = matches.Where(o => o.Name == table && (schema is null || o.Schema == schema)).ToList();
        var candidates = exact.Count > 0 ? exact : matches;
        return candidates.Count switch
        {
            0 => null,
            1 => candidates[0],
            _ => throw new UserFacingException($"'{table}' names more than one object: " +
                $"{string.Join(", ", candidates.Select(o => $"{o.Schema}.{o.Name}"))}. Set schema, and the exact case if needed.")
        };
    }

    private async Task<List<DatabaseObject>> FindAsync(string? schema, string? name, int limit)
    {
        var p = provider == "oracle" ? ":" : "@";
        var sql = new StringBuilder("SELECT schema_name, object_name, object_type FROM (")
            .Append(ObjectsSql).Append(") found WHERE 1 = 1");
        if (schema is not null)
            sql.Append($" AND UPPER(schema_name) = UPPER({p}p_schema)");
        if (name is not null)
            sql.Append($" AND UPPER(object_name) = UPPER({p}p_name)");
        sql.Append(" ORDER BY schema_name, object_name");

        await using var command = QueryService.CreateCommand(connection, transaction, sql.ToString());
        if (schema is not null)
            AddParameter(command, "p_schema", schema);
        if (name is not null)
            AddParameter(command, "p_name", name);
        var reader = await command.ExecuteReaderAsync(token);
        var objects = new List<DatabaseObject>();
        var exhausted = false;
        try
        {
            while (objects.Count < limit)
            {
                if (!await reader.ReadAsync(token))
                {
                    exhausted = true;
                    break;
                }
                // Oracle pads the shorter literal of a UNION: 'view' comes back as 'view '.
                objects.Add(new(Text(reader, 0)!, Text(reader, 1)!, Text(reader, 2)!.Trim()));
            }
            return objects;
        }
        finally
        {
            await QueryService.CloseReaderAsync(command, reader, exhausted);
        }
    }

    private async Task ReadAsync(string sql, string schema, string name, Action<DbDataReader> read)
    {
        await using var command = QueryService.CreateCommand(connection, transaction, sql);
        AddParameter(command, "p_schema", schema);
        AddParameter(command, "p_name", name);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            read(reader);
    }

    private void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = provider == "oracle" ? name : "@" + name;
        parameter.DbType = DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static JsonArray Names(IEnumerable<string> names) => new(names.Select(name => (JsonNode?)name).ToArray());

    private static string? Text(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);

    private static bool Flag(DbDataReader reader, int index) =>
        !reader.IsDBNull(index) && Convert.ToInt64(reader.GetValue(index), CultureInfo.InvariantCulture) != 0;

    // The tables and views the account can see, without the database's own: schema_name, object_name, object_type.
    // PostgreSQL's information_schema and Oracle's ALL_ views list only the objects the account has privileges on.
    private string ObjectsSql => provider switch
    {
        "sqlserver" => """
            SELECT s.name AS schema_name, o.name AS object_name, CASE o.type WHEN 'V' THEN 'view' ELSE 'table' END AS object_type
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            """,
        "postgresql" => """
            SELECT table_schema::text AS schema_name, table_name::text AS object_name,
              CASE table_type WHEN 'VIEW' THEN 'view' ELSE 'table' END AS object_type
            FROM information_schema.tables
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
            """,
        "oracle" => """
            SELECT t.schema_name, t.object_name, t.object_type FROM (
              SELECT owner AS schema_name, table_name AS object_name, 'table' AS object_type FROM all_tables
              WHERE dropped = 'NO' AND nested = 'NO' AND secondary = 'N' AND (iot_type IS NULL OR iot_type = 'IOT')
              UNION ALL
              SELECT owner, view_name, 'view' FROM all_views) t
            JOIN all_users u ON u.username = t.schema_name
            WHERE u.oracle_maintained = 'N'
            """,
        _ => """
            SELECT 'main' AS schema_name, name AS object_name, type AS object_type FROM sqlite_master
            WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
            """
    };

    // name, type, nullable (1 or 0), default, identity (1 or 0), in the order of the columns.
    private string ColumnsSql => provider switch
    {
        "sqlserver" => """
            SELECT c.name,
              CASE
                WHEN t.name IN ('varchar', 'char', 'varbinary', 'binary')
                  THEN t.name + '(' + CASE c.max_length WHEN -1 THEN 'max' ELSE CAST(c.max_length AS varchar(10)) END + ')'
                WHEN t.name IN ('nvarchar', 'nchar')
                  THEN t.name + '(' + CASE c.max_length WHEN -1 THEN 'max' ELSE CAST(c.max_length / 2 AS varchar(10)) END + ')'
                WHEN t.name IN ('decimal', 'numeric')
                  THEN t.name + '(' + CAST(c.precision AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')'
                WHEN t.name IN ('datetime2', 'datetimeoffset', 'time')
                  THEN t.name + '(' + CAST(c.scale AS varchar(10)) + ')'
                ELSE t.name
              END,
              CAST(c.is_nullable AS int), OBJECT_DEFINITION(c.default_object_id), CAST(c.is_identity AS int)
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(QUOTENAME(@p_schema) + '.' + QUOTENAME(@p_name))
            ORDER BY c.column_id
            """,
        "postgresql" => """
            SELECT a.attname::text, format_type(a.atttypid, a.atttypmod), CASE WHEN a.attnotnull THEN 0 ELSE 1 END,
              CASE WHEN a.attgenerated = '' THEN pg_get_expr(d.adbin, d.adrelid) END,
              CASE WHEN a.attidentity IN ('a', 'd') THEN 1 ELSE 0 END
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE n.nspname = @p_schema AND c.relname = @p_name AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """,
        "oracle" => """
            SELECT column_name,
              CASE
                WHEN data_type IN ('VARCHAR2', 'CHAR')
                  THEN data_type || '(' || char_length || CASE char_used WHEN 'C' THEN ' CHAR' END || ')'
                WHEN data_type IN ('NVARCHAR2', 'NCHAR') THEN data_type || '(' || char_length || ')'
                WHEN data_type = 'RAW' THEN 'RAW(' || data_length || ')'
                WHEN data_type = 'NUMBER' AND data_precision IS NOT NULL
                  THEN 'NUMBER(' || data_precision || ',' || data_scale || ')'
                WHEN data_type = 'NUMBER' AND data_scale = 0 THEN 'INTEGER'
                ELSE data_type
              END,
              CASE nullable WHEN 'N' THEN 0 ELSE 1 END, data_default, CASE identity_column WHEN 'YES' THEN 1 ELSE 0 END
            FROM all_tab_columns
            WHERE owner = :p_schema AND table_name = :p_name
            ORDER BY column_id
            """,
        _ => """
            SELECT name, type, CASE "notnull" WHEN 0 THEN 1 ELSE 0 END, dflt_value, 0
            FROM pragma_table_info(@p_name, @p_schema)
            ORDER BY cid
            """
    };

    // The columns of the primary key, in its order.
    private string PrimaryKeySql => provider switch
    {
        "sqlserver" => """
            SELECT c.name FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(QUOTENAME(@p_schema) + '.' + QUOTENAME(@p_name)) AND i.is_primary_key = 1
            ORDER BY ic.key_ordinal
            """,
        "postgresql" => """
            SELECT a.attname::text
            FROM pg_catalog.pg_constraint k
            JOIN pg_catalog.pg_class c ON c.oid = k.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL unnest(k.conkey) WITH ORDINALITY AS key_column(attnum, ord)
            JOIN pg_catalog.pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = key_column.attnum
            WHERE k.contype = 'p' AND n.nspname = @p_schema AND c.relname = @p_name
            ORDER BY key_column.ord
            """,
        "oracle" => """
            SELECT cc.column_name FROM all_constraints k
            JOIN all_cons_columns cc ON cc.owner = k.owner AND cc.constraint_name = k.constraint_name
            WHERE k.constraint_type = 'P' AND k.owner = :p_schema AND k.table_name = :p_name
            ORDER BY cc.position
            """,
        _ => """
            SELECT name FROM pragma_table_info(@p_name, @p_schema) WHERE pk > 0 ORDER BY pk
            """
    };

    // key, name, column, referenced schema, table and column: one row per column, the rows of a key together.
    // SQLite has no constraint names, and a reference without columns means the primary key of the other table.
    private string ForeignKeysSql => provider switch
    {
        "sqlserver" => """
            SELECT fk.name, fk.name, pc.name, SCHEMA_NAME(rt.schema_id), rt.name, rc.name
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.objects rt ON rt.object_id = fkc.referenced_object_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE fk.parent_object_id = OBJECT_ID(QUOTENAME(@p_schema) + '.' + QUOTENAME(@p_name))
            ORDER BY fk.name, fkc.constraint_column_id
            """,
        "postgresql" => """
            SELECT k.conname::text, k.conname::text, a.attname::text, rn.nspname::text, rc.relname::text, ra.attname::text
            FROM pg_catalog.pg_constraint k
            JOIN pg_catalog.pg_class c ON c.oid = k.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_class rc ON rc.oid = k.confrelid
            JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace
            CROSS JOIN LATERAL unnest(k.conkey, k.confkey) WITH ORDINALITY AS key_column(attnum, ref_attnum, ord)
            JOIN pg_catalog.pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = key_column.attnum
            JOIN pg_catalog.pg_attribute ra ON ra.attrelid = k.confrelid AND ra.attnum = key_column.ref_attnum
            WHERE k.contype = 'f' AND n.nspname = @p_schema AND c.relname = @p_name
            ORDER BY k.conname, key_column.ord
            """,
        "oracle" => """
            SELECT k.constraint_name, k.constraint_name, cc.column_name, r.owner, r.table_name, rcc.column_name
            FROM all_constraints k
            JOIN all_cons_columns cc ON cc.owner = k.owner AND cc.constraint_name = k.constraint_name
            JOIN all_constraints r ON r.owner = k.r_owner AND r.constraint_name = k.r_constraint_name
            JOIN all_cons_columns rcc ON rcc.owner = r.owner AND rcc.constraint_name = r.constraint_name
              AND rcc.position = cc.position
            WHERE k.constraint_type = 'R' AND k.owner = :p_schema AND k.table_name = :p_name
            ORDER BY k.constraint_name, cc.position
            """,
        _ => """
            SELECT f.id, NULL, f."from", 'main', f."table", COALESCE(f."to", p.name)
            FROM pragma_foreign_key_list(@p_name, @p_schema) f
            LEFT JOIN pragma_table_info(f."table") p ON f."to" IS NULL AND p.pk = f.seq + 1
            ORDER BY f.id, f.seq
            """
    };
}
