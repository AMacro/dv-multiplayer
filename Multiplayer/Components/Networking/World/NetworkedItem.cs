using DV.CabControls;
using DV.Customization;
using DV.Customization.Gadgets;
using DV.Interaction;
using DV.InventorySystem;
using DV.Items;
using DV.JObjectExtstensions;
using Multiplayer.Components.Networking.Train;
using Multiplayer.Networking.Data;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Patches.World.Items;
using Multiplayer.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Multiplayer.Components.Networking.World;

public enum ItemState : byte
{
    Dropped,        //belongs to the world
    Thrown,         //was thrown by player
    InHand,         //held by player
    InInventory,    //in player's inventory
    Attached,       //attached to another object (e.g. EOT Lanterns)
    Installed,      //a gadget installed on a customisation (e.g. a loco cab)
}

public class NetworkedItem : IdMonoBehaviour<ushort, NetworkedItem>
{
    #region Lookup Cache
    private static readonly Dictionary<ItemBase, NetworkedItem> itemBaseToNetworkedItem = new(4096);

    public static Dictionary<ItemBase, NetworkedItem>.ValueCollection GetAll() => itemBaseToNetworkedItem.Values;

    public static bool Get(ushort netId, out NetworkedItem obj)
    {
        bool b = Get(netId, out IdMonoBehaviour<ushort, NetworkedItem> rawObj);
        obj = (NetworkedItem)rawObj;
        return b;
    }

    public static bool TryGet(ushort netId, out NetworkedItem obj)
    {
        bool b = TryGet(netId, out IdMonoBehaviour<ushort, NetworkedItem> rawObj);
        obj = (NetworkedItem)rawObj;
        return b && obj != null;
    }

    public static bool GetItem(ushort netId, out ItemBase obj)
    {
        bool b = Get(netId, out NetworkedItem networkedItem);
        obj = b ? networkedItem.Item : null;
        return b;
    }

    public static bool TryGetNetworkedItem(ItemBase item, out NetworkedItem networkedItem)
    {
        networkedItem = null;
        return item != null && itemBaseToNetworkedItem.TryGetValue(item, out networkedItem);
    }

    public static bool TryGetNetId(ItemBase item, out ushort netID)
    {
        if (item != null && itemBaseToNetworkedItem.TryGetValue(item, out var networkedItem))
        {
            netID = networkedItem.NetId;
            return true;
        }

        netID = 0;
        return false;
    }

    /// <summary>
    /// While greater than zero, local game events caused by applying remote state (placing a gadget, wiring it, ...)
    /// must not be reported back as local changes, or two machines would echo the same change forever.
    /// </summary>
    public static int ApplyingRemoteState { get; private set; }

    /// <summary>Runs an action on behalf of another machine, so the game events it causes are not reported back.</summary>
    public static void RunAsRemote(Action action)
    {
        ApplyingRemoteState++;
        try
        {
            action();
        }
        finally
        {
            ApplyingRemoteState--;
        }
    }

    public static bool IsWorldState(ItemState state)
    {
        return state is ItemState.Dropped or ItemState.Thrown or ItemState.Attached or ItemState.Installed;
    }

    public static bool IsHeldState(ItemState state)
    {
        return state is ItemState.InHand or ItemState.InInventory;
    }
    #endregion

    public ItemBase Item { get; private set; }
    private GrabHandlerItem grabHandler;
    private SnappableItem snappableItem;
    private GadgetItem gadgetItem;
    private ItemSaveData itemSaveData;
    private Component trackedItem;
    private readonly List<ITrackedValue> trackedValues = [];
    public bool UsefulItem { get; private set; } = false;
    public Type TrackedItemType { get; private set; }
    public uint LastDirtyTick { get; private set; }
    private bool initialised;
    private bool registrationComplete = false;
    private readonly Queue<ItemUpdateData> pendingSnapshots = new();

    //Track dirty states
    private bool createdDirty = true;   //if set, we created this item dirty and have not sent an update
    private ItemState lastState;
    private bool stateDirty;
    private bool saveStateDirty;
    private bool wasThrown;

    private Vector3 thrownPosition;
    private Quaternion thrownRotation;
    private Vector3 throwDirection;

    /// <summary>The last state this item was put in, either locally or by a received snapshot.</summary>
    public ItemState LastState => lastState;

    /// <summary>Host only: the player currently holding this item, or 0 if nobody (or the host itself) holds it.</summary>
    public byte RemoteHolder { get; private set; }

