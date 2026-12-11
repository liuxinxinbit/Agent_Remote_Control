using System.Security.Cryptography;
using System.Text;

namespace Server.Security;

public static class PasswordHasher
{
    public const int MinIterations = 600_000;

    private const string AlgorithmId = "pbkdf2-sha256";
    private const int SaltSizeBytes = 16;
    private const int KeySizeBytes = 32;

    // Pre-computed dummy hash used when a username does not exist to keep login timing uniform.
    private static readonly byte[] DummySalt =
    [
        0x5a, 0x1c, 0x93, 0x4e, 0x7b, 0x20, 0xd4, 0x88,
        0x11, 0x6f, 0xa2, 0xc9, 0x3d, 0x05, 0xe7, 0x44
    ];

    public static string HashPassword(string password, int iterations = MinIterations)
    {
        ArgumentNullException.ThrowIfNull(password);

        int effectiveIterations = Math.Max(MinIterations, iterations);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            effectiveIterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);

        return $"{AlgorithmId}${effectiveIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string password, string encodedHash)
    {
        if (password is null || string.IsNullOrWhiteSpace(encodedHash))
        {
            return false;
        }

        string[] parts = encodedHash.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], AlgorithmId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out int iterations) || iterations < MinIterations)
        {
            return false;
        }

        byte[] salt;
        byte[] expectedKey;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expectedKey = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length < 8 || expectedKey.Length == 0)
        {
            return false;
        }

        byte[] actualKey = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedKey.Length);

        return CryptographicOperations.FixedTimeEquals(actualKey, expectedKey);
    }

    public static void VerifyDummy(string password, int iterations = MinIterations)
    {
        int effectiveIterations = Math.Max(MinIterations, iterations);
        _ = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password ?? string.Empty),
            DummySalt,
            effectiveIterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);
    }
}
