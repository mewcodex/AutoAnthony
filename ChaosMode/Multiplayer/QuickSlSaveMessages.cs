using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace AutoAnthony.Multiplayer;

internal struct QuickSlSaveChunk : INetMessage
{
    internal const int ChunkBytes = 128 * 1024;
    internal const int HashBytes = 32;

    internal uint RequestId;
    internal int TotalBytes;
    internal int DecodedBytes;
    internal int Index;
    internal byte[] Hash;
    internal byte[] Data;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteInt(TotalBytes);
        writer.WriteInt(DecodedBytes);
        writer.WriteInt(Index);
        writer.WriteBytes(Hash, HashBytes);
        writer.WriteInt(Data.Length);
        writer.WriteBytes(Data, Data.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        TotalBytes = reader.ReadInt();
        DecodedBytes = reader.ReadInt();
        Index = reader.ReadInt();
        Hash = new byte[HashBytes];
        reader.ReadBytes(Hash, HashBytes);
        var length = reader.ReadInt();
        if (length is <= 0 or > ChunkBytes) throw new InvalidDataException("Invalid QuickSL chunk size.");
        Data = new byte[length];
        reader.ReadBytes(Data, length);
    }
}

internal struct QuickSlSaveProgress : INetMessage
{
    internal const int Cancelled = -1;

    internal uint RequestId;
    internal int ReceivedChunks;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteInt(ReceivedChunks);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        ReceivedChunks = reader.ReadInt();
    }
}
