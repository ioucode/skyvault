using System.Security.Cryptography;

namespace CS2Sync.Core.Scanning;

public static class Hashing
{
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var fs = OpenShared(path);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