    /// <summary>True when the local player currently has (or last had) this item in hand or in their inventory.</summary>
    public bool PossessedLocally { get; private set; }

    /// <summary>Set before destroying or caching an item on instruction of the host, so the destruction is not reported back.</summary>
    public bool SuppressDestroySync { get; set; }

    public GadgetItem GadgetItem => gadgetItem;

    /// <summary>Client only: the item is hidden in the item cache, waiting to be re-used for an item the host creates.</summary>
    public bool IsCached { get; private set; }

    /// <summary>Client only: the item is being put in the item cache. It has no network identity until re-used.</summary>
    public void OnCached()
    {
        IsCached = true;
        SuppressDestroySync = true;
        PossessedLocally = false;
        RemoteHolder = 0;
        createdDirty = false;
        stateDirty = false;
        saveStateDirty = false;
        wasThrown = false;
        pendingSnapshots.Clear();
        MarkValuesClean();
    }

    /// <summary>Client only: the item is taken from the cache to represent an item of the host.</summary>
    public void OnTakenFromCache()
    {
        IsCached = false;
        SuppressDestroySync = false;
    }

    protected override bool IsIdServerAuthoritative => true;

    protected override void Awake()
    {
        base.Awake();
        NetworkedItemManager.Instance.CheckInstance(); //Ensure the NetworkedItemManager is initialised

        Register();
    }

    protected void Start()
    {
        if (!initialised)
            Register();

        // Items with tracked values complete registration from their patch (FinaliseTrackedValues).
        // Which Start() runs first is not defined, so give those patches a frame before treating
        // this as an item without tracked values; any snapshots received in the meantime are then applied.
        if (!registrationComplete)
            StartCoroutine(FinaliseNextFrame());
    }

    private IEnumerator FinaliseNextFrame()
    {
        yield return null;
        if (!registrationComplete)
            FinaliseTrackedValues();
    }

    public T GetTrackedItem<T>() where T : Component
    {
        return UsefulItem ? trackedItem as T : null;
    }

    public void Initialize<T>(T item, ushort netId = 0, bool createDirty = true) where T : Component
    {
        if (netId != 0)
            NetId = netId;

        trackedItem = item;
        TrackedItemType = typeof(T);
        UsefulItem = true;

        createdDirty = createDirty;

        if (Item == null)
            Register();
    }

    private bool Register()
    {
        if (initialised)
            return false;

        try
        {
            if (!TryGetComponent(out ItemBase itemBase))
            {
                Multiplayer.LogError($"NetworkedItem.Register() Unable to find ItemBase for {name}");
                return false;
            }

            Item = itemBase;
            itemBaseToNetworkedItem[Item] = this;

            Item.Grabbed += OnGrabbed;
            Item.Ungrabbed += OnUngrabbed;

            //Find special interaction components
            TryGetComponent(out grabHandler);
            TryGetComponent(out snappableItem);
            TryGetComponent(out gadgetItem);
            TryGetComponent(out itemSaveData);

            lastState = GetItemState();
            stateDirty = false;

            initialised = true;
            return true;
        }
        catch (Exception ex)
        {
            Multiplayer.LogError($"NetworkedItem.Register() Unable to find ItemBase for {name}\r\n{ex.Message}");
            return false;
        }
    }

    private void OnUngrabbed(ControlImplBase obj)
    {
        stateDirty = true;
    }

    private void OnGrabbed(ControlImplBase obj)
    {
        stateDirty = true;
        PossessedLocally = true;
    }

    public void OnThrow(Vector3 direction)
    {
        //block a received throw from being re-sent
        if (wasThrown)
        {
            wasThrown = false;
            return;
        }

        throwDirection = direction;
        thrownPosition = Item.transform.position - WorldMover.currentMove;
        thrownRotation = Item.transform.rotation;

        wasThrown = true;
        stateDirty = true;
    }

    /// <summary>Flags a local change of the item's state that game events do not report (e.g. a gadget being placed or removed).</summary>
    public void MarkStateDirty(bool includeSaveState = false)
    {
        if (ApplyingRemoteState > 0)
            return;

        stateDirty = true;
        if (includeSaveState)
            saveStateDirty = true;
    }

    /// <summary>Flags that the item's save data (e.g. a gadget's wiring) changed and must be re-sent.</summary>
    public void MarkSaveStateDirty()
    {
        if (ApplyingRemoteState > 0)
            return;

        saveStateDirty = true;
    }

