namespace Multiplayer.Networking.Packets.Common.PlayerModel;

public class CommonModelChangePacket
{
    public byte PlayerId { get; set; }
    public string CharacterId { get; set; }
    public string SHA256Hash { get; set; }
}
