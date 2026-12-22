using Multiplayer.Networking.Data.Items;

namespace Multiplayer.Networking.Packets.Serverbound;

/// <summary>
/// The client's current inventory, stored by the host with the player's save data so the player
/// gets their own items back when they rejoin.
/// </summary>
public class ServerboundPlayerInventoryPacket
{
    public PlayerItemSaveData[] Items { get; set; }
}