    #region Item Value Tracking
    public void RegisterTrackedValue<T>(string key, Func<T> valueGetter, Action<T> valueSetter, Func<T, T, bool> thresholdComparer = null, bool serverAuthoritative = false)
    {
        if (!TrackedValue<T>.SupportedTypes.Contains(typeof(T)))
        {
            Multiplayer.LogError($"NetworkedItem.RegisterTrackedValue(\"{key}\") on {name}: type {typeof(T)} cannot be serialized and will not be tracked");
            return;
        }

        trackedValues.Add(new TrackedValue<T>(key, valueGetter, valueSetter, thresholdComparer, serverAuthoritative));
    }

    public void FinaliseTrackedValues()
    {
        if (!registrationComplete && gadgetItem != null)
            GadgetSettings.Register(this, gadgetItem.Gadget);

        registrationComplete = true;

        while (pendingSnapshots.Count > 0)
        {
            Multiplayer.LogDebug(() => $"NetworkedItem.FinaliseTrackedValues() itemNetId: {NetId}, item name: {name}. Dequeuing");
            ApplySnapshot(pendingSnapshots.Dequeue(), false);
        }
    }

    private bool CanSendValue(ITrackedValue tv)
    {
        //clients should only send values that are not server authoritative
        return NetworkLifecycle.Instance.IsHost() || !tv.ServerAuthoritative;
    }

    private bool HasDirtyValues()
    {
        for (int i = 0; i < trackedValues.Count; i++)
        {
            var tv = trackedValues[i];
            if (tv.IsDirty && CanSendValue(tv))
                return true;
        }
        return false;
    }

    private Dictionary<string, object> GetDirtyStateData()
    {
        var dirtyData = new Dictionary<string, object>();
        foreach (var trackedValue in trackedValues)
        {
            if (trackedValue.IsDirty && CanSendValue(trackedValue))
                dirtyData[trackedValue.Key] = trackedValue.GetValueAsObject();
        }
        return dirtyData;
    }

    private Dictionary<string, object> GetAllStateData()
    {
        var data = new Dictionary<string, object>();
        foreach (var trackedValue in trackedValues)
        {
            if (CanSendValue(trackedValue))
                data[trackedValue.Key] = trackedValue.GetValueAsObject();
        }
        return data;
    }

    private void MarkValuesClean()
    {
        foreach (var trackedValue in trackedValues)
            trackedValue.MarkClean();
    }

    #endregion

    #region Snapshots

    /// <summary>
    /// Builds an update for anything that changed locally since the last call, or null if nothing changed.
    /// </summary>
    public ItemUpdateData GetSnapshot()
    {
        if (Item == null && !Register())
            return null;

        bool hasDirtyVals = HasDirtyValues();

        if (!stateDirty && !hasDirtyVals && !saveStateDirty)
            return null;

        ItemState currentState = GetItemState();
        ItemUpdateData.ItemUpdateType updateType = ItemUpdateData.ItemUpdateType.None;

        if (createdDirty)
        {
            updateType = ItemUpdateData.ItemUpdateType.Create;
        }
        else
        {
            // A world state is re-sent even if unchanged, so a quick grab-and-drop still updates the position
            if (stateDirty && (lastState != currentState || IsWorldState(currentState)))
                updateType |= ItemUpdateData.ItemUpdateType.ItemState;

            if (hasDirtyVals)
            {
                Multiplayer.LogDebug(GetDirtyValuesDebugString);
                updateType |= ItemUpdateData.ItemUpdateType.ObjectState;
            }

            // Moving into (or changing) an installed gadget carries the gadget's data
            if (saveStateDirty || (currentState == ItemState.Installed && lastState != ItemState.Installed))
                updateType |= ItemUpdateData.ItemUpdateType.SaveState;
        }

        createdDirty = false;
        stateDirty = false;
        saveStateDirty = false;

        //no changes this snapshot
        if (updateType == ItemUpdateData.ItemUpdateType.None)
        {
            wasThrown = false;
            return null;
        }

        lastState = currentState;
        if (IsHeldState(currentState))
            PossessedLocally = true;
        else if (IsWorldState(currentState))
            PossessedLocally = false;

        LastDirtyTick = NetworkLifecycle.Instance.Tick;
        ItemUpdateData snapshot = CreateUpdateData(updateType);

        wasThrown = false;

        MarkValuesClean();

        return snapshot;
    }

