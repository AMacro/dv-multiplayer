using UnityEngine;

namespace Multiplayer.Networking.Packets.Common;

public enum CustomizationHoleAction : byte
{
    Add,
    Remove,
    Clear,
}

public class CommonCustomizationHolePacket
{
    /// <summary>The car the hole is in, or 0 if <see cref="CustomizationKey"/> is used (world, player house, ...).</summary>
    public ushort CarNetId { get; set; }
    public string CustomizationKey { get; set; }
    public CustomizationHoleAction Action { get; set; }
    public Vector3 Position { get; set; }
    public Vector3 Direction { get; set; }
}
