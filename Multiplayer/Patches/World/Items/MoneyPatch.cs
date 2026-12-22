using DV.InventorySystem;
using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.World;
using UnityEngine;

namespace Multiplayer.Patches.World.Items;

/// <summary>
/// Banknotes (job payments) are world items owned by the host. Money is shared and held by the host, so a client
/// that pockets a banknote asks the host to credit it instead of adding the money to its own copy of the wallet.
/// </summary>
[HarmonyPatch(typeof(Inventory))]
public static class Inventory_Money_Patch
{
    private static bool suppressAddMoney;

    // Both picking a banknote up and using the wallet on it end here (see InventoryUtils.StashMoney)
    [HarmonyPatch(nameof(Inventory.AddItemToInventory), [typeof(GameObject), typeof(int), typeof(bool)])]
    [HarmonyPrefix]
    private static void AddItemToInventory_Prefix(GameObject item)
    {
        if (NetworkLifecycle.Instance.IsHost() || item == null)
            return;

        IMoney money = item.GetComponent<IMoney>();
        if (money == null || !money.ShouldDestroyOnUse || money.Amount <= double.Epsilon)
            return;

        suppressAddMoney = true;

        if (item.TryGetComponent(out NetworkedItem netItem) && netItem.NetId != 0)
        {
            // The host removes its banknote; this client's copy is destroyed by the game right away
            netItem.SuppressDestroySync = true;
            NetworkLifecycle.Instance.Client.SendStashMoney(netItem.NetId);
        }
        else
        {
            Multiplayer.LogWarning($"Banknote {item.name} has no network id; its amount ({money.Amount}) was not credited");
        }
    }

    [HarmonyPatch(nameof(Inventory.AddItemToInventory), [typeof(GameObject), typeof(int), typeof(bool)])]
    [HarmonyFinalizer]
    private static void AddItemToInventory_Finalizer()
    {
        suppressAddMoney = false;
    }

    [HarmonyPatch(nameof(Inventory.AddMoney))]
    [HarmonyPrefix]
    private static bool AddMoney_Prefix(ref bool __result)
    {
        if (!suppressAddMoney)
            return true;

        // The host credits the shared wallet and sends the new balance
        __result = true;
        return false;
    }
}

/// <summary>
/// The validator prints the payment from a coroutine, which cannot start while the validator's station is
/// inactive on the host (e.g. the host is far away while a client hands in a job). Print it directly instead.
/// </summary>
[HarmonyPatch(typeof(MoneyPrinterJobValidator), nameof(MoneyPrinterJobValidator.PrintPayment))]
public static class MoneyPrinterJobValidator_PrintPayment_Patch
{
    private static bool Prefix(MoneyPrinterJobValidator __instance, Job job)
    {
        if (__instance.isActiveAndEnabled)
            return true;

        Multiplayer.LogDebug(() => $"Validator {__instance.name} is inactive, printing payment for job {job?.ID} directly");
        __instance.PrintMoney(job.GetWageForTheJob());
        return false;
    }
}
