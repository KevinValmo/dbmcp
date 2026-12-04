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
    public async Task SaveAsync_RemoteProfile_RequiresPrivilegesAndEncryptsCredentials(string provider, string connectionString)
    {
        await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("db", provider, connectionString, null, false, false, CancellationToken.None));
        await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("db", provider, connectionString, "readonly", false, false, CancellationToken.None));
        Assert.False(File.Exists(store.ConfigPath));

        await store.SaveAsync("db", provider, connectionString, "read-only", false, false, CancellationToken.None);
        var saved = await File.ReadAllTextAsync(store.ConfigPath);
        Assert.DoesNotContain("sample-secret", saved);
        Assert.DoesNotContain(connectionString, saved);
        var profile = await store.GetAsync("db", CancellationToken.None);
        Assert.Equal("read-only", profile.AccountPrivileges);
        Assert.Contains("sample-secret", store.Unprotect(profile));
    }

    // The paths the README names, on each system the packages are built for.
    [Fact]
    public void ConfigPath_ByDefault_IsTheFolderOfTheReadme()
    {
        if (Environment.GetEnvironmentVariable("DBMCP_CONFIG") is not null ||
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") is not null)
            return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA")!, "DbMcp", "connections.json")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(home, "Library", "Application Support", "DbMcp", "connections.json")
                : Path.Combine(home, ".local", "share", "DbMcp", "connections.json");
        Assert.Equal(expected, new ConnectionStore().ConfigPath);
    }

    [Fact]
    public async Task SaveAsync_ReadWriteAccount_IsSavedAsDeclared()
    {
        await store.SaveAsync("db", "sqlserver", "Server=localhost;Database=example", "read-write", false, false, CancellationToken.None);
        Assert.Equal("read-write", (await new ConnectionStore(store.ConfigPath).GetAsync("db", CancellationToken.None)).AccountPrivileges);
    }

    [Fact]
    public async Task SaveAsync_Sqlite_RejectsAccountPrivileges()
    {
        var connectionString = "Data Source=" + Path.Combine(directory, "example.db");
        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("db", "sqlite", connectionString, "read-only", false, false, CancellationToken.None));
        Assert.Contains("omit accountPrivileges", exception.Message);

        await store.SaveAsync("db", "sqlite", connectionString, null, false, false, CancellationToken.None);
        Assert.Null((await store.GetAsync("db", CancellationToken.None)).AccountPrivileges);
    }

    [Fact]
    public async Task ListAsync_Version3Profiles_ReadConfirmationAsReadOnlyAndRewriteWithoutIt()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(store.ConfigPath, """
            [
              {"Name":"remote","Provider":"postgresql","ProtectedConnectionString":"x","ReadOnlyAccountConfirmed":true},
              {"Name":"local","Provider":"sqlite","ProtectedConnectionString":"x","ReadOnlyAccountConfirmed":true}
            ]
            """);
        var profiles = await store.ListAsync(CancellationToken.None);
        Assert.Equal("read-only", profiles.Single(p => p.Name == "remote").AccountPrivileges);
        Assert.Null(profiles.Single(p => p.Name == "local").AccountPrivileges);

        await store.SaveAsync("other", "oracle", "Data Source=localhost/FREEPDB1", "read-write", false, false, CancellationToken.None);
        var saved = await File.ReadAllTextAsync(store.ConfigPath);
        Assert.DoesNotContain("ReadOnlyAccountConfirmed", saved);
        Assert.Equal("read-only", (await store.GetAsync("remote", CancellationToken.None)).AccountPrivileges);
    }

    [Fact]
    public async Task SaveAsync_AllowWrites_NeedsReadWriteAccountOrSqlite()
    {
        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("db", "postgresql", "Host=localhost", "read-only", true, false, CancellationToken.None));
        Assert.Contains("allowWrites", exception.Message);

        await store.SaveAsync("db", "postgresql", "Host=localhost", "read-write", true, false, CancellationToken.None);
        await store.SaveAsync("file", "sqlite", "Data Source=" + Path.Combine(directory, "example.db"), null, true, false, CancellationToken.None);
        var profiles = await new ConnectionStore(store.ConfigPath).ListAsync(CancellationToken.None);
        Assert.All(profiles, profile => Assert.True(profile.AllowWrites));
    }

    [Theory]
    [InlineData("""{"Name":"remote","Provider":"postgresql","ProtectedConnectionString":"x","AccountPrivileges":"read-only","AllowWrites":true}""")]
    [InlineData("""{"Name":"remote","Provider":"postgresql","ProtectedConnectionString":"x","ReadOnlyAccountConfirmed":false}""")]
    [InlineData("""{"Name":"remote","Provider":"postgresql","ProtectedConnectionString":"x","AccountPrivileges":"admin"}""")]
    [InlineData("""{"Name":"local","Provider":"sqlite","ProtectedConnectionString":"x","AccountPrivileges":"read-write"}""")]
    public async Task ListAsync_ProfileWithInvalidPrivileges_ThrowsAndKeepsFile(string profile)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(store.ConfigPath, $"[{profile}]");
        var exception = await Assert.ThrowsAsync<UserFacingException>(() => store.ListAsync(CancellationToken.None));
        Assert.Contains("invalid or duplicate profiles", exception.Message);
        Assert.Equal($"[{profile}]", await File.ReadAllTextAsync(store.ConfigPath));
    }

    [Fact]
    public async Task SaveAsync_ConcurrentStores_PreserveAllProfilesUnderOneKey()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            new ConnectionStore(store.ConfigPath).SaveAsync($"db{index}", "postgresql",
                "Host=localhost;Database=test", "read-only", false, false, CancellationToken.None)));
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
            store.Unprotect(new ConnectionProfile("db", "sqlite", protectedConnectionString, null)));

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task SaveAsync_OnUnix_KeepsKeyAndConfigurationPrivateToTheUser()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", "read-only", false, false, CancellationToken.None);
        const UnixFileMode userReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(userReadWrite, File.GetUnixFileMode(store.ConfigPath + ".key"));
        Assert.Equal(userReadWrite, File.GetUnixFileMode(store.ConfigPath));
        Assert.Equal(userReadWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        Assert.Equal(32, (await File.ReadAllBytesAsync(store.ConfigPath + ".key")).Length);
    }

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task Unprotect_OnUnix_KeyReadableByOthers_ThrowsConfigurationException()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", "read-only", false, false, CancellationToken.None);
        var profile = await store.GetAsync("db", CancellationToken.None);
        File.SetUnixFileMode(store.ConfigPath + ".key",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var exception = Assert.Throws<ConfigurationException>(() => store.Unprotect(profile));
        Assert.IsType<UnauthorizedAccessException>(exception.InnerException);
    }

    [UnixFact, UnsupportedOSPlatform("windows")]
    public async Task Unprotect_OnUnix_WithoutKey_ThrowsConfigurationException()
    {
        await store.SaveAsync("db", "postgresql", "Host=localhost;Password=sample-secret", "read-only", false, false, CancellationToken.None);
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
