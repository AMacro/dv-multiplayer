namespace Multiplayer.Networking.Packets.Serverbound;

/// <summary>A client scanned a shop item to add one to the shop's basket.</summary>
public class ServerboundShopScanPacket
{
    /// <summary>Index of the shop in GlobalShopController.globalShopList.</summary>
    public ushort ShopIndex { get; set; }

    /// <summary>Index of the item's module in Shop.scanItemResourceModules.</summary>
    public ushort ModuleIndex { get; set; }
}
