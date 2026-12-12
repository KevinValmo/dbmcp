# Contributing to dbmcp

How to build, test and release dbmcp. Using it is covered by the [README](README.md).

## Build

Building needs the .NET SDK 11.0.100 or a later patch ([global.json](global.json)). Publishing with Native AOT also needs the platform's native tools:

- Windows: Visual Studio or its Build Tools, with *Desktop development with C++*;
- Linux: `clang` and `zlib1g-dev`;
- macOS: the Xcode command line tools.

```bash
dotnet build DbMcp.slnx -c Release
dotnet test DbMcp.slnx -c Release
dotnet publish src/DbMcp -c Release -r win-x64 -o artifacts/publish   # linux-x64 on Linux, osx-arm64 on macOS
dotnet pack src/DbMcp -c Release -o artifacts/nuget                    # the top-level NuGet package and the one for this system
```

The [MCP configuration](.vscode/mcp.json) of this folder starts `artifacts\publish\DbMcp.exe`. stdout carries only the protocol, and logs go to stderr.

## Tests

The tests cover:

- the SQL filter;
- the profiles and their encryption;
- the MCP tools, end to end over stdio against a temporary SQLite database;
- `DbMcp add`;
- the JSON form of query results, arrays included.

To run the end-to-end tests on a published executable, set `DBMCP_TEST_EXECUTABLE` to its path and filter on `McpIntegrationTests`.

One test reads PostgreSQL arrays and types with no JSON form, such as `inet` and pgvector's `vector`. It runs only when `DBMCP_TEST_POSTGRES` holds the connection string of an account that can read, for example in a `pgvector/pgvector:pg18` container, and it creates nothing. CI does not set it.

SQL Server, PostgreSQL and Oracle are otherwise not part of the automated tests: they are checked by hand, in Docker. The last check was on 4.2.0. With read-only accounts, the Windows executable ran `describe` and reads, in CSV and JSON, on SQL Server 2025 with a SQL login over TLS, PostgreSQL 18 with pgvector over TLS and Oracle Database Free 23.26. It gave the same results as 4.1.3, except for the types that 4.2.0 can now return. With a read-write account it ran a confirmed write on PostgreSQL. Writes on SQL Server and Oracle and `DbMcp add` were last checked on 4.1.0; 4.2.0 does not change their code.

## Native AOT

- The project's code uses no reflection that the AOT compiler cannot analyze.
- The drivers' own trimming warnings (IL2104, IL3053, IL3000) concern features dbmcp does not use. They stay visible but do not fail the publish.
- Not verified under AOT: Entra ID, Always Encrypted, Oracle TCPS/wallet, and SQL Server integrated authentication on Linux (Kerberos, with a ticket from `kinit` and `libgssapi-krb5-2`) and on macOS.

## CI

[ci.yml](.github/workflows/ci.yml) builds and tests on Windows, Ubuntu 22.04 and macOS (Apple Silicon) for every push to `main` and every pull request. It also publishes the Native AOT executable on each system and runs the end-to-end tests on it.

A push to `main` that changes `site/` publishes the site at once ([pages.yml](.github/workflows/pages.yml)), with the latest release written into it.

## Releases

1. On `main`, set the new version in three files:
   - `<Version>` of [DbMcp.csproj](src/DbMcp/DbMcp.csproj);
   - the two `version` fields of [.mcp/server.json](src/DbMcp/.mcp/server.json);
   - the dnx example of the [README](README.md).
2. Push the tag `v<Version>` on that commit.

[release.yml](.github/workflows/release.yml) then:

1. checks that the tag and the four versions match, and that the commit is on `main`;
2. on each system, builds and tests the executable, packages it, and tests it again end to end as installed from its NuGet package;
3. publishes the GitHub release with `SHA256SUMS`, then the site;
4. pushes the NuGet packages (`DbMcp.win-x64`, `DbMcp.linux-x64`, `DbMcp.osx-arm64`, then the top-level `DbMcp`), waits until NuGet serves them, and publishes `server.json` to the MCP Registry.

**Site changes for a release** go in their own commit, with `[skip ci]` in the message, so that the site is not published before the release. Put the tag on the code commit: a tag on a `[skip ci]` commit would not start the release.

**Sign-in** uses the OIDC token of the job, with no stored keys:

- NuGet: a Trusted Publishing policy on nuget.org for this repository and `release.yml`, and the repository secret `NUGET_USER` with the nuget.org profile name;
- the MCP Registry: the repository owns the names `io.github.KevinValmo/*`.

**If the last job fails**, "Re-run failed jobs" repeats only that job: the push skips the packages already on NuGet. NuGet can take some minutes to serve a new version. A `server.json` with an error cannot be fixed by a re-run, which uses the one in the tag. Fix it on `main` and publish it with `mcp-publisher login github` and `mcp-publisher publish src/DbMcp/.mcp/server.json`.
