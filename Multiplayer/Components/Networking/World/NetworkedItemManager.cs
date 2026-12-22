using System.Collections.Generic;
using System.Linq;
using DV.Utils;
using UnityEngine;
using JetBrains.Annotations;
using Multiplayer.Networking.Data;
using System;
using Multiplayer.Utils;
using DV;
using DV.CabControls;
using DV.Interaction;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Components.SaveGame;

namespace Multiplayer.Components.Networking.World;

public class NetworkedItemManager : SingletonBehaviour<NetworkedItemManager>
{
    /*
     * Server
     */

    //Culling distance for items
    public const float MAX_DISTANCE_TO_ITEM = 100f;
    public const float MAX_DISTANCE_TO_ITEM_SQR = MAX_DISTANCE_TO_ITEM * MAX_DISTANCE_TO_ITEM;
    public const float NEARBY_REMOVAL_DELAY = 3f; // 3 seconds delay
    public const float REACH_DISTANCE_BUFFER = 0.5f;
    public float MAX_REACH_DISTANCE = 4f + REACH_DISTANCE_BUFFER;         //from the game, but we should try to look up the value

    private const float INSTALL_RETRY_INTERVAL = 1f;
    private const int INSTALL_RETRY_LIMIT = 15;

    //caches for item snapshots
    private readonly List<ItemUpdateData> DestroyedItems = new(64);
    private readonly List<NetworkedItem> nearbyRemovalBuffer = new(64);

    /*
     * Client
     */

    //cache for client-sided items & spawns
    private readonly Dictionary<string, List<NetworkedItem>> CachedItems = new(1024); //Client cached items
    private readonly Dictionary<string, InventoryItemSpec> ItemPrefabs = new(1024);   //Item prefabs
    private bool ClientInitialised = false;

    // Items that exist only on this client and are waiting for the host to assign them a network id
    private readonly Dictionary<ushort, NetworkedItem> pendingRegistrations = [];
    private readonly HashSet<NetworkedItem> pendingRegistrationItems = [];
    private ushort nextTemporaryId = 1;
    private readonly List<ItemUpdateData> clientDestroyedItems = [];

    // The player's inventory is reported to the host, which saves it for the player's next visit
    private const float INVENTORY_CHECK_INTERVAL = 1f;
    private const float INVENTORY_FORCE_INTERVAL = 30f;
    private float nextInventoryCheck;
    private float lastInventorySend;
    private string lastInventorySignature;

    /*
     * Common
     */
    private readonly Queue<Tuple<ItemUpdateData, ServerPlayer>> ReceivedSnapshots = new(64);
    private readonly List<(NetworkedItem item, ItemUpdateData snapshot, float nextAttempt)> installRetries = [];
    private readonly Dictionary<NetworkedItem, int> installAttempts = [];

    protected override void Awake()
    {
        base.Awake();
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        NetworkLifecycle.Instance.Server.PlayerDisconnected += Server_OnPlayerDisconnected;

        try
        {
            MAX_REACH_DISTANCE = GrabberRaycasterDV.RAYCAST_MAX_DIST + REACH_DISTANCE_BUFFER;
        }
        catch (Exception ex)
        {
            NetworkLifecycle.Instance.Server.LogWarning($"NetworkedItemManager.Awake() Failed to find GrabberRaycasterDV\r\n{ex.Message}");
        }
    }

    protected void Start()
    {
        NetworkLifecycle.Instance.OnTick += Common_OnTick;

        BuildPrefabLookup();
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        if (UnloadWatcher.isQuitting)
            return;

        NetworkLifecycle.Instance.OnTick -= Common_OnTick;

        if (NetworkLifecycle.Instance.IsHost() && NetworkLifecycle.Instance.Server != null)
            NetworkLifecycle.Instance.Server.PlayerDisconnected -= Server_OnPlayerDisconnected;
    }

