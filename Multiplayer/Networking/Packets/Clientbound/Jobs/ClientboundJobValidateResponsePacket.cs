using DV.ThingTypes;
using Multiplayer.Networking.Data.Jobs;

namespace Multiplayer.Networking.Packets.Clientbound.Jobs;

public class ClientboundJobValidateResponsePacket
{
    public ushort JobNetId { get; set; }
    public bool Invalid { get; set; }
    public bool Cooldown {  get; set; }
    public JobState JobState { get; set; }
    public ValidationType ValidationType { get; set; }
}
