
namespace Multiplayer.Networking.Packets.Clientbound.Player;

internal class ClientboundCustomModelList
{
    public string[] Ids { get; set; }
    public string[] SHA256s { get; set; }
    public long TotalSize { get; set; }
}