    public void AddDirtyItemSnapshot(NetworkedItem netItem, ItemUpdateData snapshot)
    {
        DestroyedItems.Add(snapshot);

        foreach (var player in NetworkLifecycle.Instance.Server.ServerPlayers)
        {
            player.KnownItems.Remove(netItem);
            player.NearbyItems.Remove(netItem);
        }
    }

    public void ReceiveSnapshots(List<ItemUpdateData> snapshots, ServerPlayer sender)
    {
        if (snapshots == null)
            return;

        foreach (var snapshot in snapshots)
        {
            if (snapshot != null)
                ReceivedSnapshots.Enqueue(new(snapshot, sender));
        }
    }

    #region Common

    private void Common_OnTick(uint tick)
    {
        ProcessReceived(tick);
        ProcessInstallRetries();

        if (NetworkLifecycle.Instance.IsHost())
        {
            UpdatePlayerItemLists();
            ProcessChanged(tick);
        }
        else
        {
            ProcessClientChanges();
        }
    }

    private void ProcessReceived(uint tick)
    {
        while (ReceivedSnapshots.Count > 0)
        {
            var snapshotInfo = ReceivedSnapshots.Dequeue();
            ItemUpdateData snapshot = snapshotInfo.Item1;
            try
            {
                if (snapshot == null || snapshot.UpdateType == ItemUpdateData.ItemUpdateType.None)
                {
                    Multiplayer.LogError($"NetworkedItemManager.ProcessReceived() Invalid Update Type: {snapshot?.UpdateType}, ItemNetId: {snapshot?.ItemNetId}, prefabName: {snapshot?.PrefabName}");
                    continue;
                }

                // Id 0 never refers to a networked item
                if (snapshot.ItemNetId == 0)
                {
                    Multiplayer.LogWarning($"NetworkedItemManager.ProcessReceived() Ignoring snapshot with no item id. Update Type: {snapshot.UpdateType}, prefabName: {snapshot.PrefabName}");
                    continue;
                }

                if (NetworkLifecycle.Instance.IsHost())
                    ProcessReceivedAsHost(snapshot, snapshotInfo.Item2, tick);
                else
                    ProcessReceivedAsClient(snapshot);
            }
            catch (Exception ex)
            {
                Multiplayer.LogError($"NetworkedItemManager.ProcessReceived() Error! {ex.GetType().Name}: {ex.Message}\r\n{ex.StackTrace}\r\nUpdate Type: {snapshot?.UpdateType}, ItemNetId: {snapshot?.ItemNetId}, prefabName: {snapshot?.PrefabName}, ItemState: {snapshot?.ItemState}");
            }
        }
    }

    /// <summary>A gadget's target (e.g. its car) was not available yet; try again shortly.</summary>
    public void RetryInstallLater(NetworkedItem item, ItemUpdateData snapshot)
    {
        installAttempts.TryGetValue(item, out int attempts);
        attempts++;

        if (attempts > INSTALL_RETRY_LIMIT)
        {
            installAttempts.Remove(item);
            Multiplayer.LogWarning($"NetworkedItemManager: giving up installing item {snapshot.ItemNetId} ({snapshot.PrefabName})");
            return;
        }

        installAttempts[item] = attempts;
        installRetries.Add((item, snapshot, Time.time + INSTALL_RETRY_INTERVAL));
    }

    public void InstallSucceeded(NetworkedItem item)
    {
        installAttempts.Remove(item);
    }

    private void ProcessInstallRetries()
    {
        if (installRetries.Count == 0)
            return;

        var due = installRetries.Where(r => r.item == null || Time.time >= r.nextAttempt).ToList();
        if (due.Count == 0)
            return;

        installRetries.RemoveAll(r => due.Contains(r));

        foreach (var retry in due)
        {
            // Superseded (destroyed, re-used under another id) since the attempt was queued
            if (retry.item == null || retry.item.NetId != retry.snapshot.ItemNetId)
                continue;

            retry.item.ReceiveSnapshot(retry.snapshot, false);
        }
    }

