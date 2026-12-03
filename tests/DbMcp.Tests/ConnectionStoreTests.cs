using System.Runtime.Versioning;
using System.Text.Json;
using Xunit;

namespace DbMcp.Tests;

public sealed class ConnectionStoreTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "dbmcp-" + Guid.NewGuid().ToString("N"));
    private readonly ConnectionStore store;

    public ConnectionStoreTests() => store = new(Path.Combine(directory, "connections.json"));

    [Theory]
    [InlineData("sqlserver", "Server=localhost;Database=example;User ID=reader;Password=sample-secret")]
    [InlineData("postgresql", "Host=localhost;Database=example;Username=reader;Password=sample-secret")]
    [InlineData("oracle", "Data Source=localhost:1521/FREEPDB1;User Id=reader;Password=sample-secret")]
    public async Task SaveAsync_RemoteProfile_RequiresConfirmationAndEncryptsCredentials(string provider, string connectionString)
    {
        await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("db", provider, connectionString, false, false, CancellationToken.None));

        await store.SaveAsync("db", provider, connectionString, true, false, CancellationToken.None);
        var saved = await File.ReadAllTextAsync(store.ConfigPath);
        Assert.DoesNotContain("sample-secret", saved);
        Assert.DoesNotContain(connectionString, saved);
        var profile = await store.GetAsync("db", CancellationToken.None);
        Assert.Contains("sample-secret", store.Unprotect(profile));
    }

    [Fact]
    public async Task SaveAsync_ConcurrentStores_PreserveAllProfilesUnderOneKey()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            new ConnectionStore(store.ConfigPath).SaveAsync($"db{index}", "postgresql",
                "Host=localhost;Database=test", true, false, CancellationToken.None)));
        var profiles = await store.ListAsync(CancellationToken.None);
        Assert.Equal(8, profiles.Length);
        Assert.All(profiles, profile => Assert.Contains("Database=test", store.Unprotect(profile)));
    }

    [Fact]
    public async Task ListAsync_CorruptFile_ThrowsConfigurationExceptionAndKeepsFile()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(store.ConfigPath, "{ not json");
        var exception = await Assert.ThrowsAsync<ConfigurationException>(() => store.ListAsync(CancellationToken.None));
        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(store.ConfigPath));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Unprotect_DamagedCiphertext_ThrowsConfigurationException(string protectedConnectionString) =>
        Assert.Throws<ConfigurationException>(() =>
            store.Unprotect(new ConnectionProfile("db", "sqlite", protectedConnectionString, false)));

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task SaveAsync_OnUnix_KeepsKeyAndConfigurationPrivateToTheUser()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", true, false, CancellationToken.None);
        const UnixFileMode userReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(userReadWrite, File.GetUnixFileMode(store.ConfigPath + ".key"));
        Assert.Equal(userReadWrite, File.GetUnixFileMode(store.ConfigPath));
        Assert.Equal(userReadWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        Assert.Equal(32, (await File.ReadAllBytesAsync(store.ConfigPath + ".key")).Length);
    }

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task Unprotect_OnUnix_KeyReadableByOthers_ThrowsConfigurationException()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", true, false, CancellationToken.None);
        var profile = await store.GetAsync("db", CancellationToken.None);
        File.SetUnixFileMode(store.ConfigPath + ".key",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var exception = Assert.Throws<ConfigurationException>(() => store.Unprotect(profile));
        Assert.IsType<UnauthorizedAccessException>(exception.InnerException);
    }

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task Unprotect_OnUnix_WithoutKey_ThrowsConfigurationException()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", true, false, CancellationToken.None);
        var profile = await store.GetAsync("db", CancellationToken.None);
        File.Delete(store.ConfigPath + ".key");
        Assert.Throws<ConfigurationException>(() => store.Unprotect(profile));
    }

    [Theory]
    [InlineData("sqlserver", "Server=localhost;Connect Timeout=soon")]
    [InlineData("postgresql", "Host=localhost;Port=five")]
    [InlineData("oracle", "Data Source=localhost/FREEPDB1;Pooling=maybe")]
    [InlineData("sqlite", @"Data Source=C:\data\example.db;Default Timeout=soon")]
    public void Normalize_InvalidValue_ReportsInvalidConnectionString(string provider, string connectionString)
    {
        var exception = Assert.Throws<UserFacingException>(() => ConnectionFactory.Normalize(provider, connectionString));
        Assert.Contains($"Invalid {provider} connection string", exception.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
