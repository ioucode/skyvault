using System.Security.Cryptography;
using System.Text;

namespace CS2Sync.Core.Account;

/// <summary>
/// 端到端加密,规范见 tools/crypto_vectors.py(与网页端 server/web/crypto.js 逐字节一致,由 spec/crypto-vectors.json 交叉校验)。
/// </summary>
public static class CloudCrypto
{
    public const int RecoveryIterations = 100000;
    public const string AadDataKey = "cs2sync/v1/datakey";
    public const string AadSecrets = "cs2sync/v1/secrets";
    public const string AadNote = "cs2sync/v1/note";
    const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static byte[] Pbkdf2(string secret, string saltB64, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret.Normalize(NormalizationForm.FormC)),
            Convert.FromBase64String(saltB64), iterations, HashAlgorithmName.SHA256, 32);

    public static byte[] Hkdf(byte[] ikm, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt: null, info: Encoding.UTF8.GetBytes(info));

    /// <summary>authKey 发给服务器;wrapKey 只在本地,用来解开数据密钥。</summary>
    public static (byte[] AuthKey, byte[] WrapKey) DeriveLogin(string password, string saltB64, int iterations)
    {
        var mk = Pbkdf2(password, saltB64, iterations);
        return (Hkdf(mk, "cs2sync/v1/auth"), Hkdf(mk, "cs2sync/v1/wrap"));
    }

    public static string NormalizeCode(string code) =>
        new(code.ToUpperInvariant().Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());

    public static (byte[] RecoveryAuth, byte[] RecoveryWrap) DeriveRecovery(string code, string saltB64)
    {
        var rm = Pbkdf2(NormalizeCode(code), saltB64, RecoveryIterations);
        return (Hkdf(rm, "cs2sync/v1/recovery-auth"), Hkdf(rm, "cs2sync/v1/recovery-wrap"));
    }

    /// <summary>b64( 0x01 ‖ nonce(12) ‖ 密文 ‖ tag(16) ),AES-256-GCM,AAD 标明用途。</summary>
    public static string Seal(byte[] key, byte[] plaintext, string aad, byte[]? nonce = null)
    {
        nonce ??= RandomNumberGenerator.GetBytes(12);
        var ct = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
            gcm.Encrypt(nonce, plaintext, ct, tag, Encoding.UTF8.GetBytes(aad));
        var output = new byte[1 + 12 + ct.Length + 16];
        output[0] = 1;
        nonce.CopyTo(output, 1);
        ct.CopyTo(output, 13);
        tag.CopyTo(output, 13 + ct.Length);
        return Convert.ToBase64String(output);
    }

    public static byte[] Open(byte[] key, string blob, string aad)
    {
        var b = Convert.FromBase64String(blob);
        if (b.Length < 29 || b[0] != 1) throw new CryptographicException("密文格式不对");
        var ct = b.AsSpan(13, b.Length - 29);
        var pt = new byte[ct.Length];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(b.AsSpan(1, 12), ct, b.AsSpan(b.Length - 16), pt, Encoding.UTF8.GetBytes(aad));
        return pt;
    }

    /// <summary>32 位恢复码(约 158 bit),每 4 位一个 "-"。</summary>
    public static string NewRecoveryCode()
    {
        var sb = new StringBuilder();
        while (sb.Length < 32)
        {
            foreach (var v in RandomNumberGenerator.GetBytes(40))
            {
                if (v < 248 && sb.Length < 32) sb.Append(CodeAlphabet[v % 31]);
            }
        }
        return string.Join('-', Enumerable.Range(0, 8).Select(i => sb.ToString(i * 4, 4)));
    }
}