    #endregion

    #region Server

    private void UpdatePlayerItemLists()
    {
        float currentTime = Time.time;

        var allItems = NetworkedItem.GetAll();

        foreach (var player in NetworkLifecycle.Instance.Server.ServerPlayers)
        {
            if (player.LoadingState < PlayerLoadingState.ReadyForItems)
                continue;

            Vector3 playerPosition = player.WorldPosition;

            foreach (var item in allItems)
            {
                if (item == null || item.NetId == 0)
                    continue;

                float sqrDistance = (playerPosition - item.transform.position).sqrMagnitude;

                if (sqrDistance <= MAX_DISTANCE_TO_ITEM_SQR)
                    player.NearbyItems[item] = currentTime;
            }

            // Remove items that are no longer nearby (collected first; removing while iterating skips entries)
            nearbyRemovalBuffer.Clear();
            foreach (var kvp in player.NearbyItems)
            {
                if (kvp.Key == null || currentTime - kvp.Value > NEARBY_REMOVAL_DELAY)
                    nearbyRemovalBuffer.Add(kvp.Key);
            }

            foreach (var item in nearbyRemovalBuffer)
                player.NearbyItems.Remove(item);
        }
    }

    private void ProcessChanged(uint tick)
    {
        Dictionary<ushort, ItemUpdateData> dirtyItems = new();

        foreach (var item in NetworkedItem.GetAll())
        {
            if (item == null || item.NetId == 0)
                continue;

            ItemUpdateData snapshot = item.GetSnapshot();
            if (snapshot != null)
                dirtyItems[snapshot.ItemNetId] = snapshot;
        }

        foreach (var player in NetworkLifecycle.Instance.Server.ServerPlayers)
        {
            if (player.LoadingState < PlayerLoadingState.ReadyForItems)
                continue;

            List<ItemUpdateData> playerUpdates = [];

            // Process nearby items
            foreach (var nearbyItem in player.NearbyItems.Keys)
            {
                if (nearbyItem == null || nearbyItem.Item == null)
                    continue;

                if (!player.KnownItems.ContainsKey(nearbyItem))
                {
                    // Job papers are created on each client from the job itself
                    if (IsJobPaper(nearbyItem.Item))
                    {
                        player.KnownItems[nearbyItem] = tick;
                        continue;
                    }

                    // Items in someone's hands or inventory are invisible to everyone else; they are
                    // created for other players once they are put back into the world
                    if (nearbyItem.RemoteHolder != 0 || NetworkedItem.IsHeldState(nearbyItem.GetItemState()))
                        continue;

                    // This is a new item for the player
                    ItemUpdateData snapshot = nearbyItem.CreateUpdateData(ItemUpdateData.ItemUpdateType.Create);
                    if (snapshot == null)
                        continue;

                    player.KnownItems[nearbyItem] = tick;
                    playerUpdates.Add(snapshot);
                }
                else
                {
                    // Check if this item changed this tick
                    dirtyItems.TryGetValue(nearbyItem.NetId, out ItemUpdateData dirtyUpdate);

                    // Or was changed by another player since this player was last updated
                    if (dirtyUpdate == null && player.KnownItems[nearbyItem] < nearbyItem.LastDirtyTick)
                        dirtyUpdate = nearbyItem.CreateUpdateData(ItemUpdateData.ItemUpdateType.FullSync);

                    if (dirtyUpdate != null)
                    {
                        playerUpdates.Add(dirtyUpdate);
                        player.KnownItems[nearbyItem] = tick;
                    }
                }
            }

            playerUpdates.AddRange(DestroyedItems);

            if (playerUpdates.Count > 0)
                NetworkLifecycle.Instance.Server.SendItemsChangePacket(playerUpdates, player);
        }

        DestroyedItems.Clear();
    }

