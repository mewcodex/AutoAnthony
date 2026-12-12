using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace AutoAnthony.Multiplayer;

internal static class QuickSlCheckpointPayload
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int WindowChunks = 2;

    internal static (byte[] Data, int DecodedBytes) Encode(string json)
    {
        var length = Encoding.UTF8.GetByteCount(json);
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException("QuickSL checkpoint exceeds 4 MiB.");
        var raw = Encoding.UTF8.GetBytes(json);
        var compressed = new byte[length];
        if (BrotliEncoder.TryCompress(raw, compressed, out var count, quality: 3, window: 22) && count < length)
            return (compressed.AsSpan(0, count).ToArray(), length);
        return (raw, 0);
    }

    internal static bool TryDecode(byte[] data, int decodedBytes, byte[] hash, out string json)
    {
        json = string.Empty;
        if (data.Length is <= 0 or > MaxBytes || decodedBytes is < 0 or > MaxBytes
            || !SHA256.HashData(data).AsSpan().SequenceEqual(hash)) return false;

        if (decodedBytes == 0)
        {
            json = Encoding.UTF8.GetString(data);
            return true;
        }

        var raw = new byte[decodedBytes];
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(data, raw, out var consumed, out var written) != OperationStatus.Done
            || consumed != data.Length || written != decodedBytes) return false;

        json = Encoding.UTF8.GetString(raw);
        return true;
    }

    internal static int ChunkCount(int bytes) => (bytes + QuickSlSaveChunk.ChunkBytes - 1) / QuickSlSaveChunk.ChunkBytes;
}
