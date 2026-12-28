
namespace Multiplayer.Networking.TransportLayers;

public readonly struct ChannelConfig
{
    public readonly int Priority;
    public readonly ushort Weight;

    public ChannelConfig(int priority, ushort weight)
    {
        Priority = priority;
        Weight = weight;
    }
}
