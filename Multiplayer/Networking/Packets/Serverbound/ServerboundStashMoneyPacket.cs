namespace Multiplayer.Networking.Packets.Serverbound;

/// <summary>
/// A client put a banknote in its wallet. Money is shared, so the host credits it and removes the banknote.
/// </summary>
public class ServerboundStashMoneyPacket
{
    public ushort ItemNetId { get; set; }
}
