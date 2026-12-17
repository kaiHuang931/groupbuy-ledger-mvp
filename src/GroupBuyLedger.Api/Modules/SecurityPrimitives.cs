using System.Security.Cryptography;
using System.Text;

namespace GroupBuyLedger.Api.Modules;

/// <summary>
/// 集中管理密碼與驗證碼雜湊、高熵代碼產生與個資遮罩，避免分散重複實作。
/// </summary>
public static class SecurityPrimitives
{
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int Iterations = 100_000;

    /// <summary>使用 PBKDF2-SHA256 產生加鹽雜湊（格式：v1$iterations$saltBase64$hashBase64）</summary>
    public static string HashSecret(string plaintext)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            plaintext,
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            HashSize);

        return $"v1${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>使用固定時間比對驗證雜湊，防止計時攻擊</summary>
    public static bool VerifySecret(string plaintext, string encodedHash)
    {
        var parts = encodedHash.Split('$');
        if (parts.Length != 4 || parts[0] != "v1" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expectedHash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var actualHash = Rfc2898DeriveBytes.Pbkdf2(
            plaintext,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>產生高熵、不含混淆字元的隨機代碼（例如開團碼、買家查單碼）</summary>
    public static string GenerateTokenCode(string prefix, int length = 10)
    {
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        Span<byte> randomBytes = stackalloc byte[length];
        RandomNumberGenerator.Fill(randomBytes);

        var sb = new StringBuilder(prefix.Length + 1 + length);
        sb.Append(prefix).Append('-');
        for (var i = 0; i < length; i++)
        {
            sb.Append(alphabet[randomBytes[i] % alphabet.Length]);
        }

        return sb.ToString();
    }

    /// <summary>將台灣 10 碼手機遮罩為 0912-***-678，避免明文外洩</summary>
    public static string MaskPhone(string phone)
    {
        if (phone.Length != 10)
        {
            return "***";
        }

        return $"{phone[..4]}-***-{phone[7..]}";
    }

    /// <summary>計算下單請求內容指紋，防止同一個 Idempotency-Key 被誤用於不同品項或數量</summary>
    public static string ComputeOrderFingerprint(Guid itemId, int quantity, string buyerName, string phoneLast3)
    {
        var raw = $"{itemId:N}|{quantity}|{buyerName.Trim().ToLowerInvariant()}|{phoneLast3}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes);
    }
}
