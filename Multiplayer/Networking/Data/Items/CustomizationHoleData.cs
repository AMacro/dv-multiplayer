using DV.Customization;
using LiteNetLib.Utils;
using Multiplayer.Networking.Serialization;
using System;
using System.Linq;
using UnityEngine;

namespace Multiplayer.Networking.Data.Items;

/// <summary>A drill hole left in a customisable object (e.g. a loco cab), relative to that object.</summary>
public readonly struct CustomizationHoleData(Vector3 position, Vector3 direction)
{
    public readonly Vector3 Position = position;
    public readonly Vector3 Direction = direction;

    public static CustomizationHoleData FromCollider(Collider hole)
    {
        return new CustomizationHoleData(hole.transform.localPosition, hole.transform.localRotation * Vector3.forward);
    }

    public static CustomizationHoleData[] FromCustomization(Customization customization)
    {
        if (customization == null)
            return [];

        return customization.Holes.Where(hole => hole != null).Select(FromCollider).ToArray();
    }

    public static void Serialize(NetDataWriter writer, CustomizationHoleData[] holes)
    {
        int count = Math.Min(holes?.Length ?? 0, ushort.MaxValue);
        writer.Put((ushort)count);

        for (int i = 0; i < count; i++)
        {
            Vector3Serializer.Serialize(writer, holes[i].Position);
            Vector3Serializer.Serialize(writer, holes[i].Direction);
        }
    }

    public static CustomizationHoleData[] DeserializeArray(NetDataReader reader)
    {
        var holes = new CustomizationHoleData[reader.GetUShort()];
        for (int i = 0; i < holes.Length; i++)
        {
            Vector3 position = Vector3Serializer.Deserialize(reader);
            Vector3 direction = Vector3Serializer.Deserialize(reader);
            holes[i] = new CustomizationHoleData(position, direction);
        }
        return holes;
    }
}
