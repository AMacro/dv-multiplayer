using DV.Customization;
using DV.Customization.Gadgets;
using HarmonyLib;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Networking.Packets.Common;
using UnityEngine;

namespace Multiplayer.Patches.World.Items;

/// <summary>Reports holes the local player makes by removing a drilled gadget. Loading a save adds holes without this method.</summary>
[HarmonyPatch(typeof(Drillable), nameof(Drillable.ProduceHoleAt))]
public static class Drillable_ProduceHoleAt_Patch
{
    private static void Postfix(Drillable __instance, int pointIndex)
    {
        Customization customization = __instance.ThisGadget.Custom;
        if (customization == null)
            return;

        Vector3 position = customization.GetParentingTransform().InverseTransformPoint(__instance.GetMountPointWorldPosition(pointIndex));
        if (customization.FindHole(position, out Collider hole))
            CustomizationHoleSync.OnLocalChange(customization, CustomizationHoleAction.Add, CustomizationHoleData.FromCollider(hole));
    }
}

/// <summary>Reports holes the local player fills.</summary>
[HarmonyPatch(typeof(Customization), nameof(Customization.RemoveHole))]
public static class Customization_RemoveHole_Patch
{
    private static void Postfix(Customization __instance, Collider holeCollider, bool __result)
    {
        // The collider is destroyed at the end of the frame, so its position can still be read
        if (__result && holeCollider != null)
            CustomizationHoleSync.OnLocalChange(__instance, CustomizationHoleAction.Remove, CustomizationHoleData.FromCollider(holeCollider));
    }
}
