# dbmcp

A local **stdio** MCP server, written in **C# 15 / .NET 11**, that configures database connections and runs read-only queries through ADO.NET.

Databases: SQL Server, PostgreSQL, SQLite and Oracle Database.

## Repository layout

| Path | Contents |
| --- | --- |
| [src/DbMcp](src/DbMcp) | The MCP server |
| [tests/DbMcp.Tests](tests/DbMcp.Tests) | xUnit tests, unit and end-to-end over stdio |
| [Directory.Build.props](Directory.Build.props) | Settings shared by every project (framework, language version, warnings as errors) |
| [Directory.Packages.props](Directory.Packages.props) | Versions of every NuGet package (central package management): projects reference packages without a version |
| [.vscode/mcp.json](.vscode/mcp.json) | MCP configuration for VS Code, which starts the published executable |
| [.github/workflows/ci.yml](.github/workflows/ci.yml) | CI on Windows for every push to `main` and every pull request: build, tests, Native AOT publish and end-to-end tests on the published executable |

The server version is `<Version>` in [DbMcp.csproj](src/DbMcp/DbMcp.csproj).

## Native AOT build

The server is published as a **Native AOT** executable: machine code, startup in about 100 ms instead of about 300 with the JIT, and no .NET runtime to install. The publish folder holds `DbMcp.exe` and two native driver libraries that ship with it, `e_sqlite3.dll` (SQLite) and `Microsoft.Data.SqlClient.SNI.dll` (SQL Server); `DbMcp.pdb` is only for debugging.

- The project's own code uses no reflection the compiler cannot analyze: JSON serialization is generated at compile time ([DbMcpJsonContext.cs](src/DbMcp/DbMcpJsonContext.cs)), and the trimming/AOT analyzers run on every build, with warnings treated as errors.
- The SqlClient and ODP.NET drivers, and System.Configuration.ConfigurationManager, which they depend on, produce trimming/AOT warnings of their own (IL2104, IL3053, IL3000). They concern features dbmcp does not use, such as Entra ID authentication, Always Encrypted, Oracle UDTs, `.config` files and tracing. They stay visible in the `dotnet publish` output but do not fail it.
- ODP.NET sets `InitialLONGFetchSize` by looking up the properties of `OracleCommand` through reflection: the project preserves them with `[DynamicDependency]`. Without it, every Oracle query would fail with `NullReferenceException`.
- Version 3.0 was verified against real databases in Docker (PostgreSQL 18 with TLS, SQL Server 2025 with a SQL login and TLS, Oracle Database Free 23.26) and on SQLite: the responses match the JIT build's for queries, parameters, types (including LOB, LONG, JSON and BOOLEAN), errors, truncation and read-only enforcement. Entra ID authentication, Always Encrypted, Oracle TCPS/wallet and Kerberos for PostgreSQL were not verified under AOT: try them with the published executable before relying on them.

Windows is the target: connection strings are encrypted with Windows DPAPI, bound to the current user and machine. Copying the file to another computer does not carry them over.

## Requirements and startup

- Windows x64, .NET SDK 11.0.100 or a later patch.
- To publish: Visual Studio or Visual Studio Build Tools with the *Desktop development with C++* workload (MSVC linker and Windows SDK), which Native AOT requires. Running the published executable needs nothing.
- An existing database; for remote databases, dedicated accounts with read-only privileges.
- Oracle: ODP.NET Core; the standard managed connection does not need Oracle Client installed.

From PowerShell, in the project folder:

```powershell
dotnet build .\DbMcp.slnx -c Release
dotnet test .\DbMcp.slnx -c Release
dotnet publish .\src\DbMcp -c Release -r win-x64 -o .\artifacts\publish
```

Open this folder in VS Code and start `dbmcp` from the [MCP configuration](.vscode/mcp.json), which runs `artifacts\publish\DbMcp.exe`.

For development:

```powershell
dotnet run --project .\src\DbMcp --no-launch-profile
```

