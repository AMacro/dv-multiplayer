using DV.CashRegister;
using DV.Shops;
using DV.Utils;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Networking.Data;
using Multiplayer.Networking.Packets.Clientbound.World;
using Multiplayer.Networking.Packets.Serverbound;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Multiplayer.Patches.World;

/// <summary>
/// Shops are run by the host: the basket (scanned items), the purchase and the stock all live there and are
/// mirrored to clients. Purchases themselves go through the networked cash register.
/// </summary>
public static class ShopSync
{
    private const float MAX_SCAN_DISTANCE = 50f;

    private static int[] pendingStock;

    private static GlobalShopController Controller => SingletonBehaviour<GlobalShopController>.Instance;

    public static bool TryGetShopIndex(Shop shop, out ushort index)
    {
        int i = shop != null && Controller != null ? Controller.globalShopList.IndexOf(shop) : -1;
        index = (ushort)Math.Max(i, 0);
        return i >= 0;
    }

    public static Shop GetShop(CashRegisterWithModules register)
    {
        return Controller?.globalShopList.FirstOrDefault(s => s != null && s.cashRegister == register);
    }

    #region Server

    public static ClientboundShopBasketPacket GetBasket(Shop shop)
    {
        if (!TryGetShopIndex(shop, out ushort index))
            return null;

        return new ClientboundShopBasketPacket
        {
            ShopIndex = index,
            UnitsToBuy = shop.scanItemResourceModules.Select(m => m != null ? m.Data.unitsToBuy : 0f).ToArray()
        };
    }

    public static ClientboundShopStockPacket GetStock()
    {
        if (Controller == null)
            return null;

        return new ClientboundShopStockPacket
        {
            PurchasedItems = Controller.shopItemsData.Select(d => d.purchasedItems).ToArray()
        };
    }

    public static void Server_BroadcastBasket(Shop shop)
    {
        var packet = GetBasket(shop);
        if (packet != null)
            NetworkLifecycle.Instance.Server.SendShopBasket(packet);
    }

    public static void Server_BroadcastStock()
    {
        var packet = GetStock();
        if (packet != null)
            NetworkLifecycle.Instance.Server.SendShopStock(packet);
    }

    public static void Server_ProcessScan(ServerPlayer player, ServerboundShopScanPacket packet)
    {
        if (Controller == null || packet.ShopIndex >= Controller.globalShopList.Count)
            return;

        Shop shop = Controller.globalShopList[packet.ShopIndex];
        if (shop == null || packet.ModuleIndex >= shop.scanItemResourceModules.Length)
            return;

        if ((player.WorldPosition - shop.transform.position).sqrMagnitude > MAX_SCAN_DISTANCE * MAX_SCAN_DISTANCE)
        {
            NetworkLifecycle.Instance.Server.LogDebug(() => $"{player.Username} tried to scan an item in shop {shop.name} from too far away");
            return;
        }

        var module = shop.scanItemResourceModules[packet.ModuleIndex];
        if (module == null || !module.AddItemsToBuy())
            Server_BroadcastBasket(shop); // rejected (e.g. sold out): make sure the client shows the real basket

        // A successful scan is broadcast by the AddItemsToBuy postfix
    }

    /// <summary>
    /// Used in place of the player-to-spawn offset in GlobalShopController.InstantiatePurchasedItems,
    /// so purchased items are spawned at the shop when any player is near it, not only the host.
    /// </summary>
    public static Vector3 NearestPlayerOffset(Vector3 hostPlayerPosition, Vector3 spawnPosition)
    {
        Vector3 offset = hostPlayerPosition - spawnPosition;

        if (!NetworkLifecycle.Instance.IsHost() || NetworkLifecycle.Instance.Server == null)
            return offset;

        foreach (ServerPlayer player in NetworkLifecycle.Instance.Server.ServerPlayers)
        {
            Vector3 playerOffset = player.WorldPosition - spawnPosition;
            if (playerOffset.sqrMagnitude < offset.sqrMagnitude)
                offset = playerOffset;
        }

        return offset;
    }

    #endregion

    #region Client

    public static void Client_ApplyBasket(ClientboundShopBasketPacket packet)
    {
        if (Controller == null || packet.UnitsToBuy == null || packet.ShopIndex >= Controller.globalShopList.Count)
            return;

        Shop shop = Controller.globalShopList[packet.ShopIndex];
        if (shop == null)
            return;

        int count = Math.Min(packet.UnitsToBuy.Length, shop.scanItemResourceModules.Length);
        for (int i = 0; i < count; i++)
            shop.scanItemResourceModules[i]?.SetUnitsToBuy(packet.UnitsToBuy[i]);

        shop.cashRegister?.OnUnitsToBuyChanged();
    }

    public static void Client_ApplyStock(ClientboundShopStockPacket packet)
    {
        if (packet.PurchasedItems == null)
            return;

        if (Controller == null)
        {
            // Applied once the shop controller exists
            pendingStock = packet.PurchasedItems;
            return;
        }

        ApplyStock(packet.PurchasedItems);
    }