    private void ProcessReceivedAsHost(ItemUpdateData snapshot, ServerPlayer player, uint tick)
    {
        if (player == null)
        {
            NetworkLifecycle.Instance.Server.LogWarning($"NetworkedItemManager.ProcessReceivedAsHost() snapshot for {snapshot.ItemNetId} has no sender");
            return;
        }

        // Never trust the client's idea of who sent the update
        snapshot.Player = player.PlayerId;

        if (snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.Create))
        {
            Server_RegisterClientItem(snapshot, player, tick);
            return;
        }

        if (!NetworkedItem.TryGet(snapshot.ItemNetId, out NetworkedItem netItem))
        {
            NetworkLifecycle.Instance.Server.LogDebug(() => $"NetworkedItemManager.ProcessReceivedAsHost() NetworkedItem not found! Update Type: {snapshot.UpdateType}, ItemNetId: {snapshot.ItemNetId}, player: {player.Username}");
            return;
        }

        if (!ValidatePlayerAction(snapshot, netItem, player))
        {
            NetworkLifecycle.Instance.Server.LogWarning($"NetworkedItemManager.ProcessReceivedAsHost() Player action validation failed for ItemNetId: {snapshot.ItemNetId}, player: {player.Username}");
            return;
        }

        if (snapshot.UpdateType == ItemUpdateData.ItemUpdateType.Destroy)
        {
            NetworkLifecycle.Instance.Server.LogDebug(() => $"{player.Username} used up item {snapshot.ItemNetId} ({netItem.name})");
            Destroy(netItem.gameObject);
            return;
        }

        netItem.ReceiveSnapshot(snapshot, true);
        netItem.MarkRemotelyChanged();

