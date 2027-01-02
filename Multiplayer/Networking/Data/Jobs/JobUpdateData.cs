using DV.ThingTypes;
using LiteNetLib.Utils;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Networking.Data.Items;

namespace Multiplayer.Networking.Data.Jobs;

public struct JobUpdateStruct : INetSerializable
{
    public ushort JobNetID;
    public bool Invalid;
    public JobState JobState;
    public float StartTime;
    public float FinishTime;
    public ushort ItemNetID;
    public uint ValidationStationId;
    public ItemPositionData ItemPositionData;
    public NetworkedJob.DirtyCause Cause;

    public readonly void Serialize(NetDataWriter writer)
    {
        writer.Put(JobNetID);
        writer.Put(Invalid);

        //Invalid jobs will be deleted / deregistered
        if (Invalid)
            return;

        writer.Put((byte)JobState);
        writer.Put(StartTime);
        writer.Put(FinishTime);
        writer.Put(ItemNetID);
        writer.Put(ValidationStationId);
        ItemPositionData.Serialize(writer, ItemPositionData);
        writer.Put((byte)Cause);
    }

    public void Deserialize(NetDataReader reader)
    {
        JobNetID = reader.GetUShort();
        Invalid = reader.GetBool();

        if (Invalid)
            return;

        JobState = (JobState)reader.GetByte();
        StartTime = reader.GetFloat();
        FinishTime = reader.GetFloat();
        ItemNetID = reader.GetUShort();
        ValidationStationId = reader.GetUInt();
        ItemPositionData = ItemPositionData.Deserialize(reader);
        Cause = (NetworkedJob.DirtyCause)reader.GetByte();
    }
}
