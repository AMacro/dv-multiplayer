namespace Multiplayer.Networking.Packets.Clientbound.World;

/// <summary>
/// Host's reply to a client registering an item that only existed on that client:
/// the client's temporary id and the network id the host assigned.
/// </summary>
public class ClientboundItemRegisteredPacket
{
    public ushort TemporaryId { get; set; }
    public ushort NetId { get; set; }
}
