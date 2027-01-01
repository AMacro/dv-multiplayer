using DV.CabControls;
using HarmonyLib;
using Multiplayer.Components.Networking.World;
using Multiplayer.Utils;
using UnityEngine;

namespace Multiplayer.Patches.World.Items;

[HarmonyPatch(typeof(Lantern))]
public static class LanternPatch
{
    private const float WICK_TOLERANCE = 0.01f;

    // Also runs for the end-of-train lantern, which calls the base method. The knob is assigned here.
    [HarmonyPatch(nameof(Lantern.Initialize))]
    [HarmonyPostfix]
    private static void Initialize(Lantern __instance)
    {
        Lantern lantern = __instance;
        NetworkedItem netItem = lantern.gameObject.GetOrAddComponent<NetworkedItem>();
        netItem.Initialize(lantern);

        netItem.RegisterTrackedValue(
            "wickSize",
            () => lantern.wickSize,
            value =>
            {
                lantern.UpdateWickRelatedLogic(value);

                // The knob drives the wick, so it has to follow or it would set the old value again
                if (lantern.knob != null && lantern.gameObject.activeInHierarchy)
                    lantern.knob.SetValue(value, default);
                else
                    lantern.loadKnobValueOnEnable = true;
            },
            (current, last) => current != last && (Mathf.Abs(current - last) > WICK_TOLERANCE || current == 0f || current == 1f));

        netItem.RegisterTrackedValue(
            "Ignited",
            () => lantern.flame != null && lantern.flame.IsLit,
            value =>
            {
                if (lantern.flame == null || lantern.flame.IsLit == value)
                    return;

                lantern.flame.UpdateFlameIntensity(value ? Mathf.Max(lantern.wickSize, WICK_TOLERANCE) : 0f, false);
            });

        netItem.FinaliseTrackedValues();
    }
}
