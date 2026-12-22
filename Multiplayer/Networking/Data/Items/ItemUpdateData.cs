using LiteNetLib.Utils;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Serialization;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace Multiplayer.Networking.Data.Items;

public class ItemUpdateData
{
    [Flags]
    public enum ItemUpdateType : byte
    {
        None = 0,
        Create = 1,
        Destroy = 2,
        ItemState = 4,
        ItemPosition = 8,
        ObjectState = 16,
        SaveState = 32,     // carries the item's own save data (ItemSaveData JSON), e.g. battery level, banknote amount, gadget data
        FullSync = ItemState | ItemPosition | ObjectState,
    }

    /// <summary>What an installed gadget is placed on.</summary>
    public enum InstalledTargetType : byte
    {
        TrainCar = 0,
        CustomizationKey = 1,   // non-car customisations, identified by Customization.GetIdentificationKey()
    }

    public ItemUpdateType UpdateType { get; set; }

    /// <summary>
    /// The item's network id. In a Create sent by a client (registering a locally spawned item) this is a
    /// client-chosen temporary id that the host echoes back in <see cref="Packets.Clientbound.World.ClientboundItemRegisteredPacket"/>.
    /// </summary>
    public ushort ItemNetId { get; set; }
    public string PrefabName { get; set; }
    public ItemState ItemState { get; set; }

    /// <summary>
    /// Dropped/Thrown: world position (or local to <see cref="CarNetId"/> when it is set).
    /// Installed: local position relative to the customisation's parenting transform.
    /// </summary>
    public Vector3 ItemPosition { get; set; }
    public Quaternion ItemRotation { get; set; }
    public Vector3 ThrowDirection { get; set; }
    public byte Player { get; set; }
    public ushort CarNetId { get; set; }
    public bool AttachedFront { get; set; }
    public InstalledTargetType InstalledTarget { get; set; }
    public string CustomizationKey { get; set; }
    public Dictionary<string, object> States { get; set; }
    public string SaveData { get; set; }

    public void Serialize(NetDataWriter writer)
    {
        writer.Put((byte)UpdateType);
        writer.Put(ItemNetId);

        if (UpdateType == ItemUpdateType.Destroy)
            return;

        writer.Put((byte)ItemState);

        if (UpdateType.HasFlag(ItemUpdateType.Create))
            writer.Put(PrefabName);

        if (UpdateType.HasFlag(ItemUpdateType.Create) || UpdateType.HasFlag(ItemUpdateType.ItemState))
        {
            switch (ItemState)
            {
                case ItemState.Dropped:
                case ItemState.Thrown:
                    writer.Put(CarNetId);
                    Vector3Serializer.Serialize(writer, ItemPosition);
                    QuaternionSerializer.Serialize(writer, ItemRotation);

                    if (ItemState == ItemState.Thrown)
                        Vector3Serializer.Serialize(writer, ThrowDirection);
                    break;

                case ItemState.InInventory:
                case ItemState.InHand:
                    writer.Put(Player);
                    break;

                case ItemState.Attached:
                    writer.Put(CarNetId);
                    writer.Put(AttachedFront);
                    break;

                case ItemState.Installed:
                    writer.Put((byte)InstalledTarget);
                    if (InstalledTarget == InstalledTargetType.TrainCar)
                        writer.Put(CarNetId);
                    else
                        writer.Put(CustomizationKey ?? string.Empty);

                    Vector3Serializer.Serialize(writer, ItemPosition);
                    QuaternionSerializer.Serialize(writer, ItemRotation);
                    break;
            }
        }

        if (UpdateType.HasFlag(ItemUpdateType.Create) || UpdateType.HasFlag(ItemUpdateType.ObjectState))
        {
            if (States == null)
                writer.Put(0);
            else
            {
                writer.Put(States.Count);
                foreach (var state in States)
                {
                    writer.Put(state.Key);
                    SerializeTrackedValue(writer, state.Value);
                }
            }
        }

        if (UpdateType.HasFlag(ItemUpdateType.SaveState))
            writer.Put(SaveData ?? string.Empty);
    }