        // The sender already has this state. Gadget placements are echoed back so the sender adopts
        // the host's gadget id (used to wire gadgets together).
        bool echoToSender = snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.ItemState) && snapshot.ItemState == ItemState.Installed;
        if (!echoToSender && player.KnownItems.ContainsKey(netItem))
            player.KnownItems[netItem] = tick;
    }

    /// <summary>
    /// A client put an item that only existed on its machine (e.g. from its own saved inventory) into the world.
    /// The host spawns the authoritative copy and tells the client which network id it now has.
    /// </summary>
    private void Server_RegisterClientItem(ItemUpdateData snapshot, ServerPlayer player, uint tick)
    {
        ushort temporaryId = snapshot.ItemNetId;

        if (!NetworkedItem.IsWorldState(snapshot.ItemState))
        {
            NetworkLifecycle.Instance.Server.LogWarning($"Ignoring item registration from {player.Username}: {snapshot.PrefabName} in state {snapshot.ItemState}");
            return;
        }

        GameObject prefab = GetItemPrefab(snapshot.PrefabName);
        if (prefab == null)
        {
            NetworkLifecycle.Instance.Server.LogWarning($"Ignoring item registration from {player.Username}: unknown prefab \"{snapshot.PrefabName}\"");
            return;
        }

        Vector3 position = snapshot.ItemState == ItemState.Installed ? player.WorldPosition : snapshot.ItemPosition + WorldMover.currentMove;
        GameObject itemGO = Instantiate(prefab, position, snapshot.ItemRotation, WorldMover.OriginShiftParent);

        NetworkedItem netItem = itemGO.GetOrAddComponent<NetworkedItem>();
        if (netItem.NetId == 0)
            netItem.AssignNewId();

        if (itemGO.TryGetComponent(out InventoryItemSpec spec))
            spec.BelongsToPlayer = true;

        if (snapshot.ItemState != ItemState.Installed && itemGO.TryGetComponent(out ItemBase itemBase))
            StorageController.Instance.AddItemToWorldStorage(itemBase);

        snapshot.ItemNetId = netItem.NetId;
        netItem.ReceiveSnapshot(snapshot, true);
        netItem.MarkRemotelyChanged();

        if (snapshot.ItemState != ItemState.Installed)
            player.KnownItems[netItem] = tick;

        NetworkLifecycle.Instance.Server.SendItemRegistered(player, temporaryId, netItem.NetId);
        NetworkLifecycle.Instance.Server.LogDebug(() => $"Registered {snapshot.PrefabName} from {player.Username} as item {netItem.NetId} ({snapshot.ItemState})");
    }

    private bool ValidatePlayerAction(ItemUpdateData snapshot, NetworkedItem netItem, ServerPlayer player)
    {
        // Another player is holding this item
        if (netItem.RemoteHolder != 0 && netItem.RemoteHolder != player.PlayerId)
            return false;

        return true;
    }

    private void Server_OnPlayerDisconnected(ServerPlayer player)
    {
        if (player == null)
            return;

        // Items the player was carrying are stored with their inventory and come back with them;
        // leaving the host's hidden copies would duplicate them on the player's return
        foreach (ushort netId in player.OwnedItems.ToArray())
        {
            if (NetworkedItem.TryGet(netId, out NetworkedItem netItem) && netItem.RemoteHolder == player.PlayerId)
            {
                NetworkLifecycle.Instance.Server.LogDebug(() => $"Removing item {netId} ({netItem.name}) carried by disconnected player {player.Username}");
                Destroy(netItem.gameObject);
            }
        }
    }
    #endregion

    #region Client

    private void ProcessClientChanges()
    {
        if (!ClientInitialised)
            return;

        List<ItemUpdateData> changedItems = [];

        foreach (var item in NetworkedItem.GetAll())
        {
            if (item == null)
                continue;

            if (item.NetId != 0)
            {
                ItemUpdateData snapshot = item.GetSnapshot();
                if (snapshot != null)
                    changedItems.Add(snapshot);

                continue;
            }

            // An item that only exists here (e.g. from this player's saved inventory)
            if (item.IsCached || pendingRegistrationItems.Contains(item) || item.Item == null || IsJobPaper(item.Item))
                continue;

            ushort temporaryId = NextTemporaryId();
            ItemUpdateData registration = item.GetRegistrationSnapshot(temporaryId);
            if (registration == null)
                continue;

            pendingRegistrations[temporaryId] = item;
            pendingRegistrationItems.Add(item);
            changedItems.Add(registration);
            Multiplayer.LogDebug(() => $"Registering local item {item.name} with the host (temporary id {temporaryId})");
        }

        if (clientDestroyedItems.Count > 0)
        {
            changedItems.AddRange(clientDestroyedItems);
            clientDestroyedItems.Clear();
        }

        if (changedItems.Count > 0)
            NetworkLifecycle.Instance.Client.SendItemsChangePacket(changedItems);

        ReportInventory();
    }

    private void ReportInventory()
    {
        if (Time.time < nextInventoryCheck || StartingItemsController.Instance == null || !StartingItemsController.Instance.itemsLoaded)
            return;

        nextInventoryCheck = Time.time + INVENTORY_CHECK_INTERVAL;

        try
        {
            var inventory = PlayerInventorySerializer.CaptureLocalInventory();
            if (inventory == null)
                return;

            string signature = Newtonsoft.Json.JsonConvert.SerializeObject(inventory.Select(i => (i.itemPrefabName, i.inventorySlotIndex, i.inLockedSlot, i.isDropped, i.isGrabbed, i.state?.ToString(Newtonsoft.Json.Formatting.None))));

            if (signature == lastInventorySignature && Time.time - lastInventorySend < INVENTORY_FORCE_INTERVAL)
                return;

            lastInventorySignature = signature;
            lastInventorySend = Time.time;
            NetworkLifecycle.Instance.Client.SendPlayerInventory(PlayerInventorySerializer.ToNetwork(inventory));
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"NetworkedItemManager.ReportInventory() {ex.Message}");
        }
    }

    private ushort NextTemporaryId()
    {
        ushort id = nextTemporaryId++;
        if (nextTemporaryId == 0)
            nextTemporaryId = 1;
        return id;
    }

    public void Client_ItemDestroyed(ushort netId)
    {
        clientDestroyedItems.Add(new ItemUpdateData { UpdateType = ItemUpdateData.ItemUpdateType.Destroy, ItemNetId = netId });
    }

    public void Client_OnItemRegistered(ushort temporaryId, ushort netId)
    {
        if (!pendingRegistrations.TryGetValue(temporaryId, out NetworkedItem item))
        {
            Multiplayer.LogWarning($"Host registered unknown temporary item id {temporaryId} as {netId}");
            return;
        }

        pendingRegistrations.Remove(temporaryId);
        pendingRegistrationItems.Remove(item);

        if (item == null)
        {
            // Used up before the host answered
            Client_ItemDestroyed(netId);
            return;
        }

        item.OnRegistered(netId);
        Multiplayer.LogDebug(() => $"Local item {item.name} registered as {netId}");
    }

    private void ProcessReceivedAsClient(ItemUpdateData snapshot)
    {
        NetworkedItem.TryGet(snapshot.ItemNetId, out NetworkedItem netItem);

        if (snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.Create))
        {
            if (netItem != null)
            {
                // Same item already present: just bring it up to date
                if (netItem.Item?.InventorySpecs?.ItemPrefabName == snapshot.PrefabName)
                {
                    netItem.gameObject.SetActive(true);
                    netItem.ReceiveSnapshot(snapshot, false);
                    return;
                }

                SendToCache(netItem);
            }

            CreateItem(snapshot);
        }
        else if (snapshot.UpdateType == ItemUpdateData.ItemUpdateType.Destroy)
        {
            if (netItem != null)
                SendToCache(netItem);
        }
        else if (netItem != null)
        {
            netItem.ReceiveSnapshot(snapshot, false);
        }
        else
        {
            NetworkLifecycle.Instance.Client.LogDebug(() => $"NetworkedItemManager.ProcessReceivedAsClient() NetworkedItem not found on client! Update Type: {snapshot.UpdateType}, ItemNetId: {snapshot.ItemNetId}");
        }
    }
    #endregion

    #region Item Cache And Management
    private void CreateItem(ItemUpdateData snapshot)
    {
        if (snapshot == null || snapshot.ItemNetId == 0)
        {
            Multiplayer.LogError($"NetworkedItemManager.CreateItem() Invalid snapshot! ItemNetId: {snapshot?.ItemNetId}, prefabName: {snapshot?.PrefabName}");
            return;
        }

        NetworkedItem newItem = GetFromCache(snapshot.PrefabName);

        if (newItem == null)
        {
            GameObject prefab = GetItemPrefab(snapshot.PrefabName);
            if (prefab == null)
            {
                Multiplayer.LogError($"NetworkedItemManager.CreateItem() Unable to load prefab for ItemNetId: {snapshot.ItemNetId}, prefabName: {snapshot.PrefabName}");
                return;
            }

            //create a new item
            GameObject gameObject = Instantiate(prefab, snapshot.ItemPosition + WorldMover.currentMove, snapshot.ItemRotation, WorldMover.OriginShiftParent);

            //Make sure we have a NetworkedItem
            newItem = gameObject.GetOrAddComponent<NetworkedItem>();
        }

        newItem.OnTakenFromCache();
        newItem.gameObject.SetActive(true);
        newItem.NetId = snapshot.ItemNetId;

        // The host decides where world items are; a client-side respawn would only move the local copy
        RespawnOnDrop respawn = newItem.GetComponent<RespawnOnDrop>();
        respawn?.SetMaxDistance(float.MaxValue);

        newItem.ReceiveSnapshot(snapshot, false);
    }

    /// <summary>
    /// Resolves an item prefab by name. Some items (e.g. Banknotes) are not in the item catalogue and are
    /// only reachable through Resources, which is how the game itself spawns them.
    /// </summary>
    public GameObject GetItemPrefab(string prefabName)
    {
        if (string.IsNullOrEmpty(prefabName))
            return null;

        if (ItemPrefabs.TryGetValue(prefabName, out InventoryItemSpec spec) && spec != null)
            return spec.gameObject;

        return Resources.Load(prefabName) as GameObject;
    }

    private void BuildPrefabLookup()
    {
        foreach (var item in Globals.G.Items.items)
        {
            if (item != null && !string.IsNullOrEmpty(item.ItemPrefabName) && !ItemPrefabs.ContainsKey(item.ItemPrefabName))
                ItemPrefabs[item.ItemPrefabName] = item;
        }
    }

    public void CacheWorldItems()
    {
        if (NetworkLifecycle.Instance.IsHost())
            return;

        // Remove all spawned world items and place them into a cache for later use
        foreach (var item in NetworkedItem.GetAll().ToArray())
        {
            try
            {
                if (item.Item != null && !item.Item.IsEssential() && !item.Item.IsGrabbed() && !StorageController.Instance.StorageInventory.ContainsItem(item.Item))
                    SendToCache(item);
            }
            catch (Exception ex)
            {
                NetworkLifecycle.Instance.Client.LogError($"Error Caching Spawned Item: {ex.Message}");
            }
        }

        ClientInitialised = true;
    }

    private NetworkedItem GetFromCache(string prefabName)
    {
        if (CachedItems.TryGetValue(prefabName, out var items))
        {
            while (items.Count > 0)
            {
                var cachedItem = items[items.Count - 1];
                items.RemoveAt(items.Count - 1);

                if (cachedItem != null)
                    return cachedItem;
            }
        }

        return null;
    }

    private void SendToCache(NetworkedItem netItem)
    {
        if (netItem == null || netItem.Item == null)
            return;

        string prefabName = netItem.Item.InventorySpecs?.itemPrefabName;

        netItem.OnCached();

        // An installed gadget must come off its customisation first
        var gadget = netItem.GadgetItem?.Gadget;
        if (gadget != null && gadget.IsLinked)
            gadget.ForceRemove(false);

        netItem.gameObject.SetActive(false);

        // Neutralise the respawn checker while the item sits in the cache. It must not be destroyed:
        // StorageController.AddItemToStorageItemList calls RespawnOnDrop.UpdateSpawnParams() unguarded,
        // so a missing component throws and leaves unusable "ghost" items (identified in #164).
        RespawnOnDrop respawn = netItem.Item.GetComponent<RespawnOnDrop>();
        respawn?.SetMaxDistance(float.MaxValue);

        StorageController storage = SingletonBehaviour<StorageController>.Instance;
        if (storage.GetBelongingStorage(netItem.Item.gameObject) != null)
            storage.RemoveItemFromStorageItemList(netItem.Item);

        if (netItem.Item.InventorySpecs != null)
            netItem.Item.InventorySpecs.BelongsToPlayer = false;

        netItem.NetId = 0;

        if (string.IsNullOrEmpty(prefabName))
            return;

        if (!CachedItems.TryGetValue(prefabName, out var list))
        {
            list = [];
            CachedItems[prefabName] = list;
        }
        list.Add(netItem);
    }

    #endregion

    /// <summary>Job papers are created by each client from the job itself and are never replicated as generic items.</summary>
    public static bool IsJobPaper(ItemBase item)
    {
        return item != null
            && (item.GetComponent<JobOverview>() != null
                || item.GetComponent<JobBooklet>() != null
                || item.GetComponent<JobReport>() != null
                || item.GetComponent<JobExpiredReport>() != null
                || item.GetComponent<JobMissingLicenseReport>() != null);
    }

    [UsedImplicitly]
    public new static string AllowAutoCreate()
    {
        return $"[{nameof(NetworkedItemManager)}]";
    }
}
