using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Pogo.WindowsClient;

// Predict only exact PNG byte runs. No previous pixels, filenames, controls
// or reusable upload tickets are retained here. The gateway must offer this
// precise predecessor on a new one-use ticket. Every reply has a new frame ID.
internal sealed class FrameDelta
{
    internal const string Codec = "png-splice-1";
    private readonly string id;
    private readonly int width, height, page;
    private readonly int? targetWidth, targetHeight;
    private readonly byte[] front, back;
    private readonly string digest;

    internal static bool Offered(string ticket) =>
        ticket.Length == 47 && ticket.StartsWith("pk1_", StringComparison.Ordinal) ||
        ticket.Length == 70 && ticket.StartsWith("pd1_", StringComparison.Ordinal) && ticket[26] == '_';

    internal FrameDelta(string frameId, Screenshot f, string hash)
    {
        id = frameId;
        width = f.Width;
        height = f.Height;
        targetWidth = f.TargetWidth;
        targetHeight = f.TargetHeight;
        digest = hash;
        // Bound the index to 64 pages per side, even for a 2 MiB image.
        page = 512;
        while (f.Png.Length / page > 64) page *= 2;
        int count = f.Png.Length / page;
        front = new byte[count * 32];
        back = new byte[count * 32];
        for (int i = 0; i < count; i++)
        {
            SHA256.HashData(f.Png.AsSpan(i * page, page), front.AsSpan(i * 32, 32));
            SHA256.HashData(f.Png.AsSpan(f.Png.Length - (i + 1) * page, page), back.AsSpan(i * 32, 32));
        }
    }

    private int Common(byte[] data, byte[] index, bool reverse, int limit)
    {
        Span<byte> hash = stackalloc byte[32];
        int offset = 0;
        for (int i = 0; i < index.Length && offset + page <= limit; i += 32)
        {
            SHA256.HashData(data.AsSpan(reverse ? data.Length - offset - page : offset, page), hash);
            if (!hash.SequenceEqual(index.AsSpan(i, 32))) break;
            offset += page;
        }
        return offset;
    }

    internal byte[]? Encode(string ticket, Screenshot f, string hash)
    {
        if (!Offered(ticket) || !ticket.StartsWith("pd1_" + id + "_", StringComparison.Ordinal) ||
            f.Width != width || f.Height != height || f.TargetWidth != targetWidth || f.TargetHeight != targetHeight ||
            f.Png.Length < 1024) return null;
        int head = hash == digest ? f.Png.Length : Common(f.Png, front, false, f.Png.Length);
        int tail = Common(f.Png, back, true, Math.Min(front.Length / 32 * page, f.Png.Length) - head);
        if (head + tail < Math.Max(512, f.Png.Length / 10)) return null;
        var data = new byte[40 + f.Png.Length - head - tail];
        BinaryPrimitives.WriteInt32LittleEndian(data, head);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), tail);
        Convert.FromHexString(hash).CopyTo(data, 8);
        f.Png.AsSpan(head, data.Length - 40).CopyTo(data.AsSpan(40));
        return data;
    }
}