    public void Deserialize(NetDataReader reader)
    {
        UpdateType = (ItemUpdateType)reader.GetByte();
        ItemNetId = reader.GetUShort();

        if (UpdateType == ItemUpdateType.Destroy)
            return;

        ItemState = (ItemState)reader.GetByte();

        if (UpdateType.HasFlag(ItemUpdateType.Create))
            PrefabName = reader.GetString();

        if (UpdateType.HasFlag(ItemUpdateType.Create) || UpdateType.HasFlag(ItemUpdateType.ItemState))
        {
            switch (ItemState)
            {
                case ItemState.Dropped:
                case ItemState.Thrown:
                    CarNetId = reader.GetUShort();
                    ItemPosition = Vector3Serializer.Deserialize(reader);
                    ItemRotation = QuaternionSerializer.Deserialize(reader);

                    if (ItemState == ItemState.Thrown)
                        ThrowDirection = Vector3Serializer.Deserialize(reader);
                    break;

                case ItemState.InInventory:
                case ItemState.InHand:
                    Player = reader.GetByte();
                    break;

                case ItemState.Attached:
                    CarNetId = reader.GetUShort();
                    AttachedFront = reader.GetBool();
                    break;

                case ItemState.Installed:
                    InstalledTarget = (InstalledTargetType)reader.GetByte();
                    if (InstalledTarget == InstalledTargetType.TrainCar)
                        CarNetId = reader.GetUShort();
                    else
                        CustomizationKey = reader.GetString();

                    ItemPosition = Vector3Serializer.Deserialize(reader);
                    ItemRotation = QuaternionSerializer.Deserialize(reader);
                    break;
            }
        }

        if (UpdateType.HasFlag(ItemUpdateType.Create) || UpdateType.HasFlag(ItemUpdateType.ObjectState))
        {
            int stateCount = reader.GetInt();
            if (stateCount > 0)
            {
                States = new Dictionary<string, object>(stateCount);
                for (int i = 0; i < stateCount; i++)
                {
                    string key = reader.GetString();
                    object value = DeserializeTrackedValue(reader);
                    States[key] = value;
                }
            }
        }

        if (UpdateType.HasFlag(ItemUpdateType.SaveState))
        {
            SaveData = reader.GetString();
            if (string.IsNullOrEmpty(SaveData))
                SaveData = null;
        }
    }

    public ItemUpdateData Clone()
    {
        var clone = (ItemUpdateData)MemberwiseClone();
        if (States != null)
            clone.States = new Dictionary<string, object>(States);
        return clone;
    }

    private void SerializeTrackedValue(NetDataWriter writer, object value)
    {
        switch (value)
        {
            case bool v: writer.Put((byte)0); writer.Put(v); break;
            case int v: writer.Put((byte)1); writer.Put(v); break;
            case uint v: writer.Put((byte)2); writer.Put(v); break;
            case float v: writer.Put((byte)3); writer.Put(v); break;
            case string v: writer.Put((byte)4); writer.Put(v); break;
            case double v: writer.Put((byte)5); writer.Put(v); break;
            case byte v: writer.Put((byte)6); writer.Put(v); break;
            case ushort v: writer.Put((byte)7); writer.Put(v); break;
            default:
                throw new NotSupportedException($"ItemUpdateData.SerializeTrackedValue({ItemNetId}, {PrefabName ?? ""}) Unsupported type for serialization: {value?.GetType()}");
        }
    }

    private object DeserializeTrackedValue(NetDataReader reader)
    {
        byte typeCode = reader.GetByte();
        return typeCode switch
        {
            0 => reader.GetBool(),
            1 => reader.GetInt(),
            2 => reader.GetUInt(),
            3 => reader.GetFloat(),
            4 => reader.GetString(),
            5 => reader.GetDouble(),
            6 => reader.GetByte(),
            7 => reader.GetUShort(),
            _ => throw new NotSupportedException($"ItemUpdateData.DeserializeTrackedValue({ItemNetId}, {PrefabName ?? ""}) Unsupported type code for deserialization: {typeCode}"),
        };
    }
}