    /// <summary>
    /// Client only: builds the Create used to register an item that exists only on this client (e.g. one loaded
    /// from the player's own inventory) with the host, once it enters the world. Returns null if no registration is needed yet.
    /// </summary>
    public ItemUpdateData GetRegistrationSnapshot(ushort temporaryId)
    {
        if (Item == null && !Register())
            return null;

        if (!stateDirty && !saveStateDirty)
            return null;

        ItemState currentState = GetItemState();
        if (!IsWorldState(currentState))
        {
            // Still in the player's possession; nothing for the host to know yet
            stateDirty = false;
            saveStateDirty = false;
            lastState = currentState;
            return null;
        }

        lastState = currentState;
        ItemUpdateData snapshot = CreateUpdateData(ItemUpdateData.ItemUpdateType.Create);
        if (snapshot == null)
            return null;

        snapshot.ItemNetId = temporaryId;

        createdDirty = false;
        stateDirty = false;
        saveStateDirty = false;
        wasThrown = false;
        PossessedLocally = false;
        MarkValuesClean();

        return snapshot;
    }

    /// <summary>Client only: the host accepted this item's registration and assigned it a network id.</summary>
    public void OnRegistered(ushort netId)
    {
        NetId = netId;
        createdDirty = false;
        LastDirtyTick = NetworkLifecycle.Instance.Tick;
    }

    public void ReceiveSnapshot(ItemUpdateData snapshot, bool fromClient)
    {
        if (snapshot == null || snapshot.UpdateType == ItemUpdateData.ItemUpdateType.None)
            return;

        if (!registrationComplete)
        {
            Multiplayer.LogDebug(() => $"NetworkedItem.ReceiveSnapshot() netId: {snapshot?.ItemNetId}, ItemUpdateType: {snapshot?.UpdateType}. Queuing");
            pendingSnapshots.Enqueue(snapshot);
            return;
        }

        ApplySnapshot(snapshot, fromClient);
    }

    private void ApplySnapshot(ItemUpdateData snapshot, bool fromClient)
    {
        ApplyingRemoteState++;
        try
        {
            bool stateUpdate = snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.ItemState)
                            || snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.Create);

            if (stateUpdate)
            {
                Multiplayer.LogDebug(() => $"NetworkedItem.ApplySnapshot() netId: {snapshot.ItemNetId}, ItemUpdateType: {snapshot.UpdateType}, ItemState: {snapshot.ItemState}, Active state: {gameObject.activeInHierarchy}");

                // Leaving an installed state: take the gadget off its customisation first
                if (snapshot.ItemState != ItemState.Installed)
                    UninstallGadget();

                switch (snapshot.ItemState)
                {
                    case ItemState.Dropped:
                    case ItemState.Thrown:
                        HandleDroppedOrThrownState(snapshot);
                        break;

                    case ItemState.InHand:
                    case ItemState.InInventory:
                        HandleInventoryOrHandState(snapshot);
                        break;

                    case ItemState.Attached:
                        HandleAttachedState(snapshot);
                        break;

                    case ItemState.Installed:
                        HandleInstalledState(snapshot);
                        break;

                    default:
                        throw new Exception($"NetworkedItem.ApplySnapshot() Item state not implemented: {snapshot.ItemState}");
                }

                lastState = snapshot.ItemState;
                PossessedLocally = false;
            }

