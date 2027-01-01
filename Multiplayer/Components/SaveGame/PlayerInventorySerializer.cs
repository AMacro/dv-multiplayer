using DV.CabControls;
using DV.Utils;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Data.Items;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Multiplayer.Components.SaveGame;

/// <summary>
/// Converts between a player's inventory and the data sent to / stored by the host. The local inventory is
/// captured with the game's own StorageSerializer, so it holds exactly what a single player save would.
/// </summary>
public static class PlayerInventorySerializer
{
    private const string INVENTORY_KEY = "Storage_Inventory";

    /// <summary>Default kit for players without a saved inventory.</summary>
    private static readonly (string prefab, string state)[] DefaultKit =
    [
        ("shovel", null),
        ("lighter", null),
        ("Oiler", null),
        ("Lantern", null),
        ("Flashlight", "{\"Restock\": true,\"Battery_power\": 100}"),
        ("Hanger", null),
        ("DuctTape", null),
    ];
    private const int DEFAULT_KIT_FIRST_SLOT = 14;

    public static List<StorageItemData> CaptureLocalInventory()
    {
        StorageBase inventory = SingletonBehaviour<StorageController>.Instance?.StorageInventory;
        if (inventory == null)
            return null;

        SaveGameData temp = new();
        inventory.SaveStorage(temp);

        List<StorageItemData> items = temp.GetObject<List<StorageItemData>>(INVENTORY_KEY) ?? [];

        // Job papers are recreated from the job itself
        items.RemoveAll(i => i == null || IsJobPaperPrefab(i.itemPrefabName));

        return items;
    }

    private static bool IsJobPaperPrefab(string prefabName)
    {
        GameObject prefab = NetworkedItemManager.Instance.GetItemPrefab(prefabName);
        return prefab != null && prefab.TryGetComponent(out ItemBase item) && NetworkedItemManager.IsJobPaper(item);
    }

    public static PlayerItemSaveData[] ToNetwork(IEnumerable<StorageItemData> items)
    {
        return items.Where(i => i != null).Select(i => new PlayerItemSaveData
        {
            ItemPrefabName = i.itemPrefabName,
            ItemPositionX = i.itemPositionX,
            ItemPositionY = i.itemPositionY,
            ItemPositionZ = i.itemPositionZ,
            ItemRotationX = i.itemRotationX,
            ItemRotationY = i.itemRotationY,
            ItemRotationZ = i.itemRotationZ,
            ItemRotationW = i.itemRotationW,
            BelongsToPlayer = i.belongsToPlayer,
            IsGrabbed = i.isGrabbed,
            CarGuid = i.carGuid,
            ContainerId = i.containerId,
            State = i.state,
            InventorySlotIndex = i.inventorySlotIndex,
            ContainerSlotIndex = i.containerSlotIndex,
            InLockedSlot = i.inLockedSlot,
            IsDropped = i.isDropped,
        }).ToArray();
    }

    public static List<StorageItemData> FromNetwork(IEnumerable<PlayerItemSaveData> items)
    {
        return items.Where(i => !string.IsNullOrEmpty(i.ItemPrefabName)).Select(i => new StorageItemData
        (
            i.ItemPrefabName,
            new Vector3(i.ItemPositionX, i.ItemPositionY, i.ItemPositionZ),
            new Quaternion(i.ItemRotationX, i.ItemRotationY, i.ItemRotationZ, i.ItemRotationW),
            i.BelongsToPlayer,
            i.IsGrabbed,
            i.CarGuid,
            i.State,
            i.InventorySlotIndex,
            i.ContainerSlotIndex,
            i.InLockedSlot,
            i.IsDropped,
            i.ContainerId
        )).ToList();
    }

    public static PlayerItemSaveData[] GetDefaultKit()
    {
        return DefaultKit.Select((item, index) => new PlayerItemSaveData
        {
            ItemPrefabName = item.prefab,
            BelongsToPlayer = true,
            InventorySlotIndex = DEFAULT_KIT_FIRST_SLOT + index,
            State = string.IsNullOrEmpty(item.state) ? [] : Newtonsoft.Json.Linq.JObject.Parse(item.state),
        }).ToArray();
    }
}
