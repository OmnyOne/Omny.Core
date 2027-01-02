using System.Security.Cryptography;
using System.Text;

namespace Omny.Core.Payments.Server;

/// <summary>
/// Encrypts stored provider secrets with AES-256-GCM. A value only decrypts for the context it was written for, so
/// one tenant's stored secret cannot be moved to another.
/// </summary>
public sealed class SecretProtector
{
    public const string KeyVariable = "OMNY_PAYMENTS_ENCRYPTION_KEY";
    public const string PreviousKeyVariable = "OMNY_PAYMENTS_PREVIOUS_ENCRYPTION_KEY";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] key;
    private readonly byte[]? previous;

    public SecretProtector(byte[] key, byte[]? previous = null)
    {
        if (key.Length != 32 || previous is { Length: not 32 })
            throw new ArgumentException("Payment encryption keys must be 32 bytes.");
        this.key = key;
        this.previous = previous;
    }

    /// <summary>Reads base64 keys. Returns null when no key is set.</summary>
    public static SecretProtector? FromBase64(string? key, string? previous = null) => string.IsNullOrWhiteSpace(key)
        ? null
        : new(Convert.FromBase64String(key.Trim()),
            string.IsNullOrWhiteSpace(previous) ? null : Convert.FromBase64String(previous.Trim()));

    public string Protect(string secret, string context)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var result = new byte[NonceSize + TagSize + plain.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, TagSize);
        cipher.Encrypt(nonce, plain, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize),
            Encoding.UTF8.GetBytes(context));
        return "v1." + Convert.ToBase64String(result);
    }

    public string Unprotect(string value, string context)
    {
        if (!value.StartsWith("v1.", StringComparison.Ordinal))
            throw new CryptographicException("Unknown protected secret format.");
        var data = Convert.FromBase64String(value[3..]);
        try { return Open(key, data, context); }
        catch (AuthenticationTagMismatchException) when (previous is not null) { return Open(previous, data, context); }
    }

    private static string Open(byte[] key, byte[] data, string context)
    {
        var plain = new byte[data.Length - NonceSize - TagSize];
        using var cipher = new AesGcm(key, TagSize);
        cipher.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain,
            Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(plain);
    }
}
