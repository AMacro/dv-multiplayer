

namespace Multiplayer.Networking.Packets.Common.PlayerModel;

public class CommonModelMetadataPacket
{
    public string CharacterId { get; set; }
    public string SHA256Hash { get; set; }
    public int BundleSize { get; set; }
}
