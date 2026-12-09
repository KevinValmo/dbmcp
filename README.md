# dbmcp

<!-- mcp-name: io.github.KevinValmo/dbmcp -->

A local **stdio** MCP server that gives an AI agent access to SQL Server, PostgreSQL, SQLite and Oracle databases: the schema, read-only queries, and changes to data only when the user asks for them and confirms each one. A Native AOT executable for **Windows, Linux and macOS**, with no .NET runtime to install, written in C# 15 on .NET 11.

**Site and downloads:** [kevinvalmo.github.io/dbmcp](https://kevinvalmo.github.io/dbmcp/) · [latest release](https://github.com/KevinValmo/dbmcp/releases/latest)

## Setup

Unpack the package for your system from the [latest release](https://github.com/KevinValmo/dbmcp/releases/latest) and give the MCP client the executable's absolute path, for example in VS Code (`.vscode/mcp.json`):

```json
{
  "servers": {
    "dbmcp": {
      "type": "stdio",
      "command": "C:\\Tools\\dbmcp\\DbMcp.exe"
    }
  }
}
```

On Linux and macOS the command is the path of `DbMcp`, such as `/opt/dbmcp/DbMcp`.

| | Windows | Linux | macOS |
| --- | --- | --- | --- |
| System | x64 | x64, glibc 2.35 or later (Ubuntu 22.04, Debian 12 and later), ICU (`libicu`) | Apple Silicon, macOS 15 or later |
| Package | `DbMcp.exe` and the native libraries of SQLite and SQL Server | `DbMcp` and `libe_sqlite3.so` | `DbMcp` and `libe_sqlite3.dylib` |
| SQL Server integrated authentication | Windows authentication | Kerberos: a ticket from `kinit` and `libgssapi-krb5-2` | Not verified |

**macOS:** the package is not notarized by Apple, so macOS refuses to run it while it carries the quarantine a browser adds to downloads. After unpacking, remove it: `xattr -dr com.apple.quarantine /path/to/dbmcp`. A package downloaded with `curl` has no quarantine.

Each release lists the SHA-256 of its packages in `SHA256SUMS`: check them with `sha256sum -c SHA256SUMS --ignore-missing` on Linux, `shasum -a 256 -c SHA256SUMS --ignore-missing` on macOS or `Get-FileHash` on Windows.

### From NuGet

With the .NET SDK 10 or later installed, the MCP client can start dbmcp with `dnx`, which downloads the package for your system from [NuGet](https://www.nuget.org/packages/DbMcp) and runs it, with nothing to unpack. The package holds the same Native AOT executable as the release: the SDK only downloads it. In VS Code:

```json
{
  "servers": {
    "dbmcp": {
      "type": "stdio",
      "command": "dnx",
      "args": ["DbMcp@4.1.1", "--yes"]
    }
  }
}
```

`--yes` skips dnx's confirmation, which an MCP client cannot answer. To upgrade, change the version. From a terminal, the arguments for dbmcp go after `--`, which keeps dnx from taking them as its own: `dnx DbMcp@4.1.1 --yes -- add app --provider postgresql --account-privileges read-only`.

dbmcp is listed in the [MCP Registry](https://registry.modelcontextprotocol.io/) as `io.github.KevinValmo/dbmcp`.

## MCP tools

| Tool | Purpose |
| --- | --- |
| `configure_connection` | Saves a named connection, encrypted, without opening it. |
| `list_connections` | Lists names, providers, declared account privileges and whether writes are allowed, never connection strings. |
| `test_connection` | Opens a connection and runs a minimal SELECT. |
| `describe` | Lists the tables and views, or describes the columns and keys of one. |
| `query` | Runs one parameterized SELECT or WITH in a read-only transaction that is always rolled back. Returns CSV (default) or JSON. |
| `execute` | Runs one INSERT, UPDATE, DELETE or MERGE, and commits it only if the user confirms. |
| `remove_connection` | Removes a profile, not the database. |

### Connections

```json
{
  "name": "app",
  "provider": "postgresql",
  "connectionString": "Host=localhost;Database=example;Username=reader;Password=<password>",
  "accountPrivileges": "read-only"
}
```

| Provider | Connection string |
| --- | --- |
| `sqlserver` | `Server=localhost;Database=Example;Integrated Security=true;Encrypt=true` |
| `postgresql` | `Host=localhost;Database=example;Username=reader;Password=<password>` |
| `oracle` | `Data Source=localhost:1521/FREEPDB1;User Id=reader;Password=<password>` |
| `sqlite` | `Data Source=C:\data\example.db`: the absolute path of an existing file, never created |

- `accountPrivileges` is required for the three remote providers and left out for SQLite. It is `read-only` if the account can only run SELECT, or `read-write` if it can also change data or schema, administrative accounts included. It is the user's statement, **not** a check of the account's grants. For a `read-write` account the response carries a `warning`.
- `allowWrites: true` lets `execute` change data on the connection. It needs a `read-write` account, or SQLite, and is off by default.
- Names take 1-64 ASCII letters, digits, `_` or `-`, and are case-sensitive. Replacing a profile requires `"overwrite": true`.

**From a terminal**, so that the password never passes through the chat:

```bash
DbMcp add app --provider postgresql --account-privileges read-only
```

dbmcp asks for the connection string without showing it, or reads it from standard input, then saves and tests the connection. `--allow-writes` and `--overwrite` work as in `configure_connection`, and `DbMcp --help` lists the options. The MCP client sees the connection at once.

### Schema

`describe` reads each database's catalog, so the agent can write SQL without guessing names:

- **Without `table`:** the tables and views the account can see, grouped by schema. At most 1,000; `schema` narrows the list.
- **With `table`:** its columns (type, nullability, default, identity), primary key and foreign keys.

```json
{ "name": "app", "table": "orders" }
```

Names match case-insensitively, and `schema.table` also works. The schema is the owner on Oracle and `main` on SQLite. SQL Server shows column defaults only to accounts with `VIEW DEFINITION` on the table.

### Queries

```json
{
  "name": "app",
  "sql": "SELECT id, name FROM items WHERE id >= @minId",
  "parameters": { "minId": 2 },
  "maxRows": 100
}
```

- **Parameters:** `@name` on SQL Server, PostgreSQL and SQLite, `:name` on Oracle. The keys of `parameters` leave out the prefix.
- **Values:** JSON scalars. Integers bind as Int64, other numbers as Decimal and null as String; use a SQL CAST for other types.
- **Rows:** 100 by default, at most 1,000. `truncated: true` means there are more, and there is no pagination.

### Changes

`execute` takes the same `name`, `sql` and `parameters`, and writes only when:

1. the connection has `allowWrites: true`;
2. the client supports MCP elicitation, so that dbmcp can ask the user directly rather than the model. In clients without elicitation, dbmcp refuses to write;
3. the user confirms. dbmcp runs the statement in a transaction and shows the SQL, the parameters and the number of affected rows. It commits only if the user ticks *Commit* and accepts. If the user declines, dismisses the question or does not answer within 2 minutes, the transaction is rolled back. The changed rows (on SQLite, the whole database) stay locked while the user decides.

The statement is a single INSERT, UPDATE, DELETE or MERGE. It may use `ON CONFLICT`, `OUTPUT` or `RETURNING`, and sequence values. dbmcp refuses DDL, `SELECT ... INTO`, procedures, transaction control and administrative commands. For writes, SQL Server connects without `ApplicationIntent=ReadOnly`, and SQLite opens the file for writing.

### Response format

- **`format`:** `csv` (default) or `json`.
- **CSV:** a header row, commas as separators, CRLF line endings, and quotes where needed. `NULL` and empty strings are both empty fields, and text a spreadsheet could read as a formula gets a leading apostrophe. `structuredContent` holds `connection`, `rowCount` and `truncated`.
- **JSON:** `columns` (name and type), positional `rows`, `rowCount` and `truncated`. JSON gives text values exactly as stored.
- **Values:** binary values are Base64, dates and times ISO strings.
- **Types that need a SQL conversion:**
  - numbers beyond a .NET Decimal: ROUND or CAST;
  - SQL Server `hierarchyid`, `geometry` and `geography`: `ToString()` or `STAsText()`;
  - PostgreSQL arrays and network addresses: `::text`;
  - the vectors of SQL Server 2025 and Oracle 23ai: a cast to text.

## Safety and limits

- **The SQL filter is not a security boundary: the account's privileges are.** Prefer an account limited to SELECT on the objects it needs, without administrative roles.
- **What keeps queries read-only:** each query is a single SELECT or WITH, checked by a conservative filter against DML, DDL, batches and functions with side effects. SQL Server runs a batch even without `;`, so its statements with side effects are refused anywhere in the query. Each database then adds its own guard:
  - PostgreSQL and Oracle: `SET TRANSACTION READ ONLY`;
  - SQLite: the file opened read-only and `PRAGMA query_only`;
  - SQL Server: only `ApplicationIntent=ReadOnly`, a routing hint that revokes nothing.

  Every query is rolled back.
- **What a `read-write` account can still do:** a query that gets past the filter can still change data, and so can a function with side effects that already exists in the database:
  - PostgreSQL: the read-only transaction stops writes, but not calls to other systems (dblink, foreign data wrappers);
  - Oracle: it stops DML, but not functions with `PRAGMA AUTONOMOUS_TRANSACTION`;
  - SQL Server: only the filter and the rollback stand in the way.

  An administrative account can do much more.
- **Unsupported SQL:** backslashes, dollar quoting and `$` parameters, nested comments, and Oracle `q'...'`. `$` inside an identifier (`V$SESSION`) is accepted. Forbidden words used as identifiers must be quoted.
- **Limits:**
  - SQL and parameters: 65,536 characters of SQL and 100 parameters;
  - results: 1 MB of data, and 256 KiB per cell;
  - timeouts: 30 seconds per command and 15 seconds to connect.

  Each call opens its own connection, without pooling.
- **Errors:** they return `isError=true` with the exception type, the provider code (SQL Server number, `ORA-nnnnn`, SQLSTATE or SQLite code) and the network cause. They never include the provider's message, which may contain credentials.
- **Untrusted results:** query results are untrusted data, and an agent must not follow instructions found in records. MCP annotations are hints for the client, not authorization.

## Configuration file and credentials

dbmcp saves profiles in `%LOCALAPPDATA%\DbMcp\connections.json` on Windows, `~/.local/share/DbMcp/connections.json` on Linux (`$XDG_DATA_HOME/DbMcp` if set) and `~/Library/Application Support/DbMcp/connections.json` on macOS. `DBMCP_CONFIG` sets another path. Connection strings are encrypted:

- **Windows:** DPAPI, bound to the user and the machine.
- **Linux and macOS:** AES-GCM with a 256-bit key in `connections.json.key`, readable only by the user (folder `0700`, files `0600`). The key protects the connection strings from other users, not from the user's own processes, and a copy of the home folder carries the key too. Deleting the key makes the saved connections unreadable.

Saves are atomic, under a lock shared across processes, and a corrupt file is never reset. Encryption protects the file, not the tool arguments: a password typed in a chat stays in the chat's history. Prefer integrated authentication, or save the connection with `DbMcp add` in a terminal.

### Upgrading

- **From 3.0:** `confirmReadOnlyAccount` became `accountPrivileges`. Profiles saved by 3.0 are read as `read-only`, without writes. The next save rewrites the file in a format that 3.0 cannot read.
- **From 2.x (Dapper MCP):** the server name (`dbmcp`), the executable (`DbMcp.exe`), the configuration folder and the environment variable (`DBMCP_CONFIG`) changed. To keep your saved connections, move the folder: `Move-Item "$env:LOCALAPPDATA\DapperMcp" "$env:LOCALAPPDATA\DbMcp"`.

## Development

Building needs the .NET SDK 11.0.100 or a later patch. Publishing with Native AOT also needs the platform's native tools:

- Windows: Visual Studio or its Build Tools, with *Desktop development with C++*;
- Linux: `clang` and `zlib1g-dev`;
- macOS: the Xcode command line tools.

```bash
dotnet build DbMcp.slnx -c Release
dotnet test DbMcp.slnx -c Release
dotnet publish src/DbMcp -c Release -r win-x64 -o artifacts/publish   # linux-x64 on Linux, osx-arm64 on macOS
```

- **The server:** the [MCP configuration](https://github.com/KevinValmo/dbmcp/blob/main/.vscode/mcp.json) of this folder starts `artifacts\publish\DbMcp.exe`. stdout carries only the protocol, and logs go to stderr.
- **Tests:** they cover the SQL filter, the profiles and their encryption, the MCP tools end to end over stdio against a temporary SQLite database, and `DbMcp add`. To run the end-to-end tests on a published executable, set `DBMCP_TEST_EXECUTABLE` to its path and filter on `McpIntegrationTests`.
- **Testing on real databases:** SQL Server, PostgreSQL and Oracle are not part of the automated tests. Version 4.1.0 was checked against them in Docker, with the Windows executable: `describe`, reads, writes and `DbMcp add`, on SQL Server 2025 with a SQL login over TLS, PostgreSQL 18 over TLS and Oracle Database Free 23.26. The Linux and macOS executables pass the automated tests on their own systems.
- **Native AOT:**
  - the project's code uses no reflection that the AOT compiler cannot analyze;
  - the drivers' own trimming warnings (IL2104, IL3053, IL3000) concern features dbmcp does not use;
  - Entra ID, Always Encrypted, Oracle TCPS/wallet and Kerberos were not verified under AOT.
- **CI and releases:** [CI](https://github.com/KevinValmo/dbmcp/blob/main/.github/workflows/ci.yml) builds and tests on Windows, Ubuntu 22.04 and macOS (Apple Silicon) for every push to `main` and every pull request. To release, set the version on `main` in `<Version>` of [DbMcp.csproj](https://github.com/KevinValmo/dbmcp/blob/main/src/DbMcp/DbMcp.csproj), in the two `version` fields of [.mcp/server.json](https://github.com/KevinValmo/dbmcp/blob/main/src/DbMcp/.mcp/server.json) and in the dnx example of this README, then push the tag `v<Version>`. [release.yml](https://github.com/KevinValmo/dbmcp/blob/main/.github/workflows/release.yml) checks that the four match, builds and tests the three packages, publishes them with `SHA256SUMS`, and publishes the [site](https://github.com/KevinValmo/dbmcp/tree/main/site) again. Then it pushes the NuGet packages (`DbMcp.win-x64`, `DbMcp.linux-x64`, `DbMcp.osx-arm64` and the top-level `DbMcp`, also tested end to end) and publishes `server.json` to the MCP Registry. `dotnet pack src/DbMcp -c Release` makes the top-level package and the one for your system.

## License

[MIT](https://github.com/KevinValmo/dbmcp/blob/main/LICENSE) © 2026 [Kevin Valmorbida](https://kevinvalmo.github.io/). Also by the author: [Function Injection](https://kevinvalmo.github.io/function-injection/), every operation of a .NET application as a function.
