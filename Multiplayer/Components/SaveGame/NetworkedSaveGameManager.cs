using DV.InventorySystem;
using DV.JObjectExtstensions;
using DV.ThingTypes;
using DV.Utils;
using JetBrains.Annotations;
using Multiplayer.Components.Networking;
using Multiplayer.Networking.Data;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using Multiplayer.Networking.Data.Items;

namespace Multiplayer.Components.SaveGame;

public class NetworkedSaveGameManager : SingletonBehaviour<NetworkedSaveGameManager>
{
    private const string ROOT_KEY = "Multiplayer";
    private const string PLAYERS_KEY = "Players";
    private const string INVENTORY_KEY = "Inventory";

    // Latest inventory reported by each connected player, written to the save with the rest of their data
    private readonly Dictionary<Guid, List<StorageItemData>> playerInventories = [];

    protected override void Awake()
    {
        base.Awake();
        if (!NetworkLifecycle.Instance.IsHost())
            return;
        Inventory.Instance.MoneyChanged += Server_OnMoneyChanged;
        LicenseManager.Instance.LicenseAcquired += Server_OnLicenseAcquired;
        LicenseManager.Instance.JobLicenseAcquired += Server_OnJobLicenseAcquired;
        LicenseManager.Instance.GarageUnlocked += Server_OnGarageUnlocked;
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        if (UnloadWatcher.isUnloading)
            return;
        if (!NetworkLifecycle.Instance.IsHost())
            return;
        Inventory.Instance.MoneyChanged -= Server_OnMoneyChanged;
        LicenseManager.Instance.LicenseAcquired -= Server_OnLicenseAcquired;
        LicenseManager.Instance.JobLicenseAcquired -= Server_OnJobLicenseAcquired;
        LicenseManager.Instance.GarageUnlocked -= Server_OnGarageUnlocked;
    }

    #region Server

    private static void Server_OnMoneyChanged(double oldAmount, double newAmount)
    {
        NetworkLifecycle.Instance.Server.SendMoney((float)newAmount);
    }

    private static void Server_OnLicenseAcquired(GeneralLicenseType_v2 license)
    {
        NetworkLifecycle.Instance.Server.SendLicense(license.id, false);
    }

    private static void Server_OnJobLicenseAcquired(JobLicenseType_v2 license)
    {
        NetworkLifecycle.Instance.Server.SendLicense(license.id, true);
    }

    private static void Server_OnGarageUnlocked(GarageType_v2 garage)
    {
        NetworkLifecycle.Instance.Server.SendGarage(garage.id);
    }

    public void Server_UpdateInternalData(SaveGameData data)
    {
        JObject root = data.GetJObject(ROOT_KEY) ?? [];
        JObject players = root.GetJObject(PLAYERS_KEY) ?? [];

        foreach (ServerPlayer player in NetworkLifecycle.Instance.Server.ServerPlayers)
        {
            if (player.Peer == NetworkLifecycle.Instance.Server.SelfPeer || player.LoadingState != PlayerLoadingState.Complete)
                continue;

            JObject previousData = players.GetJObject(player.Guid.ToString());

            JObject playerData = [];
            playerData.SetVector3(SaveGameKeys.Player_position, player.AbsoluteWorldPosition);
            playerData.SetFloat(SaveGameKeys.Player_rotation, player.WorldRotationY);

            // Same format as the game's own inventory save (StorageSerializer.SaveStorage)
            if (playerInventories.TryGetValue(player.Guid, out var inventory))
                playerData.SetObjectViaJSON(INVENTORY_KEY, inventory);
            else if (previousData?[INVENTORY_KEY] != null)
                playerData[INVENTORY_KEY] = previousData[INVENTORY_KEY];

            players.SetJObject(player.Guid.ToString(), playerData);
        }

        root.SetJObject(PLAYERS_KEY, players);
        data.SetJObject(ROOT_KEY, root);
    }

    public JObject Server_GetPlayerData(SaveGameData data, Guid guid)
    {
        return data?.GetJObject(ROOT_KEY)?.GetJObject(PLAYERS_KEY)?.GetJObject(guid.ToString());
    }

    public void Server_SetPlayerInventory(Guid guid, List<StorageItemData> items)
    {
        playerInventories[guid] = items ?? [];
    }

    /// <summary>
    /// The items a player should load with: their latest reported inventory, otherwise the one in the save,
    /// otherwise (a new player) the default kit.
    /// </summary>
    public PlayerItemSaveData[] Server_GetPlayerInventory(JObject playerData, Guid guid)
    {
        if (playerInventories.TryGetValue(guid, out var cached))
            return PlayerInventorySerializer.ToNetwork(cached);

        try
        {
            List<StorageItemData> saved = playerData?[INVENTORY_KEY] != null ? playerData.GetObjectViaJSON<List<StorageItemData>>(INVENTORY_KEY) : null;
            if (saved != null)
                return PlayerInventorySerializer.ToNetwork(saved);
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"Failed to load the saved inventory of player {guid}: {ex.Message}");
        }

        return PlayerInventorySerializer.GetDefaultKit();
    }

    #endregion

    [UsedImplicitly]
    public new static string AllowAutoCreate()
    {
        return $"[{nameof(NetworkedSaveGameManager)}]";
    }
}
