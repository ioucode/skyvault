using System.Security.Cryptography;
using System.Text.Json;

namespace CS2Sync.Core.Account;

/// <summary>云端记事本的一条笔记。标题和正文一起用数据密钥加密,服务器只存密文。</summary>
public sealed record CloudNote(long Id, long Updated, string Title, string Content, bool Broken = false)
{
    sealed record Payload(string Title, string Content);

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public DateTime UpdatedLocal => DateTimeOffset.FromUnixTimeMilliseconds(Updated).LocalDateTime;

    public string Seal(byte[] dataKey) =>
        CloudCrypto.Seal(dataKey, JsonSerializer.SerializeToUtf8Bytes(new Payload(Title, Content), Json), CloudCrypto.AadNote);

    /// <summary>解不开(比如账号被管理员重置过)时返回 Broken 标记的笔记,而不是整个列表失败。</summary>
    public static CloudNote Open(long id, long updated, string blob, byte[] dataKey)
    {
        try
        {
            var p = JsonSerializer.Deserialize<Payload>(CloudCrypto.Open(dataKey, blob, CloudCrypto.AadNote), Json)!;
            return new CloudNote(id, updated, p.Title ?? "", p.Content ?? "");
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return new CloudNote(id, updated, "", "", Broken: true);
        }
    }
}