            if (snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.SaveState) && snapshot.SaveData != null)
                ApplySaveData(snapshot.SaveData, fromClient);

            if ((snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.Create) || snapshot.UpdateType.HasFlag(ItemUpdateData.ItemUpdateType.ObjectState))
                && trackedValues.Count > 0 && snapshot.States != null)
            {
                ApplyTrackedValues(snapshot.States, fromClient);
            }
        }
        finally
        {
            ApplyingRemoteState--;
        }

        //mark values as clean
        createdDirty = false;
        stateDirty = false;
        saveStateDirty = false;

        MarkValuesClean();
    }

    /// <summary>
    /// Host only: a client changed this item. Flags it so that every other player who knows the item is sent the new state.
    /// </summary>
    public void MarkRemotelyChanged()
    {
        LastDirtyTick = NetworkLifecycle.Instance.Tick;
    }

    public ItemUpdateData CreateUpdateData(ItemUpdateData.ItemUpdateType updateType)
    {
        if (transform == null || Item == null || Item?.InventorySpecs == null || Item?.InventorySpecs?.ItemPrefabName == null)
        {
            Multiplayer.LogDebug(() => $"NetworkedItem.CreateUpdateData({updateType}) NetId: {NetId}, name: {name}. Transform is null: {transform == null}, Item is null: {Item == null}, Inventory Specs: {Item?.InventorySpecs == null}, ItemPrefabName is null: {Item?.InventorySpecs?.ItemPrefabName == null}");
            return null;
        }

        var updateData = new ItemUpdateData
        {
            UpdateType = updateType,
            ItemNetId = NetId,
            PrefabName = Item.InventorySpecs.ItemPrefabName,
            ItemState = lastState,
            ThrowDirection = throwDirection,
            AttachedFront = true,
        };

        if (updateType.HasFlag(ItemUpdateData.ItemUpdateType.Destroy))
            return updateData;

        // Position / attachment
        switch (lastState)
        {
            case ItemState.Thrown:
                updateData.ItemPosition = wasThrown ? thrownPosition : transform.position - WorldMover.currentMove;
                updateData.ItemRotation = wasThrown ? thrownRotation : transform.rotation;
                break;

            case ItemState.Dropped:
                // Items resting in a car are sent relative to the car, which may be moving
                TrainCar car = TrainCar.Resolve(gameObject);
                ushort carNetId = car != null ? car.GetNetId() : (ushort)0;
                if (carNetId != 0)
                {
                    updateData.CarNetId = carNetId;
                    updateData.ItemPosition = car.transform.InverseTransformPoint(transform.position);
                    updateData.ItemRotation = Quaternion.Inverse(car.transform.rotation) * transform.rotation;
                }
                else
                {
                    updateData.ItemPosition = transform.position - WorldMover.currentMove;
                    updateData.ItemRotation = transform.rotation;
                }
                break;

            case ItemState.Attached:
                updateData.ItemPosition = transform.position - WorldMover.currentMove;
                updateData.ItemRotation = transform.rotation;
                if (snappableItem?.SnappedTo is ItemSnapPointCoupler itemSnapPointCoupler)
                {
                    updateData.CarNetId = itemSnapPointCoupler.Car.GetNetId();
                    updateData.AttachedFront = itemSnapPointCoupler.IsFront;
                }
                break;

            case ItemState.Installed:
                FillInstalledData(updateData);
                break;

            case ItemState.InHand:
            case ItemState.InInventory:
                updateData.ItemPosition = transform.position - WorldMover.currentMove;
                updateData.ItemRotation = transform.rotation;
                updateData.Player = NetworkLifecycle.Instance.IsHost() ? RemoteHolder : NetworkLifecycle.Instance.Client.PlayerId;
                break;
        }

        // Tracked values
        if (updateType.HasFlag(ItemUpdateData.ItemUpdateType.Create) || updateType.HasFlag(ItemUpdateData.ItemUpdateType.FullSync))
            updateData.States = GetAllStateData();
        else if (updateType.HasFlag(ItemUpdateData.ItemUpdateType.ObjectState))
            updateData.States = GetDirtyStateData();

        // Item save data (battery, banknote amount, gadget wiring, ...)
        if (updateType.HasFlag(ItemUpdateData.ItemUpdateType.Create) || updateType.HasFlag(ItemUpdateData.ItemUpdateType.SaveState)
            || (updateType.HasFlag(ItemUpdateData.ItemUpdateType.ItemState) && lastState == ItemState.Installed))
        {
            updateData.SaveData = GetSaveDataJson();
            if (updateData.SaveData != null)
                updateData.UpdateType |= ItemUpdateData.ItemUpdateType.SaveState;
            else
                updateData.UpdateType &= ~ItemUpdateData.ItemUpdateType.SaveState;
        }

        return updateData;
    }

    private void FillInstalledData(ItemUpdateData updateData)
    {
        GadgetBase gadget = gadgetItem?.Gadget;
        if (gadget == null || gadget.Custom == null)
            return;

        if (gadget.Custom is TrainCarCustomization carCustomization)
        {
            updateData.InstalledTarget = ItemUpdateData.InstalledTargetType.TrainCar;
            updateData.CarNetId = carCustomization.TrainCar.GetNetId();
        }
        else
        {
            updateData.InstalledTarget = ItemUpdateData.InstalledTargetType.CustomizationKey;
            updateData.CustomizationKey = gadget.Custom.GetIdentificationKey();
        }

        updateData.ItemPosition = gadget.transform.localPosition;
        updateData.ItemRotation = gadget.transform.localRotation;
    }

    public ItemState GetItemState()
    {
        if (gadgetItem != null && gadgetItem.Gadget != null && gadgetItem.Gadget.IsLinked)
            return ItemState.Installed;

        if (Item.transform.parent == WorldMover.OriginShiftParent && !wasThrown)
            return ItemState.Dropped;

        if (wasThrown)
            return ItemState.Thrown;

        if (Item.IsGrabbed())
            return ItemState.InHand;

        if (Inventory.Instance.Contains(gameObject, false))
            return ItemState.InInventory;

        if (snappableItem != null && snappableItem.IsSnapped)
            return ItemState.Attached;

        return ItemState.Dropped;
    }

    #endregion

    #region Save Data

    /// <summary>Serializes the item's own save data (the same data the game writes to a save file).</summary>
    public string GetSaveDataJson()
    {
        if (itemSaveData == null)
            return null;

        try
        {
            JObject data = itemSaveData.SaveItemData();
            if (data == null || !data.HasValues)
                return null;

            return data.ToString(Formatting.None);
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"NetworkedItem.GetSaveDataJson() {name}, netId {NetId}: {ex.Message}");
            return null;
        }
    }

    public void ApplySaveData(string json, bool fromClient)
    {
        if (string.IsNullOrEmpty(json))
            return;

        ApplyingRemoteState++;
        try
        {
            JObject data = JObject.Parse(json);

            if (gadgetItem != null)
            {
                ApplyGadgetData(data, fromClient);
                return;
            }

            if (itemSaveData != null)
            {
                itemSaveData.LoadItemData(data);
                itemSaveData.PostLoadItemData();
            }
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"NetworkedItem.ApplySaveData() {name}, netId {NetId}: {ex.Message}");
        }
        finally
        {
            ApplyingRemoteState--;
        }
    }

    private void ApplyGadgetData(JObject itemData, bool fromClient)
    {
        GadgetBase gadget = gadgetItem.Gadget;
        JObject gadgetData = itemData.GetJObject("gadgetData");

        if (gadget == null || gadgetData == null || !gadget.IsLinked)
            return;

        // Gadget UIDs (used for wiring and mounts) are issued by the host. A client's local UID is
        // discarded so the host's stays, and the host's is echoed back to that client.
        if (fromClient)
            gadgetData.Remove(TrainCarCustomization.TrainCarCustomizerBase.KEY_UID);

        // Wiring is re-applied from the received links
        if (gadgetData.ContainsKey(GadgetBase.KEY_LINKS) && gadget.HasAnyWirePorts)
            gadget.wiring.UnwireAll();

        // Mounts are synced by the mounted gadget (see GadgetSettings). The save data is only used for a gadget that
        // arrived before its mount, and never from a client, whose UIDs may not match the host's yet.
        Mount mount = gadget.GetComponentInChildren<Mount>(true);
        if (mount != null && (fromClient || mount.IsInUse || IsAlreadyMounted(gadget.Custom, gadgetData)))
            gadgetData.Remove(Mount.KEY_MOUNTED_GADGET_UID);

        gadget.SaveDataLoaded(gadgetData);
        gadget.AfterSaveDataLoaded(gadgetData);
    }

    private static bool IsAlreadyMounted(Customization customization, JObject mountData)
    {
        int uid = mountData.GetInt(Mount.KEY_MOUNTED_GADGET_UID) ?? 0;
        return uid != 0 && customization.TryGetCustomizerByUID(uid, out TrainCarCustomization.TrainCarCustomizerBase customizer)
            && customizer is GadgetBase mounted && mounted.MountedOn != null;
    }

    #endregion

    private void ApplyTrackedValues(Dictionary<string, object> newValues, bool fromClient)
    {
        if (newValues == null || newValues.Count == 0)
            return;

        foreach (var newValue in newValues)
        {
            var trackedValue = trackedValues.Find(tv => tv.Key == newValue.Key);
            if (trackedValue == null)
            {
                Multiplayer.LogWarning($"Tracked value not found: {newValue.Key}\r\n {string.Join(", ", trackedValues.Select(val => val.Key))}");
                continue;
            }

            if (fromClient && trackedValue.ServerAuthoritative)
            {
                Multiplayer.LogWarning($"NetworkedItem.ApplyTrackedValues() itemNetId: {NetId}, item name: {name}. Skipped server-authoritative value update from client: {newValue.Key}");
                continue;
            }

            try
            {
                trackedValue.SetValueFromObject(newValue.Value);
            }
            catch (Exception ex)
            {
                Multiplayer.LogError($"NetworkedItem.ApplyTrackedValues() itemNetId: {NetId}, item name: {name}. Error updating tracked value {newValue.Key}: {ex.Message}");
            }
        }
    }

    #region Item State Update Handlers

    private void SetRemoteHolder(byte playerId)
    {
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        var server = NetworkLifecycle.Instance.Server;

        if (RemoteHolder != 0 && RemoteHolder != playerId && server.TryGetServerPlayer(RemoteHolder, out ServerPlayer previous))
            previous.RemoveOwnedItem(NetId);

        RemoteHolder = playerId;

        if (playerId != 0 && server.TryGetServerPlayer(playerId, out ServerPlayer holder) && !holder.OwnsItem(NetId))
            holder.AddOwnedItem(NetId);
    }

    private void ReturnToWorldStorage()
    {
        // Back in the shared world: the host saves it as a world item again
        if (NetworkLifecycle.Instance.IsHost() && Item.InventorySpecs != null && Item.InventorySpecs.BelongsToPlayer
            && !StorageController.Instance.StorageWorld.ContainsItem(Item))
        {
            StorageController.Instance.AddItemToWorldStorage(Item);
        }
    }

    private void HandleDroppedOrThrownState(ItemUpdateData snapshot)
    {
        //resolve attachment
        if (Item.IsSnapped)
            Item.SnappableItem.SnappedTo.UnsnapItem(false);

        SetRemoteHolder(0);

        //activate and relocate item
        gameObject.SetActive(true);

        if (snapshot.CarNetId != 0 && NetworkedTrainCar.TryGet(snapshot.CarNetId, out TrainCar car))
        {
            transform.position = car.transform.TransformPoint(snapshot.ItemPosition);
            transform.rotation = car.transform.rotation * snapshot.ItemRotation;
        }
        else
        {
            transform.position = snapshot.ItemPosition + WorldMover.currentMove;
            transform.rotation = snapshot.ItemRotation;
        }

        if (Item.ItemRigidbody != null && !Item.ItemRigidbody.isKinematic)
        {
            Item.ItemRigidbody.velocity = Vector3.zero;
            Item.ItemRigidbody.angularVelocity = Vector3.zero;
        }

        ReturnToWorldStorage();

        //handle throwing of the item
        if (snapshot.ItemState == ItemState.Thrown)
        {
            Multiplayer.LogDebug(() => $"NetworkedItem.HandleDroppedOrThrownState() ItemNetId: {snapshot?.ItemNetId} Thrown. Position: {transform.position}, Direction: {snapshot?.ThrowDirection}");

            wasThrown = true;
            grabHandler?.Throw(snapshot.ThrowDirection);
            wasThrown = false;
        }
    }

    private void HandleAttachedState(ItemUpdateData snapshot)
    {
        SetRemoteHolder(0);

        //handle attaching the item
        gameObject.SetActive(true);
        Multiplayer.LogDebug(() => $"NetworkedItem.HandleAttachedState() ItemNetId: {snapshot?.ItemNetId} attempting attachment to car {snapshot.CarNetId}, at the front {snapshot.AttachedFront}");

        if (!NetworkedTrainCar.TryGet(snapshot.CarNetId, out TrainCar trainCar))
        {
            Multiplayer.LogWarning($"NetworkedItem.HandleAttachedState() CarNetId: {snapshot?.CarNetId} not found for ItemNetId: {snapshot?.ItemNetId}");
            return;
        }

        //Try to find the coupler snap point for the car and correct end to snap to
        var snapPoint = trainCar?.physicsLod?.GetCouplerSnapPoints()
            .FirstOrDefault(sp => sp.IsFront == snapshot.AttachedFront);

        if (snapPoint == null)
        {
            Multiplayer.LogWarning($"NetworkedItem.HandleAttachedState() ItemNetId: {snapshot?.ItemNetId}. No valid snap point found for car {snapshot.CarNetId}");
            return;
        }

        ReturnToWorldStorage();

        //Attempt attachment to car
        Item.ItemRigidbody.isKinematic = false;
        if (!snapPoint.SnapItem(Item, false))
            Multiplayer.LogWarning($"NetworkedItem.HandleAttachedState() Attachment failed for item {snapshot?.ItemNetId} to car {snapshot.CarNetId}");
    }

    private void HandleInventoryOrHandState(ItemUpdateData snapshot)
    {
        if (Item.IsSnapped)
            Item.SnappableItem.SnappedTo.UnsnapItem(false);

        if (NetworkLifecycle.Instance.IsHost())
        {
            SetRemoteHolder(snapshot.Player);

            // The item is in a player's possession: it is saved with that player's inventory, not as a world item
            if (StorageController.Instance.GetBelongingStorage(Item.gameObject) != null)
                StorageController.Instance.RemoveItemFromStorageItemList(Item);
        }

        //todo add to player model's hand
        gameObject.SetActive(false);
    }

    private void HandleInstalledState(ItemUpdateData snapshot)
    {
        SetRemoteHolder(0);

        if (gadgetItem == null || gadgetItem.Gadget == null)
        {
            Multiplayer.LogWarning($"NetworkedItem.HandleInstalledState() ItemNetId: {snapshot.ItemNetId} ({name}) is not a gadget");
            return;
        }

        Customization target = ResolveCustomization(snapshot);
        if (target == null)
        {
            Multiplayer.LogWarning($"NetworkedItem.HandleInstalledState() ItemNetId: {snapshot.ItemNetId} ({name}) target not found (car {snapshot.CarNetId}, key '{snapshot.CustomizationKey}'); retrying");
            NetworkedItemManager.Instance.RetryInstallLater(this, snapshot);
            return;
        }

        NetworkedItemManager.Instance.InstallSucceeded(this);

        GadgetBase gadget = gadgetItem.Gadget;

        // GadgetItem.Start may not have run yet for a freshly spawned item
        if (gadgetItem.Item == null)
            gadgetItem.Item = Item;

        if (gadget.IsLinked && gadget.Custom != target)
            gadget.ForceRemove(false);

        if (!gadget.IsLinked)
        {
            if (Item.IsGrabbed())
                Item.ForceEndInteraction();

            GadgetItem.Place(target, snapshot.ItemPosition, snapshot.ItemRotation, gadgetItem);
            gadget.PlayPlaceSound();
        }
        else
        {
            gadget.transform.localPosition = snapshot.ItemPosition;
            gadget.transform.localRotation = snapshot.ItemRotation;
        }
    }

    /// <summary>Removes this item's gadget from its customisation, if it is installed.</summary>
    private void UninstallGadget()
    {
        GadgetBase gadget = gadgetItem?.Gadget;
        if (gadget == null || !gadget.IsLinked)
            return;

        gadget.PlayRemoveSound();
        gadget.ForceRemove(false);
    }

    private static Customization ResolveCustomization(ItemUpdateData snapshot)
    {
        if (snapshot.InstalledTarget == ItemUpdateData.InstalledTargetType.TrainCar)
        {
            if (NetworkedTrainCar.TryGet(snapshot.CarNetId, out TrainCar car) && car != null)
                return car.Customization;

            return null;
        }

        return Customization.GetFromIdentificationKey(snapshot.CustomizationKey);
    }
    #endregion

    protected override void OnDestroy()
    {
        if (UnloadWatcher.isQuitting)
            return;

        if (UnloadWatcher.isUnloading)
        {
            itemBaseToNetworkedItem.Clear();
            base.OnDestroy();
            return;
        }

        if (NetId != 0 && NetworkLifecycle.Instance.IsHost())
        {
            var updateData = CreateUpdateData(ItemUpdateData.ItemUpdateType.Destroy);
            if (updateData != null)
                NetworkedItemManager.Instance.AddDirtyItemSnapshot(this, updateData);

            SetRemoteHolder(0);
        }
        else if (NetId != 0 && !SuppressDestroySync && PossessedLocally && !NetworkLifecycle.Instance.IsHost())
        {
            // Used up while in this player's possession (e.g. duct tape): tell the host
            NetworkedItemManager.Instance.Client_ItemDestroyed(NetId);
        }

        if (Item != null)
        {
            Item.Grabbed -= OnGrabbed;
            Item.Ungrabbed -= OnUngrabbed;
            itemBaseToNetworkedItem.Remove(Item);
        }
        else
        {
            Multiplayer.LogWarning($"NetworkedItem.OnDestroy({name}, {NetId}) Item is null!");
        }

        base.OnDestroy();
    }

    public string GetDirtyValuesDebugString()
    {
        var dirtyValues = trackedValues.Where(tv => tv.IsDirty).ToList();
        if (dirtyValues.Count == 0)
            return "No dirty values";

        StringBuilder sb = new();
        sb.AppendLine($"Dirty values for NetworkedItem: {name}, NetId: {NetId}:");
        foreach (var value in dirtyValues)
            sb.AppendLine(value.GetDebugString());

        return sb.ToString();
    }
}
