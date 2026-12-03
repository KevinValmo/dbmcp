# dbmcp

A local **stdio** MCP server, written in **C# 15 / .NET 11**, that configures database connections and runs read-only queries through ADO.NET. It runs on **Windows and Linux** (x64), as a native executable with no .NET runtime to install.

Databases: SQL Server, PostgreSQL, SQLite and Oracle Database.

**Site and downloads:** [kevinvalmo.github.io/dbmcp](https://kevinvalmo.github.io/dbmcp/) · [latest release](https://github.com/KevinValmo/dbmcp/releases/latest)

## Repository layout

| Path | Contents |
| --- | --- |
| [src/DbMcp](src/DbMcp) | The MCP server |
| [tests/DbMcp.Tests](tests/DbMcp.Tests) | xUnit tests, unit and end-to-end over stdio |
| [Directory.Build.props](Directory.Build.props) | Settings shared by every project (framework, language version, warnings as errors) |
| [Directory.Packages.props](Directory.Packages.props) | Versions of every NuGet package (central package management): projects reference packages without a version |
| [.vscode/mcp.json](.vscode/mcp.json) | MCP configuration for VS Code, which starts the published executable |
| [.github/workflows/ci.yml](.github/workflows/ci.yml) | CI on Windows and Linux for every push to `main` and every pull request: build, tests, Native AOT publish and end-to-end tests on the published executable |
| [.github/workflows/release.yml](.github/workflows/release.yml) | The release of a `v*` tag: packages for Windows and Linux, built and tested on each system, with their SHA-256 (see [Releases](#releases)) |
| [site](site) | The [site](https://kevinvalmo.github.io/dbmcp/), published on GitHub Pages by [pages.yml](.github/workflows/pages.yml) with the latest release written into it |
| [tools/og-image](tools/og-image) | The source of the image social networks show when the site is shared |

The server version is `<Version>` in [DbMcp.csproj](src/DbMcp/DbMcp.csproj).

## Native AOT build

The server is published as a **Native AOT** executable: machine code, startup in about 100 ms instead of about 300 with the JIT, and no .NET runtime to install. On Windows the publish folder holds `DbMcp.exe` and two native driver libraries that ship with it, `e_sqlite3.dll` (SQLite) and `Microsoft.Data.SqlClient.SNI.dll` (SQL Server); on Linux, `DbMcp` and `libe_sqlite3.so`. `DbMcp.pdb` and `DbMcp.dbg` are only for debugging.

- The project's own code uses no reflection the compiler cannot analyze: JSON serialization is generated at compile time ([DbMcpJsonContext.cs](src/DbMcp/DbMcpJsonContext.cs)), and the trimming/AOT analyzers run on every build, with warnings treated as errors.
- The SqlClient and ODP.NET drivers, and System.Configuration.ConfigurationManager, which they depend on, produce trimming/AOT warnings of their own (IL2104, IL3053, IL3000). They concern features dbmcp does not use, such as Entra ID authentication, Always Encrypted, Oracle UDTs, `.config` files and tracing. They stay visible in the `dotnet publish` output but do not fail it.
- ODP.NET sets `InitialLONGFetchSize` by looking up the properties of `OracleCommand` through reflection: the project preserves them with `[DynamicDependency]`. Without it, every Oracle query would fail with `NullReferenceException`.
- Version 3.0 was verified against real databases in Docker (PostgreSQL 18 with TLS, SQL Server 2025 with a SQL login and TLS, Oracle Database Free 23.26) and on SQLite: the responses match the JIT build's for queries, parameters, types (including LOB, LONG, JSON and BOOLEAN), errors, truncation and read-only enforcement. The Linux executable gives the same responses except in two places: the network cause of a failed TLS handshake with SQL Server (`IOException` instead of `Win32Exception 10054`), and Oracle `TIMESTAMP WITH LOCAL TIME ZONE` values, which follow the time zone of the machine running dbmcp. Entra ID authentication, Always Encrypted, Oracle TCPS/wallet and Kerberos (for PostgreSQL, and for SQL Server on Linux) were not verified under AOT: try them with the published executable before relying on them.

## Platforms

| | Windows | Linux |
| --- | --- | --- |
| Architecture | x64 | x64, glibc 2.35 or later (Ubuntu 22.04, Debian 12 and later) |
| Connection strings | Encrypted with DPAPI, bound to the user and the machine | Encrypted with AES-GCM; the key is a file next to the configuration that only the user can read |
| Configuration | `%LOCALAPPDATA%\DbMcp\connections.json` | `~/.local/share/DbMcp/connections.json` (`$XDG_DATA_HOME/DbMcp` if set) |
| Integrated authentication for SQL Server | Windows authentication | Kerberos: a ticket from `kinit` and the Kerberos libraries (`libgssapi-krb5-2`) |
| Runtime | Nothing to install | ICU (`libicu`), which most distributions install |

macOS is not supported.

## Requirements and startup

- Windows x64 or Linux x64, .NET SDK 11.0.100 or a later patch.
- To publish with Native AOT, the platform's native tools: on Windows, Visual Studio or Visual Studio Build Tools with the *Desktop development with C++* workload (MSVC linker and Windows SDK); on Linux, `clang` and `zlib1g-dev` (`sudo apt-get install clang zlib1g-dev` on Ubuntu and Debian). Running the published executable needs nothing more than the [platform](#platforms) itself.
- An existing database; for remote databases, dedicated accounts with read-only privileges.
- Oracle: ODP.NET Core; the standard managed connection does not need Oracle Client installed.

From PowerShell, in the project folder:

```powershell
dotnet build .\DbMcp.slnx -c Release
dotnet test .\DbMcp.slnx -c Release
dotnet publish .\src\DbMcp -c Release -r win-x64 -o .\artifacts\publish
```

On Linux:

```bash
dotnet build DbMcp.slnx -c Release
dotnet test DbMcp.slnx -c Release
dotnet publish src/DbMcp -c Release -r linux-x64 -o artifacts/publish
```

Open this folder in VS Code and start `dbmcp` from the [MCP configuration](.vscode/mcp.json), which runs `artifacts\publish\DbMcp.exe`; on Linux, change `command` to `${workspaceFolder}/artifacts/publish/DbMcp`. A released executable goes in the MCP configuration of any client the same way, by its absolute path:

```json
{
  "servers": {
    "dbmcp": {
      "type": "stdio",
      "command": "/opt/dbmcp/DbMcp"
    }
  }
}
```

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
Windows: %LOCALAPPDATA%\DbMcp\connections.json
Linux:   ~/.local/share/DbMcp/connections.json
```

It holds an array of profiles with name, provider, privilege confirmation and encrypted connection string; no plain-text passwords. Atomic writes and a cross-process lock prevent lost updates. A corrupt file is never reset automatically.

How the connection strings are encrypted:

- **Windows:** DPAPI, bound to the current user and machine. Copying the file to another computer, or opening it as another user, does not carry them over.
- **Linux:** AES-GCM with a 256-bit key, created on the first save in `connections.json.key`, next to the file. The folder is created with mode `0700`, the configuration and the key with `0600`; dbmcp refuses a key that other users can read. The key keeps the connection strings from the other users of the machine. Like DPAPI, it does not keep them from the user's own processes; unlike DPAPI, a copy of the disk or of the home folder carries the key too, unless the disk is encrypted. Deleting the key makes the saved connections unreadable: save them again.

To use a different path, set `DBMCP_CONFIG` in the server's environment or in the `env` property of the MCP configuration; on Linux the key follows it (`<path>.key`). On Windows, protect the directory with suitable permissions as well. The `.lock` file next to it may stay on disk: the actual lock is its open handle, not the file's presence.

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

The xUnit tests cover the SQL filter, profile encryption for the three remote providers, concurrent writes, the permissions of the key and of the configuration on Linux, and end-to-end tests with the official MCP client over stdio against a real temporary SQLite database. CI runs them on GitHub Actions, on Windows and on Ubuntu 22.04, for every push to `main` and every pull request, then publishes the Native AOT executable and runs the end-to-end tests again against it.

To run the end-to-end tests against the published executable:

```powershell
$env:DBMCP_TEST_EXECUTABLE = (Resolve-Path .\artifacts\publish\DbMcp.exe).Path
dotnet test .\tests\DbMcp.Tests -c Release --filter "FullyQualifiedName~McpIntegrationTests"
Remove-Item Env:\DBMCP_TEST_EXECUTABLE
```

On Linux:

```bash
DBMCP_TEST_EXECUTABLE="$PWD/artifacts/publish/DbMcp" dotnet test tests/DbMcp.Tests -c Release --filter "FullyQualifiedName~McpIntegrationTests"
```

Connections to real SQL Server, PostgreSQL and Oracle instances need external servers and credentials: the automated tests do not cover them; the manual verification described in [Native AOT build](#native-aot-build) does.

## Releases

Each [release](https://github.com/KevinValmo/dbmcp/releases) holds the two packages and their checksums:

| File | Contents |
| --- | --- |
| `dbmcp-<version>-win-x64.zip` | `DbMcp.exe` and the native libraries of SQLite and SQL Server |
| `dbmcp-<version>-linux-x64.tar.gz` | A `dbmcp-<version>-linux-x64` folder with `DbMcp` and `libe_sqlite3.so` |
| `SHA256SUMS` | The SHA-256 of both packages |

To check a download, in the folder that holds it: `sha256sum -c SHA256SUMS --ignore-missing` on Linux, `Get-FileHash .\dbmcp-<version>-win-x64.zip` on Windows, to compare with the line in `SHA256SUMS`.

To publish a version, set `<Version>` in [DbMcp.csproj](src/DbMcp/DbMcp.csproj), merge it into `main`, then tag that commit:

```bash
git tag v3.0.0
git push origin v3.0.0
```

[release.yml](.github/workflows/release.yml) checks that the tag matches `<Version>` and is on `main`, builds and tests on Windows and on Linux, runs the end-to-end tests on each executable, uploads the packages and `SHA256SUMS` to the release, and publishes the site again so that its download links name the new version.

## License

[MIT](LICENSE) © 2026 [Kevin Valmorbida](https://kevinvalmo.github.io/). Also by the author: [Function Injection](https://kevinvalmo.github.io/function-injection/), every operation of a .NET application as a function.
