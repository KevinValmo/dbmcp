using System.Security.Cryptography;
using System.Text.Json;

namespace DbMcp;

/// <summary>
/// The connection configuration could not be read, decrypted or saved. Database drivers can throw the
/// same exception types (for example FileNotFoundException), so only the store reports them as this one.
/// </summary>
internal sealed class ConfigurationException(Exception innerException)
    : Exception("The connection configuration could not be read, decrypted or saved.", innerException)
{
    public static bool IsCause(Exception exception) => exception is IOException or UnauthorizedAccessException
        or CryptographicException or JsonException or FormatException;
}
