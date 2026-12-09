using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CS2Sync.Core.Account;

/// <summary>
/// 托管存储的文件加密:分块 AES-256-GCM(每块 1MB),可流式处理任意大小。
/// 格式:"SVB1" ‖ 块大小(4B LE) ‖ 基准 nonce(12B) ‖ 各块(密文 ‖ 16B tag)。
/// 每块 nonce = 基准 nonce 末 8 字节异或块序号;AAD 含块序号与「是否最后一块」,截断、调换顺序都会解密失败。
/// </summary>
public static class BlobCipher
{
    public const int ChunkSize = 1 << 20;
    const int TagSize = 16;
    const int HeaderSize = 4 + 4 + 12;
    static readonly byte[] Magic = "SVB1"u8.ToArray();
    static readonly byte[] AadPrefix = "skyvault/v1/blob"u8.ToArray();

    /// <summary>明文长度 → 密文长度。</summary>
    public static long CipherLength(long plain) => HeaderSize + plain + TagSize * Math.Max(1, (plain + ChunkSize - 1) / ChunkSize);

    /// <summary>密文长度 → 明文长度(用于列目录时报告明文大小)。</summary>
    public static long PlainLength(long cipher)
    {
        var body = cipher - HeaderSize;
        if (body < TagSize) return 0;
        var chunks = Math.Max(1, (body + ChunkSize + TagSize - 1) / (ChunkSize + TagSize));
        return body - TagSize * chunks;
    }

    static void Nonce(byte[] baseNonce, long index, Span<byte> nonce)
    {
        baseNonce.CopyTo(nonce);
        var tail = BinaryPrimitives.ReadUInt64BigEndian(nonce[4..]) ^ (ulong)index;
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], tail);
    }

    static byte[] Aad(long index, bool last)
    {
        var aad = new byte[AadPrefix.Length + 9];
        AadPrefix.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(AadPrefix.Length), index);
        aad[^1] = last ? (byte)1 : (byte)0;
        return aad;
    }

    static async Task<int> ReadFullAsync(Stream s, byte[] buf, CancellationToken ct) => await ReadFullAsync(s, buf, buf.Length, ct).ConfigureAwait(false);

    /// <summary>读满 buf 的前 count 字节(池化数组可能比请求的长)。</summary>
    static async Task<int> ReadFullAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        var n = 0;
        while (n < count)
        {
            var r = await s.ReadAsync(buf.AsMemory(n, count - n), ct).ConfigureAwait(false);
            if (r == 0) break;
            n += r;
        }
        return n;
    }

    public static async Task EncryptAsync(Stream input, Stream output, byte[] key, CancellationToken ct)
    {
        var baseNonce = RandomNumberGenerator.GetBytes(12);
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), ChunkSize);
        baseNonce.CopyTo(header, 8);
        await output.WriteAsync(header, ct).ConfigureAwait(false);

        using var gcm = new AesGcm(key, TagSize);
        // 每个文件要 3 块 1MB 缓冲,同步成千上万个文件时每次新分配会堆满大对象堆,改用共享池
        var pool = ArrayPool<byte>.Shared;
        byte[] cur = pool.Rent(ChunkSize), next = pool.Rent(ChunkSize), ct1 = pool.Rent(ChunkSize + TagSize);
        try
        {
            var nonce = new byte[12];
            var n = await ReadFullAsync(input, cur, ChunkSize, ct).ConfigureAwait(false);
            for (long i = 0; ; i++)
            {
                var m = n == ChunkSize ? await ReadFullAsync(input, next, ChunkSize, ct).ConfigureAwait(false) : 0;
                var last = m == 0;
                Nonce(baseNonce, i, nonce);
                gcm.Encrypt(nonce, cur.AsSpan(0, n), ct1.AsSpan(0, n), ct1.AsSpan(n, TagSize), Aad(i, last));
                await output.WriteAsync(ct1.AsMemory(0, n + TagSize), ct).ConfigureAwait(false);
                if (last) break;
                (cur, next) = (next, cur);
                n = m;
            }
        }
        finally
        {
            pool.Return(cur);
            pool.Return(next);
            pool.Return(ct1);
        }
    }

    public static async Task DecryptAsync(Stream input, Stream output, byte[] key, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        if (await ReadFullAsync(input, header, ct).ConfigureAwait(false) != HeaderSize || !header.AsSpan(0, 4).SequenceEqual(Magic))
            throw new CryptographicException("不是 SkyVault 加密文件");
        var chunk = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (chunk is < 1024 or > 16 << 20) throw new CryptographicException("加密文件头损坏");
        var baseNonce = header[8..20];

        using var gcm = new AesGcm(key, TagSize);
        var pool = ArrayPool<byte>.Shared;
        var block = chunk + TagSize;
        byte[] cur = pool.Rent(block), next = pool.Rent(block), plain = pool.Rent(chunk);
        try
        {
            var nonce = new byte[12];
            var n = await ReadFullAsync(input, cur, block, ct).ConfigureAwait(false);
            for (long i = 0; ; i++)
            {
                if (n < TagSize) throw new CryptographicException("加密文件被截断");
                var m = n == block ? await ReadFullAsync(input, next, block, ct).ConfigureAwait(false) : 0;
                var last = m == 0;
                var len = n - TagSize;
                Nonce(baseNonce, i, nonce);
                gcm.Decrypt(nonce, cur.AsSpan(0, len), cur.AsSpan(len, TagSize), plain.AsSpan(0, len), Aad(i, last));
                await output.WriteAsync(plain.AsMemory(0, len), ct).ConfigureAwait(false);
                if (last) break;
                (cur, next) = (next, cur);
                n = m;
            }
        }
        finally
        {
            pool.Return(cur);
            pool.Return(next);
            pool.Return(plain);
        }
    }
}
