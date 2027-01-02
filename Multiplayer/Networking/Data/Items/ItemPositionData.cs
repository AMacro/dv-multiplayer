using LiteNetLib.Utils;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Serialization;
using System;
using UnityEngine;

namespace Multiplayer.Networking.Data.Items;

public struct ItemPositionData
{
    public Vector3 Position;
    public Quaternion Rotation;

    public static ItemPositionData FromItem(NetworkedItem item)
    {
        if (item != null && item.Item != null)
        {
            //Multiplayer.Log($"ItemPositionData.FromItem() Position: {item.Item.transform.position}, Less currentMove: {item.Item.transform.position - WorldMover.currentMove } ");
            return new ItemPositionData
            {
                Position = item.Item.transform.position - WorldMover.currentMove,
                Rotation = item.Item.transform.rotation,
            };
        }
        else
        {
            Multiplayer.LogError($"{nameof(ItemPositionData)}.FromItem was passed a null, returning Vec3.zero and Qua.ident!\n{Environment.StackTrace}");
            return new()
            {
                Position = Vector3.zero,
                Rotation = Quaternion.identity,
            };
        }
    }

    public static void Serialize(NetDataWriter writer, ItemPositionData data)
    {
        Vector3Serializer.Serialize(writer, data.Position);
        QuaternionSerializer.Serialize(writer, data.Rotation);
    }

    public static ItemPositionData Deserialize(NetDataReader reader)
    {
        return new ItemPositionData
        {
            Position = Vector3Serializer.Deserialize(reader),
            Rotation = QuaternionSerializer.Deserialize(reader),
        };
    }
}
