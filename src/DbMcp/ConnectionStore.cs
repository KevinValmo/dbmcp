using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DbMcp;

internal sealed record ConnectionProfile(
    string Name, string Provider, string ProtectedConnectionString, bool ReadOnlyAccountConfirmed);

internal sealed partial class ConnectionStore
{
    public ConnectionStore() : this(
        Environment.GetEnvironmentVariable("DBMCP_CONFIG") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DbMcp", "connections.json")) { }

    internal ConnectionStore(string configPath) => ConfigPath = Path.GetFullPath(configPath);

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
        bool confirmReadOnlyAccount, bool overwrite, CancellationToken cancellationToken)
    {
        ValidateName(name);
        if (provider != "sqlite" && !confirmReadOnlyAccount)
            throw new UserFacingException(
                "Confirm that this database account has only SELECT privileges on the intended objects. " +
                "Application filters are not a substitute for database permissions.");

        var normalized = ConnectionFactory.Normalize(provider, connectionString);
        try
        {
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(normalized), null,
                DataProtectionScope.CurrentUser);
            var profile = new ConnectionProfile(name, provider, Convert.ToBase64String(encrypted),
                confirmReadOnlyAccount);

            await using var fileLock = await LockAsync(cancellationToken);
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

    public static string Unprotect(ConnectionProfile profile)
    {
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(profile.ProtectedConnectionString),
                null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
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
            var profiles = await JsonSerializer.DeserializeAsync(stream,
                DbMcpJsonContext.Default.ConnectionProfileArray, cancellationToken)
                ?? throw new UserFacingException("Configuration must contain a JSON array, not null.");
            if (profiles.Any(p => p is null || !NamePattern().IsMatch(p.Name ?? "") ||
                    !ConnectionFactory.IsProvider(p.Provider) ||
                    string.IsNullOrWhiteSpace(p.ProtectedConnectionString) ||
                    (p.Provider != "sqlite" && !p.ReadOnlyAccountConfirmed)) ||
                profiles.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != profiles.Length)
                throw new UserFacingException("Configuration contains invalid or duplicate profiles.");
            return profiles;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    private async Task WriteAsync(ConnectionProfile[] profiles, CancellationToken cancellationToken)
    {
        var temporaryPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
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
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(ConfigPath + ".lock", FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.None);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
            {
                await Task.Delay(50, timeout.Token);
            }
        }
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || !NamePattern().IsMatch(name))
            throw new UserFacingException("Connection names must contain 1-64 ASCII letters, digits, '_' or '-'.");
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
