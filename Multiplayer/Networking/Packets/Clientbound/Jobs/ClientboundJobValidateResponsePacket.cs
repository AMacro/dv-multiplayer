using Multiplayer.Networking.Data.Jobs;

namespace Multiplayer.Networking.Packets.Clientbound.Jobs;

public class ClientboundJobValidateResponsePacket
{
    public ushort JobNetId { get; set; }
    public bool Invalid { get; set; }
    public JobRejectReason RejectReason { get; set; }
}
