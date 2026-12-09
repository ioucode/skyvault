using System.Security.Cryptography;
using System.Text;

namespace CS2Sync.App;

/// <summary>用 Windows DPAPI(当前用户)加密配置中的密钥。</summary>
static class Dpapi
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CS2CloudSync");

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public static string Unprotect(string cipher) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
}
