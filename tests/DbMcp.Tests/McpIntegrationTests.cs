using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DbMcp.Tests;

public sealed class McpIntegrationTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "dbmcp-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
    private readonly ConcurrentQueue<string> standardError = new();
    private McpClient client = null!;
    private string ConfigPath => Path.Combine(directory, "connections.json");
    private string DatabasePath => Path.Combine(directory, "test.db");
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ConnectionString;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(directory);
        await using (var database = new SqliteConnection(ConnectionString))
        {
            await database.OpenAsync();
            await using var command = database.CreateCommand();
            command.CommandText = """
                CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                INSERT INTO items VALUES (1, 'first'), (2, 'second'), (3, 'third');
                """;
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        client = await ConnectAsync();
    }

    [Fact]
    public async Task Query_StdioConnection_ReturnsParameterizedRowsAndPreservesDuplicateColumns()
    {
        Assert.Equal("dbmcp", client.ServerInfo?.Name);
        Assert.Equal(typeof(ConnectionStore).Assembly.GetName().Version!.ToString(3), client.ServerInfo?.Version);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, tool => tool.Name == "configure_connection");
        Assert.Contains(tools, tool => tool.Name == "query");
        Assert.True(Assert.Single(tools, tool => tool.Name == "describe").ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(Assert.Single(tools, tool => tool.Name == "execute").ProtocolTool.Annotations?.DestructiveHint);
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations is
            { ReadOnlyHint: not null, DestructiveHint: not null, IdempotentHint: not null, OpenWorldHint: not null },
            $"{tool.Name} does not declare all four hints."));
        await ConfigureAsync();
        Success(await CallAsync("test_connection", new() { ["name"] = "local" }));
        var response = await CallAsync("query", new()
        {
            ["name"] = "local",
            ["sql"] = "SELECT id AS same, name AS same, @nothing AS empty FROM items WHERE id = @id AND name = @name",
            ["parameters"] = JsonSerializer.SerializeToElement(new { id = 2, name = "second", nothing = (string?)null }),
            ["format"] = "json"
        });
        var result = Success(response);
        Assert.Equal(result.GetRawText(), Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);
        Assert.Equal(1, result.GetProperty("rowCount").GetInt32());
        var row = result.GetProperty("rows")[0];
        Assert.Equal(2, row[0].GetInt64());
        Assert.Equal("second", row[1].GetString());
        Assert.Equal(JsonValueKind.Null, row[2].ValueKind);
        Assert.Equal("same", result.GetProperty("columns")[0].GetProperty("name").GetString());
        Assert.Equal("same", result.GetProperty("columns")[1].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Query_NoFormat_ReturnsEscapedCsvThenMetadataWithoutStructuredContent()
    {
        await ConfigureAsync();
        var response = await CallAsync("query", new()
        {
            ["name"] = "local",
            ["sql"] = """
                SELECT id AS same, @text AS same, @nothing AS empty, @formula AS "=computed", -3 AS number
                FROM items ORDER BY id
                """,
            ["parameters"] = JsonSerializer.SerializeToElement(
                new { text = "uno,\"due\"\r\ncaff\u00e8", nothing = (string?)null, formula = " =1+1" }),
            ["maxRows"] = 1
        });

        var (csv, metadata) = CsvSuccess(response);
        Assert.Equal("same,same,empty,'=computed,number\r\n1,\"uno,\"\"due\"\"\r\ncaff\u00e8\",,' =1+1,-3\r\n", csv);
        Assert.Equal("local", metadata.GetProperty("connection").GetString());
        Assert.Equal(1, metadata.GetProperty("rowCount").GetInt32());
        Assert.True(metadata.GetProperty("truncated").GetBoolean());
        Assert.False(metadata.TryGetProperty("rows", out _));
        Assert.False(metadata.TryGetProperty("columns", out _));
    }

    [Fact]
    public async Task Query_ExplicitCsvWithNoRows_ReturnsHeader()
    {
        await ConfigureAsync();
        var response = await CallAsync("query", new()
        {
            ["name"] = "local", ["sql"] = "SELECT id, name FROM items WHERE id = 0", ["format"] = "csv"
        });

        var (csv, metadata) = CsvSuccess(response);
        Assert.Equal("id,name\r\n", csv);
        Assert.Equal(0, metadata.GetProperty("rowCount").GetInt32());
        Assert.False(metadata.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Query_UnsupportedFormat_ReturnsToolError()
    {
        await ConfigureAsync();
        var response = await CallAsync("query", new()
        {
            ["name"] = "local", ["sql"] = "SELECT id FROM items", ["format"] = "xml"
        });

        Assert.True(response.IsError);
        Assert.Contains("format must be 'csv' or 'json'",
            Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);
    }

    [Fact]
    public async Task Query_WriteAndStackedStatements_ReturnErrorsAndLeaveDatabaseUnchanged()
    {
        await ConfigureAsync();
        foreach (var sql in new[] { "DELETE FROM items", "SELECT 1; DELETE FROM items",
                     "WITH gone AS (DELETE FROM items RETURNING *) SELECT * FROM gone" })
            Assert.True((await CallAsync("query", new() { ["name"] = "local", ["sql"] = sql })).IsError);
        var (_, injection) = CsvSuccess(await CallAsync("query", new()
        {
            ["name"] = "local", ["sql"] = "SELECT id FROM items WHERE name = @name",
            ["parameters"] = new { name = "first'; DELETE FROM items; --" }
        }));
        Assert.Equal(0, injection.GetProperty("rowCount").GetInt32());
        var result = Success(await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT COUNT(*) FROM items", ["format"] = "json" }));
        Assert.Equal(3, result.GetProperty("rows")[0][0].GetInt32());
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task Query_RowAndPayloadLimits_AreEnforced(string format)
    {
        await ConfigureAsync();
        JsonElement Metadata(CallToolResult response) => format == "csv" ? CsvSuccess(response).Metadata : Success(response);
        var result = Metadata(await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT id FROM items ORDER BY id", ["maxRows"] = 2, ["format"] = format }));
        Assert.Equal(2, result.GetProperty("rowCount").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var exact = Metadata(await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT id FROM items", ["maxRows"] = 3, ["format"] = format }));
        Assert.False(exact.GetProperty("truncated").GetBoolean());
        Assert.True((await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT 1", ["maxRows"] = 1001, ["format"] = format })).IsError);
        Assert.True((await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT zeroblob(262145)", ["format"] = format })).IsError);
        Assert.True((await CallAsync("query", new()
        {
            ["name"] = "local", ["format"] = format,
            ["sql"] = "WITH n(v) AS (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4) SELECT zeroblob(240000) FROM n"
        })).IsError);
    }

    [Fact]
    public async Task Query_CsvPayloadLimit_CountsUtf8BytesIncludingHeaderAndLineEndings()
    {
        await ConfigureAsync();
        var arguments = new Dictionary<string, object?>
        {
            ["name"] = "local", ["format"] = "csv",
            ["sql"] = """
                WITH n(v) AS (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4)
                SELECT printf('%.249994c', 'x') || @character ||
                    CASE WHEN v = 1 THEN @suffix ELSE '' END AS sample FROM n
                """,
            ["parameters"] = new { character = "\u00e9", suffix = "" }
        };

        var (csv, _) = CsvSuccess(await CallAsync("query", arguments));
        Assert.Equal(1_000_000, Encoding.UTF8.GetByteCount(csv));

        arguments["parameters"] = new { character = "\u00e9", suffix = "x" };
        var aboveLimit = await CallAsync("query", arguments);
        Assert.True(aboveLimit.IsError);
        Assert.Contains("exceeds the 1 MB data limit",
            Assert.IsType<TextContentBlock>(Assert.Single(aboveLimit.Content)).Text);
    }

    [Fact]
    public async Task ConfigureConnection_RestartAndRemove_PersistsProfilesWithoutReturningCredentials()
    {
        await ConfigureAsync();
        Assert.True((await CallAsync("configure_connection", new()
        {
            ["name"] = "local", ["provider"] = "sqlite", ["connectionString"] = ConnectionString
        })).IsError);
        await client.DisposeAsync();
        client = await ConnectAsync();
        var list = Success(await CallAsync("list_connections", new()));
        Assert.Equal("local", list.GetProperty("connections")[0].GetProperty("name").GetString());
        Assert.DoesNotContain(DatabasePath, list.GetRawText());
        Assert.DoesNotContain(DatabasePath, await File.ReadAllTextAsync(ConfigPath));
        Success(await CallAsync("test_connection", new() { ["name"] = "local" }));
        Success(await CallAsync("remove_connection", new() { ["name"] = "local" }));
        Assert.Empty(Success(await CallAsync("list_connections", new()))
            .GetProperty("connections").EnumerateArray());
    }

    [Fact]
    public async Task ConfigureConnection_InvalidConfiguration_DoesNotResetFile()
    {
        await File.WriteAllTextAsync(ConfigPath, "{broken");
        var list = await CallAsync("list_connections", new());
        Assert.True(list.IsError);
        Assert.Contains("Cannot read, decrypt or save configuration",
            Assert.IsType<TextContentBlock>(Assert.Single(list.Content)).Text);
        Assert.True((await CallAsync("configure_connection", new()
        {
            ["name"] = "local", ["provider"] = "sqlite", ["connectionString"] = ConnectionString
        })).IsError);
        Assert.Equal("{broken", await File.ReadAllTextAsync(ConfigPath));
    }

    [Fact]
    public async Task ConfigureConnection_RemoteAccount_RequiresDeclaredPrivilegesAndWarnsForReadWrite()
    {
        Dictionary<string, object?> Arguments(string name, string? privileges) => new()
        {
            ["name"] = name, ["provider"] = "postgresql",
            ["connectionString"] = "Host=localhost;Database=example;Username=app;Password=sample-secret",
            ["accountPrivileges"] = privileges
        };
        var missing = await CallAsync("configure_connection", Arguments("app", null));
        Assert.True(missing.IsError);
        Assert.Contains("accountPrivileges", Assert.IsType<TextContentBlock>(Assert.Single(missing.Content)).Text);

        var readWrite = Success(await CallAsync("configure_connection", Arguments("app", "read-write")));
        Assert.Equal("read-write", readWrite.GetProperty("accountPrivileges").GetString());
        Assert.Contains("can change data", readWrite.GetProperty("warning").GetString());
        var readOnly = Success(await CallAsync("configure_connection", Arguments("reader", "read-only")));
        Assert.False(readOnly.TryGetProperty("warning", out _));
        await ConfigureAsync();

        var connections = Success(await CallAsync("list_connections", new())).GetProperty("connections")
            .EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal("read-write", connections["app"].GetProperty("accountPrivileges").GetString());
        Assert.Equal("read-only", connections["reader"].GetProperty("accountPrivileges").GetString());
        Assert.False(connections["local"].TryGetProperty("accountPrivileges", out _));
        Assert.DoesNotContain("sample-secret", await File.ReadAllTextAsync(ConfigPath));
    }

    [Fact]
    public async Task Execute_ConfirmedByTheUser_CommitsTheChange()
    {
        ElicitRequestParams? asked = null;
        await ReconnectAsync((request, _) =>
        {
            asked = request;
            return Answer("accept", true);
        });
        await ConfigureWritableAsync();
        var result = Success(await CallAsync("execute", new()
        {
            ["name"] = "writable", ["sql"] = "UPDATE items SET name = @name WHERE id = @id",
            ["parameters"] = JsonSerializer.SerializeToElement(new { id = 2, name = "changed" })
        }));
        Assert.True(result.GetProperty("committed").GetBoolean());
        Assert.Equal(1, result.GetProperty("rowsAffected").GetInt32());
        Assert.NotNull(asked);
        Assert.Equal("""
            Update 1 row on 'writable'?

            UPDATE items SET name = @name WHERE id = @id
            Parameters: id = 2, name = "changed"

            Tick the box and send to save. Rows stay locked until you answer (2 min max).
            """.ReplaceLineEndings("\n"), asked.Message);
        var box = Assert.IsType<ElicitRequestParams.BooleanSchema>(Assert.Single(asked.RequestedSchema!.Properties).Value);
        Assert.Equal("Save this change", box.Title);
        Assert.False(box.Default);
        Assert.Equal(["first", "changed", "third"], await ReadNamesAsync());
    }

    [Theory]
    [InlineData("decline", null, "declined, by the user or by the MCP client")]
    [InlineData("cancel", null, "dismissed, by the user or by the MCP client")]
    [InlineData("accept", false, "without ticking Save this change")]
    public async Task Execute_NotConfirmedByTheUser_ChangesNothing(string action, bool? commit, string reason)
    {
        string? message = null;
        await ReconnectAsync((request, _) =>
        {
            message = request?.Message;
            return Answer(action, commit);
        });
        await ConfigureWritableAsync();
        var result = Success(await CallAsync("execute", new() { ["name"] = "writable", ["sql"] = "DELETE FROM items" }));
        Assert.StartsWith("Delete 3 rows on 'writable'?\n\nDELETE FROM items\n\n", message);
        Assert.False(result.GetProperty("committed").GetBoolean());
        Assert.Equal(3, result.GetProperty("rowsAffected").GetInt32());
        Assert.Contains("nothing was changed", result.GetProperty("reason").GetString());
        Assert.Contains(reason, result.GetProperty("reason").GetString());
        // Only an accept is surely the user's own answer: a client can decline or cancel without showing anything.
        Assert.Equal(action != "accept", result.GetProperty("reason").GetString()!.Contains("If the user saw no request"));
        Assert.Equal(["first", "second", "third"], await ReadNamesAsync());
    }

    [Fact]
    public async Task Execute_ClientWithoutElicitation_ChangesNothing()
    {
        await ConfigureWritableAsync();
        var response = await CallAsync("execute", new() { ["name"] = "writable", ["sql"] = "DELETE FROM items" });
        Assert.True(response.IsError);
        Assert.Contains("does not support elicitation", Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);
        Assert.Equal(["first", "second", "third"], await ReadNamesAsync());
    }

    [Fact]
    public async Task Execute_ConnectionWithoutWrites_ChangesNothingAndQueryStaysReadOnly()
    {
        await ReconnectAsync((_, _) => Answer("accept", true));
        await ConfigureAsync();
        var response = await CallAsync("execute", new() { ["name"] = "local", ["sql"] = "DELETE FROM items" });
        Assert.True(response.IsError);
        Assert.Contains("does not allow writes", Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);

        await ConfigureWritableAsync();
        Assert.True((await CallAsync("query", new() { ["name"] = "writable", ["sql"] = "DELETE FROM items" })).IsError);
        Assert.True((await CallAsync("execute", new() { ["name"] = "writable", ["sql"] = "DROP TABLE items" })).IsError);
        Assert.Equal(["first", "second", "third"], await ReadNamesAsync());
    }

    [Fact]
    public async Task Describe_ListsTablesAndViewsAndDescribesColumnsAndKeys()
    {
        await RunSqlAsync("""
            CREATE TABLE categories (id INTEGER PRIMARY KEY AUTOINCREMENT, label TEXT NOT NULL DEFAULT 'none');
            CREATE TABLE tagged (item_id INTEGER NOT NULL REFERENCES items, category_id INTEGER REFERENCES categories (id),
                PRIMARY KEY (item_id, category_id));
            CREATE VIEW item_names AS SELECT name FROM items;
            INSERT INTO categories (label) VALUES ('one');
            """);
        await ConfigureAsync();

        // sqlite_sequence, made by AUTOINCREMENT, belongs to SQLite and is left out.
        var list = Success(await CallAsync("describe", new() { ["name"] = "local" }));
        var main = Assert.Single(list.GetProperty("schemas").EnumerateArray());
        Assert.Equal("main", main.GetProperty("name").GetString());
        Assert.Equal(["categories", "items", "tagged"], Strings(main.GetProperty("tables")));
        Assert.Equal(["item_names"], Strings(main.GetProperty("views")));
        Assert.False(list.GetProperty("truncated").GetBoolean());
        Assert.Empty(Success(await CallAsync("describe", new() { ["name"] = "local", ["schema"] = "other" }))
            .GetProperty("schemas").EnumerateArray());

        var tagged = Success(await CallAsync("describe", new() { ["name"] = "local", ["table"] = "TAGGED" }));
        Assert.Equal("main", tagged.GetProperty("schema").GetString());
        Assert.Equal("tagged", tagged.GetProperty("name").GetString());
        Assert.Equal("table", tagged.GetProperty("type").GetString());
        var columns = tagged.GetProperty("columns");
        Assert.Equal("item_id", columns[0].GetProperty("name").GetString());
        Assert.Equal("INTEGER", columns[0].GetProperty("type").GetString());
        Assert.False(columns[0].GetProperty("nullable").GetBoolean());
        Assert.True(columns[1].GetProperty("nullable").GetBoolean());
        Assert.Equal(["item_id", "category_id"], Strings(tagged.GetProperty("primaryKey")));
        var keys = tagged.GetProperty("foreignKeys").EnumerateArray()
            .ToDictionary(key => key.GetProperty("references").GetProperty("table").GetString()!);
        Assert.Equal(["item_id"], Strings(keys["items"].GetProperty("columns")));
        // REFERENCES items, without columns: the primary key of items.
        Assert.Equal(["id"], Strings(keys["items"].GetProperty("references").GetProperty("columns")));
        Assert.Equal(["category_id"], Strings(keys["categories"].GetProperty("columns")));
        Assert.Equal(["id"], Strings(keys["categories"].GetProperty("references").GetProperty("columns")));

        var categories = Success(await CallAsync("describe", new() { ["name"] = "local", ["table"] = "main.categories" }));
        Assert.Equal("'none'", categories.GetProperty("columns")[1].GetProperty("default").GetString());
        Assert.False(categories.GetProperty("columns")[0].TryGetProperty("default", out _));
        var view = Success(await CallAsync("describe", new() { ["name"] = "local", ["table"] = "item_names" }));
        Assert.Equal("view", view.GetProperty("type").GetString());
        Assert.Empty(view.GetProperty("primaryKey").EnumerateArray());

        var missing = await CallAsync("describe", new() { ["name"] = "local", ["table"] = "missing" });
        Assert.True(missing.IsError);
        Assert.Contains("No table or view named 'missing'", Assert.IsType<TextContentBlock>(Assert.Single(missing.Content)).Text);
    }

    [Fact]
    public async Task Add_InATerminal_SavesAndTestsTheConnectionWithoutShowingIt()
    {
        var added = await RunCliAsync(ConnectionString, "add", "local", "--provider", "sqlite");
        Assert.True(added.ExitCode == 0, added.Output + added.Error);
        Assert.Contains("Saved 'local' (sqlite)", added.Output);
        Assert.Contains("Connection test passed", added.Output);
        Assert.DoesNotContain(DatabasePath, added.Output + added.Error);
        Assert.DoesNotContain(DatabasePath, await File.ReadAllTextAsync(ConfigPath));

        // The MCP server reads the same connections.
        var listed = Assert.Single(Success(await CallAsync("list_connections", new())).GetProperty("connections").EnumerateArray());
        Assert.Equal("local", listed.GetProperty("name").GetString());
        Assert.False(listed.GetProperty("allowWrites").GetBoolean());
        CsvSuccess(await CallAsync("query", new() { ["name"] = "local", ["sql"] = "SELECT name FROM items" }));

        var again = await RunCliAsync(ConnectionString, "add", "local", "--provider", "sqlite");
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("--overwrite", again.Error);
        var replaced = await RunCliAsync(ConnectionString, "add", "local", "--provider", "sqlite", "--allow-writes", "--overwrite");
        Assert.True(replaced.ExitCode == 0, replaced.Output + replaced.Error);
        Assert.True(Success(await CallAsync("list_connections", new())).GetProperty("connections")[0].GetProperty("allowWrites").GetBoolean());

        // Saved, but the test fails: the cause without the provider's message, which names the file.
        var missingPath = Path.Combine(directory, "missing.db");
        var failed = await RunCliAsync(new SqliteConnectionStringBuilder { DataSource = missingPath }.ConnectionString,
            "add", "missing", "--provider", "sqlite");
        Assert.Equal(1, failed.ExitCode);
        Assert.Contains("its test failed (SqliteException, SQLite error 14", failed.Error);
        Assert.DoesNotContain(missingPath, failed.Output + failed.Error);
        Assert.False(File.Exists(missingPath));

        var version = await RunCliAsync("", "--version");
        Assert.Equal(typeof(ConnectionStore).Assembly.GetName().Version!.ToString(3), version.Output.Trim());
    }

    [Theory]
    [InlineData("add app --provider postgresql")]
    [InlineData("add app --provider postgresql --account-privileges readonly")]
    [InlineData("add app --provider postgresql --account-privileges read-only --allow-writes")]
    [InlineData("add app --provider sqlite --account-privileges read-only")]
    [InlineData("add app --provider mysql")]
    [InlineData("add --provider sqlite")]
    [InlineData("add app")]
    [InlineData("add app --provider sqlite --unknown")]
    [InlineData("remove app")]
    public async Task Add_UsageErrors_AskForNothingAndSaveNothing(string arguments)
    {
        var result = await RunCliAsync("Host=localhost;Password=sample-secret", arguments.Split(' '));
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("DbMcp --help", result.Error);
        Assert.DoesNotContain("Connection string", result.Error);
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task Query_SqliteReadWriteConnectionString_IsForcedReadOnlyAndNeverCreatesMissingFile()
    {
        var missingPath = Path.Combine(directory, "missing.db");
        Success(await CallAsync("configure_connection", new()
        {
            ["name"] = "missing", ["provider"] = "sqlite",
            ["connectionString"] = new SqliteConnectionStringBuilder
            {
                DataSource = missingPath, Mode = SqliteOpenMode.ReadWriteCreate
            }.ConnectionString
        }));
        var response = await CallAsync("test_connection", new() { ["name"] = "missing" });
        Assert.True(response.IsError);
        // SQLITE_CANTOPEN: the provider code is reported, the provider message (with the path) is not.
        var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text;
        Assert.Contains("SqliteException, SQLite error 14", text);
        Assert.DoesNotContain(missingPath, text);
        Assert.False(File.Exists(missingPath));
    }

    [PostgresFact]
    public async Task Query_Postgres_ReturnsArraysAndTheTextFormOfTypesWithoutJson()
    {
        Success(await CallAsync("configure_connection", new()
        {
            ["name"] = "pg", ["provider"] = "postgresql", ["accountPrivileges"] = "read-only",
            ["connectionString"] = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable)
        }));
        const string sql = """
            SELECT ARRAY['dotnet', NULL, 'a,b']::text[] AS tags, ARRAY[1, NULL, 3] AS scores,
                ARRAY['6f9619ff-8b86-d011-b42d-00c04fc964ff'::uuid, NULL] AS refs, ARRAY[ARRAY[1, 2], ARRAY[3, NULL]] AS grid,
                '{}'::int[] AS empty, '192.168.1.10/24'::inet AS address, int4range(1, 10) AS span,
                ARRAY['1.2.3.4'::inet, NULL] AS addresses,
                12.50::numeric(10, 2) AS price, '2026-12-12 10:30:00+01'::timestamptz AS created,
                '1 day 02:03:04.5'::interval AS duration, '{"a": 1}'::jsonb AS data, decode('deadbeef', 'hex') AS blob
            """;

        var result = Success(await CallAsync("query", new() { ["name"] = "pg", ["sql"] = sql, ["format"] = "json" }));
        var row = result.GetProperty("rows")[0];
        string Json(int index) => row[index].GetRawText();
        Assert.Equal("""["dotnet",null,"a,b"]""", Json(0));
        Assert.Equal("[1,null,3]", Json(1));
        Assert.Equal("""["6f9619ff-8b86-d011-b42d-00c04fc964ff",null]""", Json(2));
        Assert.Equal("[[1,2],[3,null]]", Json(3));
        Assert.Equal("[]", Json(4));
        Assert.Equal("192.168.1.10/24", row[5].GetString());
        Assert.Equal("[1,10)", row[6].GetString());
        // An array of a type with no JSON form is one string, in PostgreSQL's array syntax.
        Assert.Equal("{1.2.3.4,NULL}", row[7].GetString());
        // Types that already had a JSON form keep it.
        Assert.Equal("12.50", Json(8));
        Assert.Equal("2026-12-12T09:30:00.0000000Z", row[9].GetString());
        Assert.Equal("1.02:03:04.5000000", row[10].GetString());
        Assert.Equal("""{"a": 1}""", row[11].GetString());
        Assert.Equal("3q2+7w==", row[12].GetString());
        Assert.Equal("inet", result.GetProperty("columns")[5].GetProperty("dataType").GetString());

        var (csv, _) = CsvSuccess(await CallAsync("query", new()
        {
            ["name"] = "pg", ["sql"] = "SELECT ARRAY['caffè', NULL, '=1'] AS tags, '-1'::text AS text, ARRAY[1.10, NULL] AS amounts"
        }));
        Assert.Equal("tags,text,amounts\r\n\"[\"\"caffè\"\",null,\"\"=1\"\"]\",'-1,\"[1.10,null]\"\r\n", csv);

        var vector = Success(await CallAsync("query", new()
        {
            ["name"] = "pg", ["format"] = "json",
            ["sql"] = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector') AS installed"
        }));
        if (vector.GetProperty("rows")[0][0].GetBoolean())
        {
            var embedding = Success(await CallAsync("query", new()
            {
                ["name"] = "pg", ["format"] = "json", ["sql"] = "SELECT '[1,2.5,-3]'::vector AS embedding"
            }));
            Assert.Equal("[1,2.5,-3]", embedding.GetProperty("rows")[0][0].GetString());
        }

        foreach (var failing in new[] { "SELECT 'NaN'::numeric AS ratio", "SELECT interval '1 month' AS ratio" })
        {
            var error = await CallAsync("query", new() { ["name"] = "pg", ["sql"] = failing });
            Assert.True(error.IsError);
            var message = Assert.IsType<TextContentBlock>(Assert.Single(error.Content)).Text;
            Assert.Contains("Column 1 ('ratio')", message);
            Assert.Contains("interval with months", message);
            Assert.Contains("::text", message);
            Assert.DoesNotContain("Oracle", message);
        }

        // The describe that picks the text columns does not run the query: it sleeps once, not twice.
        var watch = Stopwatch.StartNew();
        CsvSuccess(await CallAsync("query", new() { ["name"] = "pg", ["sql"] = "SELECT 1 AS one FROM pg_sleep(1.5)" }));
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 2.9);
    }

    private async Task ConfigureAsync() => Success(await CallAsync("configure_connection", new()
    {
        ["name"] = "local", ["provider"] = "sqlite", ["connectionString"] = ConnectionString
    }));

    private async Task ConfigureWritableAsync() => Success(await CallAsync("configure_connection", new()
    {
        ["name"] = "writable", ["provider"] = "sqlite", ["connectionString"] = ConnectionString, ["allowWrites"] = true
    }));

    private static ValueTask<ElicitResult> Answer(string action, bool? commit) => ValueTask.FromResult(new ElicitResult
    {
        Action = action,
        Content = commit is { } value
            ? new Dictionary<string, JsonElement> { ["commit"] = JsonSerializer.SerializeToElement(value) }
            : null
    });

    private async Task ReconnectAsync(Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> elicitation)
    {
        await client.DisposeAsync();
        client = await ConnectAsync(elicitation);
    }

    private async Task<string[]> ReadNamesAsync()
    {
        var connectionString = new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString;
        await using var database = new SqliteConnection(connectionString);
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = "SELECT name FROM items ORDER BY id";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return [.. names];
    }

    private Task<CallToolResult> CallAsync(string name, Dictionary<string, object?> arguments) =>
        client.CallToolAsync(name, arguments, cancellationToken: timeout.Token).AsTask();

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(value => value.GetString()!).ToArray();

    private async Task RunSqlAsync(string sql)
    {
        var connectionString = new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString;
        await using var database = new SqliteConnection(connectionString);
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The server's executable: the published one if DBMCP_TEST_EXECUTABLE names it, else the built DLL.</summary>
    private static (string Command, string[] Arguments) ServerCommand()
    {
        var executable = Environment.GetEnvironmentVariable("DBMCP_TEST_EXECUTABLE");
        return executable is not null ? (executable, []) : ("dotnet",
        [
            "exec",
            "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "DbMcp.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(AppContext.BaseDirectory, "DbMcp.Tests.deps.json"),
            typeof(ConnectionStore).Assembly.Location
        ]);
    }

    /// <summary>Runs a terminal command of DbMcp, with <paramref name="input"/> as its standard input.</summary>
    private async Task<(int ExitCode, string Output, string Error)> RunCliAsync(string input, params string[] arguments)
    {
        var (command, serverArguments) = ServerCommand();
        var start = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in serverArguments.Concat(arguments))
            start.ArgumentList.Add(argument);
        start.Environment["DBMCP_CONFIG"] = ConfigPath;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.WriteLineAsync(input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The command ended without reading its input, as it does on a usage error.
        }
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output, await error);
    }

    private Task<McpClient> ConnectAsync(
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicitation = null)
    {
        var (command, arguments) = ServerCommand();
        var transport = new StdioClientTransport(new()
        {
            Name = "integration-test",
            StandardErrorLines = line => standardError.Enqueue(line),
            Command = command,
            Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["DBMCP_CONFIG"] = ConfigPath }
        });
        var options = elicitation is null ? null : new McpClientOptions { Handlers = new() { ElicitationHandler = elicitation } };
        return McpClient.CreateAsync(transport, options, cancellationToken: timeout.Token);
    }

    private JsonElement Success(CallToolResult result)
    {
        AssertSucceeded(result);
        Assert.True(result.StructuredContent.HasValue);
        Assert.Equal(result.StructuredContent.Value.GetRawText(), Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        return result.StructuredContent.Value;
    }

    /// <summary>
    /// A CSV query result: the CSV, then its metadata as JSON text, and no structured content, which clients such as
    /// Claude Code show in place of the text.
    /// </summary>
    private (string Csv, JsonElement Metadata) CsvSuccess(CallToolResult result)
    {
        AssertSucceeded(result);
        Assert.False(result.StructuredContent.HasValue);
        Assert.Equal(2, result.Content.Count);
        var csv = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        using var metadata = JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[1]).Text);
        return (csv, metadata.RootElement.Clone());
    }

    private void AssertSucceeded(CallToolResult result) => Assert.False(result.IsError, string.Join("\n",
        result.Content.OfType<TextContentBlock>().Select(block => block.Text).Concat(standardError)));

    public async Task DisposeAsync()
    {
        if (client is not null) await client.DisposeAsync();
        timeout.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
