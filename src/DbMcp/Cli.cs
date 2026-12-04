using System.Data.Common;
using System.Text;

namespace DbMcp;

/// <summary>
/// What a user runs in a terminal, outside any MCP client. add saves a connection whose connection string is typed
/// or pasted there, unseen, so that its password never enters a chat or a model's context.
/// </summary>
internal static class Cli
{
    private static string Version => typeof(Cli).Assembly.GetName().Version!.ToString(3);

    public static async Task<int> RunAsync(string[] args)
    {
        switch (args[0])
        {
            case "add":
                return await AddAsync(args[1..]);
            case "--version":
                Console.WriteLine(Version);
                return 0;
            case "help" or "--help" or "-h":
                Console.WriteLine(Usage());
                return 0;
            default:
                return UsageError($"Unknown command '{args[0]}'.");
        }
    }

    private static string Usage() => $"""
        dbmcp {Version}

        Usage:
          DbMcp
              Runs the MCP server over stdio: MCP clients start it this way.
          DbMcp add <name> --provider <sqlserver|postgresql|oracle|sqlite>
                    [--account-privileges <read-only|read-write>] [--allow-writes] [--overwrite]
              Saves a connection, encrypted, and tests it. The connection string is asked for here and not shown,
              or read from standard input, so it never passes through a chat. --account-privileges is required
              for sqlserver, postgresql and oracle: read-only if the account can only run SELECT, read-write if it
              can also change data or schema. --allow-writes lets the execute tool change data, each change after
              you confirm it in your MCP client.
          DbMcp --version
              Prints the version.

        Connections are saved in {new ConnectionStore().ConfigPath}; DBMCP_CONFIG sets another file.
        """;

    private static async Task<int> AddAsync(string[] args)
    {
        string? name = null, provider = null, privileges = null;
        bool allowWrites = false, overwrite = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--provider" when index + 1 < args.Length:
                    provider = args[++index];
                    break;
                case "--account-privileges" when index + 1 < args.Length:
                    privileges = args[++index];
                    break;
                case "--allow-writes":
                    allowWrites = true;
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case var argument when name is null && !argument.StartsWith('-'):
                    name = argument;
                    break;
                default:
                    return UsageError($"Unexpected argument '{args[index]}'.");
            }
        }

        // Every mistake is reported before the connection string is asked for.
        if (name is null || provider is null)
            return UsageError("add needs a connection name and --provider.");
        if (!ConnectionFactory.IsProvider(provider))
            return UsageError("--provider must be sqlserver, postgresql, oracle or sqlite.");
        if (provider == "sqlite" && privileges is not null)
            return UsageError("SQLite has no database accounts: leave out --account-privileges.");
        if (provider != "sqlite" && privileges is not (ConnectionStore.ReadOnlyAccount or ConnectionStore.ReadWriteAccount))
            return UsageError($"--account-privileges must be {ConnectionStore.ReadOnlyAccount} or {ConnectionStore.ReadWriteAccount} " +
                $"for {provider}: {ConnectionStore.ReadOnlyAccount} if the account can only run SELECT, " +
                $"{ConnectionStore.ReadWriteAccount} if it can also change data or schema.");
        if (allowWrites && provider != "sqlite" && privileges != ConnectionStore.ReadWriteAccount)
            return UsageError($"--allow-writes needs an account that can change data: --account-privileges {ConnectionStore.ReadWriteAccount}.");

        var store = new ConnectionStore();
        try
        {
            ConnectionStore.ValidateName(name);
            if (!overwrite && (await store.ListAsync(CancellationToken.None)).Any(profile => profile.Name == name))
                return Fail($"Connection '{name}' already exists: add --overwrite to replace it.");

            var connectionString = ReadConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
                return Fail("No connection string was given: nothing was saved.");
            await store.SaveAsync(name, provider, connectionString, privileges, allowWrites, overwrite, CancellationToken.None);
        }
        catch (UserFacingException exception)
        {
            return Fail(exception.Message);
        }
        catch (ConfigurationException)
        {
            return Fail($"Cannot read or save {store.ConfigPath}: check its permissions and that it is valid JSON. " +
                "It was not reset.");
        }

        Console.WriteLine($"Saved '{name}' ({provider}{(privileges is null ? "" : ", " + privileges + " account")}" +
            $"{(allowWrites ? ", writes allowed" : "")}) in {store.ConfigPath}.");
        if (privileges == ConnectionStore.ReadWriteAccount)
            Console.WriteLine("This account can change data. Queries stay read-only, but the SQL filter is not a security " +
                "boundary: prefer a read-only account where one is available.");
        if (allowWrites)
            Console.WriteLine("The execute tool can change data on this connection, each change after you confirm it in your MCP client.");

        try
        {
            await new QueryService(store).TestAsync(name, CancellationToken.None);
            Console.WriteLine("Connection test passed: your MCP client can use it now.");
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // As in the MCP tools, never the provider's message: it can hold parts of the connection string.
            var cause = exception switch
            {
                DbException database => DatabaseTools.DescribeError(database),
                UserFacingException userFacing => userFacing.Message,
                OperationCanceledException => "timed out",
                _ => exception.GetType().Name
            };
            return Fail($"The connection is saved, but its test failed ({cause}). Correct it with add --overwrite.");
        }
    }

    /// <summary>The connection string: unseen from the keyboard, or the first line of redirected input.</summary>
    private static string? ReadConnectionString()
    {
        if (Console.IsInputRedirected)
            return Console.In.ReadLine();

        Console.Error.Write("Connection string (not shown; Enter to finish): ");
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                    text.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
                text.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return text.ToString();
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("Run 'DbMcp --help' for the usage.");
        return 2;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
