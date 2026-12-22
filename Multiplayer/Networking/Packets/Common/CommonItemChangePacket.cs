using LiteNetLib.Utils;
using System.Collections.Generic;
using System;
using Multiplayer.Networking.Data.Items;

namespace Multiplayer.Networking.Packets.Common;

public class CommonItemChangePacket : INetSerializable
{
    private const int COMPRESS_AFTER_COUNT = 50;

    public List<ItemUpdateData> Items = new List<ItemUpdateData>();

    public void Deserialize(NetDataReader reader)
    {

        Items.Clear();

        //Multiplayer.LogDebug(()=>"CommonItemChangePacket.Deserialize()");
        //Multiplayer.LogDebug(() => $"CommonItemChangePacket.Deserialize()\r\nBytes: {BitConverter.ToString(reader.RawData).Replace("-", " ")}");

        try
        {
            bool compressed = reader.GetBool();
            if (compressed)
            {
                DeserializeCompressed(reader);
            }
            else
            {
                DeserializeRaw(reader);
            }

            //Multiplayer.LogDebug(() => $"CommonItemChangePacket.Deserialize() post-itemCount {Items?.Count} ");
        }
        catch (Exception ex)
        {
            Multiplayer.LogError($"Error in CommonItemChangePacket.Deserialize: {ex.Message}");
        }
    }

    private void DeserializeCompressed(NetDataReader reader)
    {
        int itemCount = reader.GetInt();
        byte[] compressedData = reader.GetBytesWithLength();
        //Multiplayer.LogDebug(() => $"CommonItemChangePacket.DeserializeCompressed() itemCount {itemCount} length: {compressedData.Length}");

        byte[] decompressedData = PacketCompression.Decompress(compressedData);
        //Multiplayer.Log($"CommonItemChangePacket.DeserializeCompressed() Compressed: {compressedData.Length} Decompressed: {decompressedData.Length}");

        NetDataReader decompressedReader = new NetDataReader(decompressedData);
        
        //Items.Capacity = itemCount;

        for (int i = 0; i < itemCount; i++)
        {
            var item = new ItemUpdateData();
            item.Deserialize(decompressedReader);
            Items.Add(item);
        }
    }

    private void DeserializeRaw(NetDataReader reader)
    {
        int itemCount = reader.GetInt();
        //Multiplayer.LogDebug(() => $"CommonItemChangePacket.DeserializeRaw() itemCount: {itemCount}");

        for (int i = 0; i < itemCount; i++)
        {
            var item = new ItemUpdateData();
            item.Deserialize(reader);
            Items.Add(item);
        }
    }

    public void Serialize(NetDataWriter writer)
    {
        //Multiplayer.LogDebug(() => "CommonItemChangePacket.Serialize()");
        //Multiplayer.LogDebug(() => $"CommonItemChangePacket.Serialize() Data Before\r\nBytes: {BitConverter.ToString(writer.CopyData()).Replace("-", " ")}");
        
        try
        {
            if (Items.Count > COMPRESS_AFTER_COUNT)
            {
                SerializeCompressed(writer);
            }
            else
            {
                SerializeRaw(writer);
            }

            //Multiplayer.LogDebug(() => $"CommonItemChangePacket.Serialize() Data After\r\nBytes: {BitConverter.ToString(writer.CopyData()).Replace("-", " ")}");
        }
        catch (Exception ex)
        {
            Multiplayer.LogError($"CommonItemChangePacket.Serialize: {ex.Message}\r\n{ex.StackTrace}");
        }
    }

    /// <summary>
    /// Serializes each item into its own buffer so that one item that fails to serialize is skipped,
    /// rather than leaving a half-written entry that corrupts every item after it.
    /// </summary>
    private byte[] SerializeItems(out int count)
    {
        NetDataWriter dataWriter = new NetDataWriter();
        NetDataWriter itemWriter = new NetDataWriter();
        count = 0;

        foreach (var item in Items)
        {
            if (item == null)
                continue;

            itemWriter.Reset();
            try
            {
                item.Serialize(itemWriter);
            }
            catch (Exception ex)
            {
                Multiplayer.LogError($"CommonItemChangePacket: skipping item {item.ItemNetId} ({item.PrefabName}): {ex.Message}");
                continue;
            }

            dataWriter.Put(itemWriter.Data, 0, itemWriter.Length);
            count++;
        }

        return dataWriter.CopyData();
    }

    private void SerializeCompressed(NetDataWriter writer)
    {
        byte[] data = SerializeItems(out int count);

        writer.Put(true); // compressed data stream
        writer.Put(count);
        writer.PutBytesWithLength(PacketCompression.Compress(data));
    }

    private void SerializeRaw(NetDataWriter writer)
    {
        byte[] data = SerializeItems(out int count);

        writer.Put(false); // uncompressed data stream
        writer.Put(count);
        writer.Put(data);
    }
}
