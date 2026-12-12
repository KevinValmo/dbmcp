[![dbmcp, MCP server for Windows, Linux and macOS: your AI agent reads your databases, and changes data only when you confirm.](https://raw.githubusercontent.com/KevinValmo/dbmcp/main/site/og-image.png)](https://kevinvalmo.github.io/dbmcp/)

# dbmcp

<!-- mcp-name: io.github.KevinValmo/dbmcp -->

[![M8ven Score](https://m8ven.ai/badge/mcp/kevinvalmo-dbmcp-tu2p26?v=35f772deca008a7b0e1e8f426e5498f3)](https://m8ven.ai/mcp/kevinvalmo-dbmcp-tu2p26?s=readme) [![dbmcp on mcprush](https://mcprush.com/badge/kevinvalmo-dbmcp/score.svg)](https://mcprush.com/to/kevinvalmo-dbmcp?ref=badge)

An MCP server that lets an AI agent work with SQL Server, PostgreSQL, SQLite and Oracle databases: it reads the schema, runs read-only queries, and changes data only when you ask for it and confirm each change. A native executable for Windows, Linux and macOS, with no .NET runtime to install.

[Site](https://kevinvalmo.github.io/dbmcp/) · [Releases](https://github.com/KevinValmo/dbmcp/releases/latest) · [NuGet](https://www.nuget.org/packages/DbMcp)

## Install

**With the .NET SDK 10 or later**, add dbmcp to your MCP client. In VS Code, with a click, for the latest version:

[![Install in VS Code](https://img.shields.io/badge/VS_Code-Install_dbmcp-0098FF?logo=visualstudiocode&logoColor=white)](https://vscode.dev/redirect/mcp/install?name=dbmcp&config=%7B%22type%22%3A%22stdio%22%2C%22command%22%3A%22dnx%22%2C%22args%22%3A%5B%22DbMcp%22%2C%22--yes%22%5D%7D) [![Install in VS Code Insiders](https://img.shields.io/badge/VS_Code_Insiders-Install_dbmcp-24bfa5?logo=visualstudiocode&logoColor=white)](https://vscode.dev/redirect/mcp/install?name=dbmcp&config=%7B%22type%22%3A%22stdio%22%2C%22command%22%3A%22dnx%22%2C%22args%22%3A%5B%22DbMcp%22%2C%22--yes%22%5D%7D&quality=insiders)

or in `.vscode/mcp.json`:

```json
{
  "servers": {
    "dbmcp": {
      "type": "stdio",
      "command": "dnx",
      "args": ["DbMcp@4.1.3", "--yes"]
    }
  }
}
```

**Without .NET**, download the package for your system from the [latest release](https://github.com/KevinValmo/dbmcp/releases/latest), unpack it and give the client the path of the executable:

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

It runs on Windows x64, Linux x64 (glibc 2.35 or later, as on Ubuntu 22.04 and Debian 12, and `libicu`) and macOS 15 or later on Apple Silicon. macOS blocks a package downloaded with a browser until you remove its quarantine: `xattr -dr com.apple.quarantine /path/to/dbmcp`.

## First connection

Save it from a terminal, so that the password never passes through the chat:

```bash
DbMcp add shop --provider postgresql --account-privileges read-only
```

With NuGet, the command is `dnx DbMcp --yes -- add shop --provider postgresql --account-privileges read-only`. dbmcp asks for the connection string without showing it, saves it encrypted and tests it. You can also ask the agent to save a connection.

| Provider | Connection string |
| --- | --- |
| `sqlserver` | `Server=localhost;Database=Shop;Integrated Security=true;Encrypt=true` |
| `postgresql` | `Host=localhost;Database=shop;Username=reader;Password=<password>` |
| `oracle` | `Data Source=localhost:1521/FREEPDB1;User Id=reader;Password=<password>` |
| `sqlite` | `Data Source=C:\data\shop.db`, the absolute path of an existing file |

`--account-privileges` is `read-only` if the account can only read, or `read-write` if it can also change data. SQLite has no accounts: leave it out.

## MCP tools

| Tool | What it does |
| --- | --- |
| `configure_connection` | Saves a connection. |
| `list_connections` | Lists the saved connections, never their connection strings. |
| `test_connection` | Checks that a connection works. |
| `describe` | Lists the tables and views, or describes the columns and keys of one. |
| `query` | Runs a read-only SELECT and returns CSV or JSON. |
| `execute` | Changes data, after you confirm. |
| `remove_connection` | Removes a saved connection, not the database. |

## Query results

`query` returns CSV by default, or JSON with `format=json`. Numbers stay numbers, dates and timestamps come in ISO 8601, binary data in Base64.

PostgreSQL arrays of such values, such as `text[]`, `int[]` and `uuid[]`, are JSON arrays, with `null` for a NULL element and nested arrays for more dimensions. So are the vectors of SQL Server 2025 and Oracle's FLOAT32, FLOAT64 and INT8 vectors. A CSV cell holds the array as JSON.

PostgreSQL types with no JSON form, and arrays of them, come as the text psql shows: pgvector's `vector` as `[1,2.5,-3]`, `inet`, ranges, `tsvector`, geometric types, bit strings and `hstore`. None of these needs a cast. A value with no .NET equivalent, such as a PostgreSQL numeric with more than 28 significant digits or an interval with months, gives an error that names the column and says what to convert it to.

## Changes to data

`execute` runs one INSERT, UPDATE, DELETE or MERGE, and only if:

1. the connection was saved with `--allow-writes` (`allowWrites` when the agent saves it), which needs a `read-write` account or SQLite;
2. your MCP client can ask you to confirm (MCP elicitation);
3. you confirm, after seeing the SQL and the number of rows it changes.

Otherwise nothing is saved. `execute` refuses CREATE, ALTER, DROP and other DDL.

Some clients declare elicitation but decline the request on their own when they cannot show it. Claude Code's VS Code extension (version 2.1.345) shows it only in its new look: turn on `claudeCode.newLook` in your user settings and reload the window. In the classic look it asks you only for its permission to run `execute`, then declines dbmcp's request without showing it, and nothing is saved. Claude Code in a terminal always shows it.

## Safety and limits

- Queries are read-only: dbmcp checks each one, uses the database's read-only mode where there is one, and rolls it back.
- That check is not a security boundary: the account's privileges are. Give dbmcp an account that can only read, unless you want the agent to change data.
- A query returns at most 1,000 rows and 1 MB, and stops after 30 seconds.
- Connections are saved in `%LOCALAPPDATA%\DbMcp` on Windows, `~/.local/share/DbMcp` on Linux and `~/Library/Application Support/DbMcp` on macOS (`DbMcp --help` shows the path), with the connection string encrypted for your user.
- dbmcp collects no data and has no telemetry: it connects only to the databases you save. See the [privacy policy](https://kevinvalmo.github.io/dbmcp/privacy.html).

## Development

[CONTRIBUTING.md](https://github.com/KevinValmo/dbmcp/blob/main/CONTRIBUTING.md) covers the build, the tests and releases.

## License

[MIT](https://github.com/KevinValmo/dbmcp/blob/main/LICENSE) © 2026 [Kevin Valmorbida](https://kevinvalmo.github.io/).
