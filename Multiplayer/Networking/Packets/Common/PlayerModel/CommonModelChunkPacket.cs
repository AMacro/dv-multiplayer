namespace Multiplayer.Networking.Packets.Common.PlayerModel;

public class CommonModelChunkPacket
{
    public string SHA256Hash { get; set; }
    public ushort ChunkIndex { get; set; }
    public byte[] ChunkData { get; set; }
}
