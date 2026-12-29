using HarmonyLib;
using Multiplayer.Components.Networking.World;
using Multiplayer.Utils;

namespace Multiplayer.Patches.World.Items;

[HarmonyPatch(typeof(Money))]
public static class MoneyPatch
{
    // Wire values only support float; fine for display, the host stays authoritative on the real amount
    [HarmonyPatch("Awake")]
    [HarmonyPostfix]
    private static void Awake(Money __instance)
    {
        var netItem = __instance.gameObject.GetOrAddComponent<NetworkedItem>();

        netItem.Initialize(__instance);

        netItem.RegisterTrackedValue(
            "moneyAmount",
            () => (float)__instance.Amount,
            value => __instance.Amount = value,
            null,
            true
        );

        netItem.FinaliseTrackedValues();
    }
}