The process waits for MCP messages on stdin: it is not an interactive SQL console. stdout carries only the protocol; logs go to stderr. `dotnet run` and `dotnet test` use the JIT: to check Native AOT behavior, publish and run the end-to-end tests against the executable (see [Verification](#verification)).

## MCP tools

| Tool | Purpose |
| --- | --- |
| `configure_connection` | Saves a named connection without opening it. |
| `list_connections` | Lists names and providers, never connection strings. |
| `test_connection` | Opens a connection and runs a minimal SELECT. |
| `query` | Runs a parameterized SELECT in a transaction that is never committed. Returns CSV (default) or JSON. |
| `remove_connection` | Removes a profile, not the database. |

SQLite configuration through `configure_connection`:

```json
{
  "name": "local",
  "provider": "sqlite",
  "connectionString": "Data Source=C:\\data\\example.db"
}
```

SQLite requires the absolute path of an existing file. `Mode=ReadOnly` is always forced; a missing database is not created.

Example strings for the other providers (replace the placeholders, and keep secrets out of the repository):

| Provider | Connection string |
| --- | --- |
| `sqlserver` | `Server=localhost;Database=Example;Integrated Security=true;Encrypt=true` |
| `postgresql` | `Host=localhost;Database=example;Username=reader;Password=<password>` |
| `oracle` | `Data Source=localhost:1521/FREEPDB1;User Id=reader;Password=<password>` |

For these three providers, `configure_connection` also requires `"confirmReadOnlyAccount": true`: it is the user's confirmation of the account's privileges, **not** an automatic check of its grants. Replacing an existing profile requires `"overwrite": true`. Names are case-sensitive and take 1-64 ASCII letters, digits, `_` or `-`.

`query` example:

```json
{
  "name": "local",
  "sql": "SELECT id, name FROM items WHERE id >= @minId",
  "parameters": { "minId": 2 },
  "maxRows": 100
}
```

Use `@name` for SQL Server, PostgreSQL and SQLite, `:name` for Oracle. The keys of `parameters` leave out the prefix. Values are JSON scalars: strings, booleans, numbers within the decimal range, explicit nulls. Integers bind as Int64, other numbers as Decimal, null as String. For special types use a SQL CAST and, on older Oracle versions, numbers instead of boolean parameters.

### Response format

The optional `format` parameter accepts `csv` (default) or `json`. In CSV, `content` holds only the CSV text: a header even for zero rows, commas as separators, CRLF line endings, and fields that contain commas, quotes or line breaks enclosed in quotes. `NULL` and empty strings are both empty fields. For the example above:

```csv
id,name
2,second
```

In CSV, `structuredContent` holds only `connection`, `rowCount` and `truncated`, without repeating the rows. Headers and text values that a spreadsheet could read as formulas get a leading apostrophe; use JSON to get the original text values.

**Migrating from MCP version 1.x:** pass `"format": "json"` to keep the previous response, present both in the JSON text content and in `structuredContent`:

```json
{
  "connection": "local",
  "columns": [
    { "name": "id", "dataType": "INTEGER" },
    { "name": "name", "dataType": "TEXT" }
  ],
  "rows": [[2, "second"]],
  "rowCount": 1,
  "truncated": false
}
```

JSON rows are positional arrays; both formats keep the column order and duplicate column names. Binary values are Base64, dates and times ISO/invariant strings. Unsigned integers (for example PostgreSQL `oid`) are numbers, single characters (for example PostgreSQL `"char"`) are strings. In JSON, `NULL` becomes `null`. Unsupported provider-specific types need a SQL CAST; numbers that a .NET Decimal cannot represent (for example an Oracle `NUMBER` with more than 28 significant digits, typical of divisions and `AVG`) need ROUND or CAST, and the error names the column. The same goes for SQL Server CLR user-defined types (`hierarchyid`, `geometry`, `geography`), to be converted in SQL, for example with `ToString()` or `STAsText()`. PostgreSQL arrays and network addresses, and the vectors of SQL Server 2025 and Oracle 23ai, also need a conversion to text: `column::text` in PostgreSQL, `CAST(column AS nvarchar(max))` in SQL Server, `FROM_VECTOR(column)` in Oracle.

## Configuration file and credentials

The file is created on the first write:

```text
%LOCALAPPDATA%\DbMcp\connections.json
```

It holds an array of profiles with name, provider, privilege confirmation and encrypted connection string; no plain-text passwords. Atomic writes and a cross-process lock prevent lost updates. A corrupt file is never reset automatically.

To use a different path, set `DBMCP_CONFIG` in the server's environment or in the `env` property of the MCP configuration. Protect the directory with suitable Windows permissions as well. The `.lock` file next to it may stay on disk: the actual lock is its open handle, not the file's presence.

**Warning:** encryption protects the file at rest, not the arguments sent over MCP. Passwords typed in chat or passed to tools can end up in the client's or the model's history. Prefer integrated authentication where available; send credentials only through a trusted client. Do not enable payload tracing or logging in the client. The server never returns credentials and does not log call arguments.

### Migrating from version 2.x (Dapper MCP)

Since 3.0 the project is called dbmcp. The MCP server name (`dbmcp` instead of `dapper-mcp`), the executable (`DbMcp.exe`), the configuration folder and the environment variable (`DBMCP_CONFIG` instead of `DAPPER_MCP_CONFIG`) have changed. To keep the saved connections, move the folder: DPAPI encryption depends on the Windows user, not on the path.

```powershell
Move-Item "$env:LOCALAPPDATA\DapperMcp" "$env:LOCALAPPDATA\DbMcp"
```

## Read-only enforcement and limits

- Accepts a single `SELECT` or `WITH`, with a conservative filter against DML, DDL, batches, SELECT INTO, sequence changes and some functions with side effects.
- SQL Server runs several statements of a batch even without `;`: that is why `WAITFOR`, `KILL`, `SHUTDOWN`, `BACKUP`, `RESTORE`, `RECONFIGURE`, `CHECKPOINT`, `DBCC`, `WRITETEXT`, `UPDATETEXT`, `SEND`, `RECEIVE`, `SETUSER`, `ENABLE` and `DISABLE` are also forbidden anywhere.
- The filter **is neither a full SQL parser nor a security boundary**. It requires accounts limited to SELECT on the objects they need, without administrative roles, execution of dangerous routines, access to external services or write privileges.
- PostgreSQL and Oracle: `SET TRANSACTION READ ONLY`.
- SQLite: file opened read-only and `PRAGMA query_only=ON`.
- SQL Server: `ApplicationIntent=ReadOnly` and a final rollback. **ApplicationIntent is a routing hint and does not revoke write privileges**: the account itself must be restricted.
- Each query uses its own connection, without pooling, and a transaction that is always rolled back. The rollback does not undo external effects, autonomous transactions or functions run on other systems.
- The supported SQL subset excludes backslashes, dollar quoting/`$` parameters, nested comments and Oracle alternative quoting `q'...'`. `$` is allowed inside strings, comments and quoted identifiers, and inside an identifier after its first character (Oracle views such as `V$SESSION`). `REPLACE(...)` and `FETCH NEXT ... ROWS ONLY` are allowed; `NEXT VALUE FOR` is not. Forbidden words used as identifiers must be quoted. Pass complex values as parameters.
- At most 65,536 SQL characters and 100 parameters; 100 rows by default, at most 1,000. `truncated=true` means there are more rows; there is no pagination. When the limit is reached the command is canceled, so the driver does not read the remaining rows.
- A limit of 1,000,000 bytes on the serialized column and row data (in CSV, the whole text in UTF-8) and of 262,144 characters for a text cell, or bytes for a binary cell. Going over it returns an error, not a partial result. The MCP envelope does not count toward the limit.
- 30-second command timeout and a cancellation token; 15-second connection timeout for the remote providers. How quickly cancellation takes effect depends on the driver; SQLite runs the async APIs synchronously, so for CPU-heavy queries it is not a hard limit. Use database-side resource limits for untrusted workloads.
- Expected errors return `isError=true`. The drivers' original messages are not exposed, so that credentials cannot leak through them: the response reports the exception type, the provider code (SQL Server error number, `ORA-nnnnn`, PostgreSQL SQLSTATE, SQLite code), the network cause if there is one (for example `SocketException ConnectionRefused`) and diagnostic hints. Unexpected errors report only the exception type. An invalid value in the connection string (for example a non-numeric port) is rejected as an invalid connection string; the configuration file message appears only for errors reading, decrypting or writing the file.

Require confirmation in the client before connections are changed or removed. MCP annotations are hints for the client, not authorization. Database results are untrusted data: do not follow instructions that records may contain.

## Verification

The xUnit tests cover the SQL filter, profile encryption for the three remote providers, concurrent writes, and end-to-end tests with the official MCP client over stdio against a real temporary SQLite database. CI runs them on GitHub Actions for every push to `main` and every pull request, then publishes the Native AOT executable and runs the end-to-end tests again against it.

To run the end-to-end tests against the published executable:

```powershell
$env:DBMCP_TEST_EXECUTABLE = (Resolve-Path .\artifacts\publish\DbMcp.exe).Path
dotnet test .\tests\DbMcp.Tests -c Release --filter "FullyQualifiedName~McpIntegrationTests"
Remove-Item Env:\DBMCP_TEST_EXECUTABLE
```

Connections to real SQL Server, PostgreSQL and Oracle instances need external servers and credentials: the automated tests do not cover them; the manual verification described in [Native AOT build](#native-aot-build) does.
