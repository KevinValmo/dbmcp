using System.Collections.Concurrent;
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
        Assert.True(Assert.Single(tools, tool => tool.Name == "execute").ProtocolTool.Annotations?.DestructiveHint);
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
    public async Task Query_NoFormat_ReturnsEscapedCsvWithOnlyStructuredMetadata()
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

        var metadata = Success(response);
        Assert.Equal("same,same,empty,'=computed,number\r\n1,\"uno,\"\"due\"\"\r\ncaff\u00e8\",,' =1+1,-3\r\n",
            Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);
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

        var metadata = Success(response);
        Assert.Equal("id,name\r\n", Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text);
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
        var injection = Success(await CallAsync("query", new()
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
        var result = Success(await CallAsync("query",
            new() { ["name"] = "local", ["sql"] = "SELECT id FROM items ORDER BY id", ["maxRows"] = 2, ["format"] = format }));
        Assert.Equal(2, result.GetProperty("rowCount").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var exact = Success(await CallAsync("query",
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

        var exact = await CallAsync("query", arguments);
        Success(exact);
        var csv = Assert.IsType<TextContentBlock>(Assert.Single(exact.Content)).Text;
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
        Assert.Contains("UPDATE items SET name = @name WHERE id = @id", asked.Message);
        Assert.Contains("1 row affected", asked.Message);
        Assert.Contains("\"changed\"", asked.Message);
        Assert.Equal(["first", "changed", "third"], await ReadNamesAsync());
    }

    [Theory]
    [InlineData("decline", null)]
    [InlineData("cancel", null)]
    [InlineData("accept", false)]
    public async Task Execute_NotConfirmedByTheUser_ChangesNothing(string action, bool? commit)
    {
        await ReconnectAsync((_, _) => Answer(action, commit));
        await ConfigureWritableAsync();
        var result = Success(await CallAsync("execute", new() { ["name"] = "writable", ["sql"] = "DELETE FROM items" }));
        Assert.False(result.GetProperty("committed").GetBoolean());
        Assert.Equal(3, result.GetProperty("rowsAffected").GetInt32());
        Assert.Contains("nothing was changed", result.GetProperty("reason").GetString());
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

    private Task<McpClient> ConnectAsync(
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicitation = null)
    {
        var executable = Environment.GetEnvironmentVariable("DBMCP_TEST_EXECUTABLE");
        var transport = new StdioClientTransport(new()
        {
            Name = "integration-test",
            StandardErrorLines = line => standardError.Enqueue(line),
            Command = executable ?? "dotnet",
            Arguments = executable is not null ? [] :
            [
                "exec",
                "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "DbMcp.Tests.runtimeconfig.json"),
                "--depsfile", Path.Combine(AppContext.BaseDirectory, "DbMcp.Tests.deps.json"),
                typeof(ConnectionStore).Assembly.Location
            ],
            EnvironmentVariables = new Dictionary<string, string?> { ["DBMCP_CONFIG"] = ConfigPath }
        });
        var options = elicitation is null ? null : new McpClientOptions { Handlers = new() { ElicitationHandler = elicitation } };
        return McpClient.CreateAsync(transport, options, cancellationToken: timeout.Token);
    }

    private JsonElement Success(CallToolResult result)
    {
        Assert.False(result.IsError, string.Join("\n",
            result.Content.OfType<TextContentBlock>().Select(block => block.Text).Concat(standardError)));
        Assert.True(result.StructuredContent.HasValue);
        return result.StructuredContent.Value;
    }

    public async Task DisposeAsync()
    {
        if (client is not null) await client.DisposeAsync();
        timeout.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
