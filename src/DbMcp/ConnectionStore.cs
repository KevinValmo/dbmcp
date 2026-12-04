using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DbMcp;

/// <param name="AccountPrivileges">
/// The privileges of the database account as the user stated them, read-only or read-write; never checked
/// against the database. Null for SQLite, which has no accounts.
/// </param>
/// <param name="AllowWrites">
/// The user lets execute change data on this connection, each change after the user's confirmation. Only for a
/// read-write account or SQLite.
/// </param>
internal sealed record ConnectionProfile(
    string Name, string Provider, string ProtectedConnectionString, string? AccountPrivileges, bool AllowWrites = false)
{
    /// <summary>
    /// Written by version 3.0 in place of <see cref="AccountPrivileges"/>: true was the user's confirmation of a
    /// read-only account. Read to upgrade those profiles, never written again.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadOnlyAccountConfirmed { get; init; }
}

internal sealed partial class ConnectionStore
{
    public const string ReadOnlyAccount = "read-only";
    public const string ReadWriteAccount = "read-write";

    public ConnectionStore() : this(
        Environment.GetEnvironmentVariable("DBMCP_CONFIG") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DbMcp", "connections.json")) { }

    internal ConnectionStore(string configPath)
    {
        ConfigPath = Path.GetFullPath(configPath);
        protector = new ConnectionProtector(ConfigPath + ".key");
    }

    private readonly ConnectionProtector protector;

    public string ConfigPath { get; }

    public async Task<ConnectionProfile[]> ListAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var fileLock = await LockAsync(cancellationToken);
            return await LoadAsync(cancellationToken);
        }
        catch (Exception exception) when (ConfigurationException.IsCause(exception))
        {
            throw new ConfigurationException(exception);
        }
    }

    public async Task<ConnectionProfile> GetAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        var profiles = await ListAsync(cancellationToken);
        return profiles.SingleOrDefault(p => p.Name == name)
            ?? throw new UserFacingException($"Connection '{name}' is not configured.");
    }

    public async Task SaveAsync(string name, string provider, string connectionString,
        string? accountPrivileges, bool allowWrites, bool overwrite, CancellationToken cancellationToken)
    {
        ValidateName(name);
        var normalized = ConnectionFactory.Normalize(provider, connectionString);
        if (provider == "sqlite" && accountPrivileges is not null)
            throw new UserFacingException(
                "SQLite has no database accounts: omit accountPrivileges. The file is always opened read-only.");
        if (!HasValidPrivileges(provider, accountPrivileges))
            throw new UserFacingException(
                "Ask the user which privileges this database account has, and set accountPrivileges: " +
                $"'{ReadOnlyAccount}' if it can only run SELECT on the objects it needs, " +
                $"'{ReadWriteAccount}' if it can also change data or schema. dbmcp does not check the account's grants.");
        if (allowWrites && !CanWrite(provider, accountPrivileges))
            throw new UserFacingException(
                $"allowWrites needs an account that can change data: set accountPrivileges to '{ReadWriteAccount}' " +
                "only if the user says this account can write.");

        try
        {
            // Under the lock: on Linux the first save creates the key, and only one process may do it.
            await using var fileLock = await LockAsync(cancellationToken);
            var profile = new ConnectionProfile(name, provider, protector.Protect(normalized), accountPrivileges, allowWrites);
            var profiles = await LoadAsync(cancellationToken);
            if (!overwrite && profiles.Any(p => p.Name == name))
                throw new UserFacingException("Connection already exists. Set overwrite=true to replace it.");
            await WriteAsync([.. profiles.Where(p => p.Name != name), profile], cancellationToken);
        }
        catch (Exception exception) when (ConfigurationException.IsCause(exception))
        {
            throw new ConfigurationException(exception);
        }
    }

    public async Task RemoveAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        try
        {
            await using var fileLock = await LockAsync(cancellationToken);
            var profiles = await LoadAsync(cancellationToken);
            if (!profiles.Any(p => p.Name == name))
                throw new UserFacingException($"Connection '{name}' is not configured.");
            await WriteAsync(profiles.Where(p => p.Name != name).ToArray(), cancellationToken);
        }
        catch (Exception exception) when (ConfigurationException.IsCause(exception))
        {
            throw new ConfigurationException(exception);
        }
    }

    public string Unprotect(ConnectionProfile profile)
    {
        try
        {
            return protector.Unprotect(profile.ProtectedConnectionString);
        }
        catch (Exception exception) when (ConfigurationException.IsCause(exception))
        {
            throw new ConfigurationException(exception);
        }
    }

    private async Task<ConnectionProfile[]> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(ConfigPath);
            var saved = await JsonSerializer.DeserializeAsync(stream,
                DbMcpJsonContext.Default.ConnectionProfileArray, cancellationToken)
                ?? throw new UserFacingException("Configuration must contain a JSON array, not null.");
            var profiles = saved.Select(Upgrade).ToArray();
            if (profiles.Any(p => p is null || !NamePattern().IsMatch(p.Name ?? "") ||
                    !ConnectionFactory.IsProvider(p.Provider) ||
                    string.IsNullOrWhiteSpace(p.ProtectedConnectionString) ||
                    !HasValidPrivileges(p.Provider, p.AccountPrivileges) ||
                    (p.AllowWrites && !CanWrite(p.Provider, p.AccountPrivileges))) ||
                profiles.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != profiles.Length)
                throw new UserFacingException("Configuration contains invalid or duplicate profiles.");
            return profiles;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    private static bool HasValidPrivileges(string provider, string? accountPrivileges) =>
        provider == "sqlite" ? accountPrivileges is null : accountPrivileges is ReadOnlyAccount or ReadWriteAccount;

    private static bool CanWrite(string provider, string? accountPrivileges) =>
        provider == "sqlite" || accountPrivileges == ReadWriteAccount;

    /// <summary>A version 3.0 profile: its confirmation of a read-only account becomes read-only privileges.</summary>
    private static ConnectionProfile Upgrade(ConnectionProfile profile) => profile switch
    {
        { ReadOnlyAccountConfirmed: true, Provider: "sqlite" } => profile with { ReadOnlyAccountConfirmed = false },
        { ReadOnlyAccountConfirmed: true } => profile with
        {
            AccountPrivileges = profile.AccountPrivileges ?? ReadOnlyAccount, ReadOnlyAccountConfirmed = false
        },
        // Null entries too: the validation after the upgrade rejects them.
        _ => profile
    };

    private async Task WriteAsync(ConnectionProfile[] profiles, CancellationToken cancellationToken)
    {
        var temporaryPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, PrivateFiles.Create(FileMode.CreateNew)))
            {
                await JsonSerializer.SerializeAsync(stream, profiles, DbMcpJsonContext.Default.ConnectionProfileArray, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporaryPath, ConfigPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        PrivateFiles.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(ConfigPath + ".lock", PrivateFiles.Create(FileMode.OpenOrCreate));
            }
            catch (IOException exception) when (PrivateFiles.IsLockedByAnotherProcess(exception))
            {
                await Task.Delay(50, timeout.Token);
            }
        }
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || !NamePattern().IsMatch(name))
            throw new UserFacingException("Connection names must contain 1-64 ASCII letters, digits, '_' or '-'.");
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
