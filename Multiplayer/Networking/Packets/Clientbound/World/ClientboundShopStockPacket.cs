namespace Multiplayer.Networking.Packets.Clientbound.World;

/// <summary>Shop stock: items purchased (and not yet restocked) per entry of GlobalShopController.shopItemsData.</summary>
public class ClientboundShopStockPacket
{
    public int[] PurchasedItems { get; set; }
}
