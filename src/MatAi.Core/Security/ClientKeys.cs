using System.Security.Cryptography;
using System.Text;

namespace MatAi.Core.Security;

/// <summary>
/// The keys of the clients (<c>mai-</c> and 40 random letters and digits, 238 bits). A key is shown once and stored as its SHA-256: it is random enough that a slow
/// hash adds nothing, and a fast one lets every request find its client with one lookup.
/// </summary>
public static class ClientKeys
{
    public const string Prefix = "mai-";
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string New() => Prefix + RandomNumberGenerator.GetString(Alphabet, 40);

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    /// <summary>What the lists show of a key: its first characters.</summary>
    public static string Hint(string key) => key.Length <= 10 ? key : key[..10] + "…";

    /// <summary>Compares two texts in constant time (keys of the engine API).</summary>
    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        var x = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        var y = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(x, y);
    }
}