    public static void Client_ApplyPendingStock()
    {
        if (pendingStock == null || Controller == null)
            return;

        ApplyStock(pendingStock);
        pendingStock = null;
    }

    private static void ApplyStock(int[] purchasedItems)
    {
        int count = Math.Min(purchasedItems.Length, Controller.shopItemsData.Count);
        for (int i = 0; i < count; i++)
            Controller.shopItemsData[i].purchasedItems = purchasedItems[i];

        Controller.Fire_GlobalShopDataChanged();
    }

    #endregion
}

[HarmonyPatch(typeof(ScanItemCashRegisterModule), nameof(ScanItemCashRegisterModule.AddItemsToBuy))]
public static class ScanItemCashRegisterModule_AddItemsToBuy_Patch
{
    private static bool Prefix(ScanItemCashRegisterModule __instance, ref bool __result)
    {
        if (NetworkLifecycle.Instance.IsHost())
            return true;

        // Same checks as the game, so the scanner beeps correctly; the host decides and sends back the basket
        var itemData = SingletonBehaviour<GlobalShopController>.Instance.GetShopItemData(__instance.sellingItemSpec);
        int itemsInStock = itemData?.ItemsInStock ?? 0;
        __result = __instance.sellingItemSpec != null && itemsInStock > 0 && __instance.Data.unitsToBuy < itemsInStock;

        if (__result && ShopSync.TryGetShopIndex(__instance.shop, out ushort shopIndex))
        {
            int moduleIndex = Array.IndexOf(__instance.shop.scanItemResourceModules, __instance);
            if (moduleIndex >= 0)
                NetworkLifecycle.Instance.Client.SendShopScan(shopIndex, (ushort)moduleIndex);
        }

        return false;
    }

    private static void Postfix(ScanItemCashRegisterModule __instance, bool __result)
    {
        if (__result && NetworkLifecycle.Instance.IsHost())
            ShopSync.Server_BroadcastBasket(__instance.shop);
    }
}

[HarmonyPatch(typeof(GlobalShopController))]
public static class GlobalShopControllerPatch
{
    // Only the host buys (through the networked cash register) and keeps the stock
    [HarmonyPatch(nameof(GlobalShopController.AddItemToInstantiationQueue))]
    [HarmonyPrefix]
    private static bool AddItemToInstantiationQueue_Prefix()
    {
        return NetworkLifecycle.Instance.IsHost();
    }

    [HarmonyPatch(nameof(GlobalShopController.AddItemToInstantiationQueue))]
    [HarmonyPostfix]
    private static void AddItemToInstantiationQueue_Postfix()
    {
        if (NetworkLifecycle.Instance.IsHost())
            ShopSync.Server_BroadcastStock();
    }

    [HarmonyPatch(nameof(GlobalShopController.Restock))]
    [HarmonyPrefix]
    private static bool Restock_Prefix()
    {
        return NetworkLifecycle.Instance.IsHost();
    }

    [HarmonyPatch(nameof(GlobalShopController.Restock))]
    [HarmonyPostfix]
    private static void Restock_Postfix()
    {
        if (NetworkLifecycle.Instance.IsHost())
            ShopSync.Server_BroadcastStock();
    }

    [HarmonyPatch(nameof(GlobalShopController.UpdateItemStocksOnGameLoad))]
    [HarmonyPrefix]
    private static bool UpdateItemStocksOnGameLoad_Prefix()
    {
        // Clients receive the host's stock instead of working it out from their own items
        return NetworkLifecycle.Instance.IsHost();
    }

    [HarmonyPatch(nameof(GlobalShopController.Awake))]
    [HarmonyPostfix]
    private static void Awake_Postfix()
    {
        if (!NetworkLifecycle.Instance.IsHost())
            ShopSync.Client_ApplyPendingStock();
    }
}

/// <summary>
/// GlobalShopController.InstantiatePurchasedItems sends purchased items to Lost &amp; Found when the local player
/// (on the host: the host) is far from the shop. Measure the distance to the nearest player instead.
/// </summary>
[HarmonyPatch]
public static class GlobalShopController_InstantiatePurchasedItems_Patch
{
    private static readonly MethodInfo Subtract = AccessTools.Method(typeof(Vector3), "op_Subtraction", [typeof(Vector3), typeof(Vector3)]);
    private static readonly MethodInfo NearestPlayerOffset = AccessTools.Method(typeof(ShopSync), nameof(ShopSync.NearestPlayerOffset));

    public static IEnumerable<MethodBase> TargetMethods()
    {
        // The coroutine is compiled into a state machine; patch its MoveNext
        return typeof(GlobalShopController)
            .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(t => t.Name.StartsWith("<InstantiatePurchasedItems>"))
            .SelectMany(t => t.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance))
            .Where(m => m.Name == "MoveNext");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(Subtract))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, NearestPlayerOffset).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                continue;
            }

            yield return instruction;
        }

        if (replaced != 1)
            Multiplayer.LogWarning($"GlobalShopController.InstantiatePurchasedItems transpiler: expected 1 distance check, patched {replaced}");
    }
}
