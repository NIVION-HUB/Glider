using System.Security.Cryptography;
using System.Text;

namespace Glider.Protocol;

/// <summary>
/// Two-way HMAC-SHA256 brain ownership handshake matching
/// brain/src/glider/server/__init__.py.
/// </summary>
public static class OwnerProof
{
    public const string TokenEnvVar = "GLIDER_OWNER_TOKEN";
    public const string BrainEnvVar = "GLIDER_OWNER_BRAIN";
    public const string ProbePath = "/v1/glider-probe";

    private static readonly byte[] AppLabel = "glider owner app\n"u8.ToArray();
    private static readonly byte[] BrainLabel = "glider owner brain\n"u8.ToArray();

    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string GenerateOwnerTokenHex()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>
    /// Schema pattern: ^[A-Za-z0-9]{32,128}$.
    /// </summary>
    public static string GenerateNonce(int length = 48)
    {
        if (length is < 32 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Nonce length must be 32..128 alphanumeric chars.");
        }

        return RandomNumberGenerator.GetString(Alphanumeric, length);
    }

    public static string ComputeClientProof(string ownerToken, string nonce) =>
        ComputeHexHmac(ownerToken, AppLabel, nonce);

    public static string ComputeBrainProof(string ownerToken, string nonce) =>
        ComputeHexHmac(ownerToken, BrainLabel, nonce);

    public static bool VerifyBrainProof(string ownerToken, string nonce, string? candidateHex)
    {
        if (string.IsNullOrEmpty(ownerToken) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(candidateHex))
        {
            return false;
        }

        var expected = ComputeBrainProof(ownerToken, nonce);
        if (candidateHex.Length != expected.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(candidateHex));
    }

    private static string ComputeHexHmac(string ownerToken, byte[] roleLabel, string nonce)
    {
        var keyBytes = Encoding.UTF8.GetBytes(ownerToken);
        var nonceBytes = Encoding.UTF8.GetBytes(nonce);
        var message = new byte[roleLabel.Length + nonceBytes.Length];
        roleLabel.CopyTo(message, 0);
        nonceBytes.CopyTo(message, roleLabel.Length);

        var hash = HMACSHA256.HashData(keyBytes, message);
        return Convert.ToHexStringLower(hash);
    }
}
