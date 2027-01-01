namespace Multiplayer.Networking.Packets.Clientbound.World;

/// <summary>The contents of a shop's basket: units to buy per item module (Shop.scanItemResourceModules).</summary>
public class ClientboundShopBasketPacket
{
    public ushort ShopIndex { get; set; }
    public float[] UnitsToBuy { get; set; }
}
