using System.Security.Cryptography;
using System.Text;

namespace Server.Security;

public static class TokenService
{
    private const int DefaultTokenBytes = 32; // 256 bits of entropy

    public static string GenerateToken(string prefix, int numBytes = DefaultTokenBytes)
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(numBytes);
        string encoded = Convert.ToBase64String(randomBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        return string.IsNullOrEmpty(prefix) ? encoded : $"{prefix}{encoded}";
    }

    public static string ComputeSha256Hex(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
