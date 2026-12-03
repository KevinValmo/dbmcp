using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace DbMcp;

// Encrypts the saved connection strings.
// - Windows: DPAPI, bound to the current user and machine.
// - Linux (and other Unix systems): AES-GCM with a 256-bit key kept in a file next to the configuration that
//   only the current user can read (mode 0600). It keeps the strings from other users of the machine. Like
//   DPAPI, it does not keep them from the user's own processes; unlike DPAPI, a copy of the disk carries the
//   key too, unless the disk itself is encrypted.
internal sealed class ConnectionProtector(string keyPath)
{
    private const int KeySize = 32, NonceSize = 12, TagSize = 16;
    private static readonly byte[] AssociatedData = "dbmcp connection string v1"u8.ToArray();

    public string KeyPath { get; } = keyPath;

    // Called with the configuration lock held, so that two processes never create the key at once.
    public string Protect(string connectionString)
    {
        var plaintext = Encoding.UTF8.GetBytes(connectionString);
        if (OperatingSystem.IsWindows())
            return Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));

        // nonce | ciphertext | tag
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(GetOrCreateKey(), TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length),
            output.AsSpan(NonceSize + plaintext.Length), AssociatedData);
        return Convert.ToBase64String(output);
    }

    public string Unprotect(string protectedConnectionString)
    {
        var data = Convert.FromBase64String(protectedConnectionString);
        if (OperatingSystem.IsWindows())
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser));

        if (data.Length < NonceSize + TagSize)
            throw new CryptographicException("The protected connection string is too short.");
        var plaintext = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(ReadKey(), TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, plaintext.Length),
            data.AsSpan(NonceSize + plaintext.Length), plaintext, AssociatedData);
        return Encoding.UTF8.GetString(plaintext);
    }

    [UnsupportedOSPlatform("windows")]
    private byte[] GetOrCreateKey()
    {
        if (File.Exists(KeyPath))
            return ReadKey();

        var key = RandomNumberGenerator.GetBytes(KeySize);
        using (var stream = new FileStream(KeyPath, PrivateFiles.Create(FileMode.CreateNew)))
        {
            stream.Write(key);
            stream.Flush(flushToDisk: true);
        }
        return key;
    }

    // A key others can read protects nothing: refuse it, as ssh refuses a private key with loose permissions.
    [UnsupportedOSPlatform("windows")]
    private byte[] ReadKey()
    {
        if (!PrivateFiles.IsPrivate(KeyPath))
            throw new UnauthorizedAccessException("The key file can be opened by other users: its mode must be 0600.");
        var key = File.ReadAllBytes(KeyPath);
        return key.Length == KeySize ? key : throw new CryptographicException("The key file does not hold a 256-bit key.");
    }
}
