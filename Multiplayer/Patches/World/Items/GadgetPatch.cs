using DV.CabControls;
using DV.Customization;
using DV.Customization.Gadgets;
using HarmonyLib;
using Multiplayer.Components.Networking.World;

namespace Multiplayer.Patches.World.Items;

/// <summary>
/// Reports local gadget changes to the item sync. Placing or removing a gadget changes the state of its
/// item without any grab/ungrab event, and wiring or soldering changes the gadget's save data.
/// Changes caused by applying a received snapshot are ignored (see <see cref="NetworkedItem.ApplyingRemoteState"/>).
/// </summary>
public static class GadgetSync
{
    public static bool TryGetNetworkedItem(GadgetBase gadget, out NetworkedItem netItem)
    {
        netItem = null;
        ItemBase item = gadget != null && gadget.GadgetItem != null ? gadget.GadgetItem.GetComponent<ItemBase>() : null;
        return item != null && NetworkedItem.TryGetNetworkedItem(item, out netItem);
    }

    public static void MarkStateChanged(GadgetBase gadget)
    {
        if (TryGetNetworkedItem(gadget, out NetworkedItem netItem))
            netItem.MarkStateDirty(includeSaveState: true);
    }

    public static void MarkDataChanged(GadgetBase gadget)
    {
        if (gadget == null || !gadget.IsLinked)
            return;

        if (TryGetNetworkedItem(gadget, out NetworkedItem netItem))
            netItem.MarkSaveStateDirty();
    }
}

[HarmonyPatch(typeof(GadgetItem), nameof(GadgetItem.Place))]
public static class GadgetItem_Place_Patch
{
    private static void Postfix(GadgetItem gadgetItem, GadgetBase __result)
    {
        GadgetSync.MarkStateChanged(__result != null ? __result : gadgetItem?.Gadget);
    }
}

[HarmonyPatch(typeof(GadgetBase), nameof(GadgetBase.Remove))]
public static class GadgetBase_Remove_Patch
{
    private static void Postfix(GadgetBase __instance, GadgetItem __result)
    {
        if (__result != null)
            GadgetSync.MarkStateChanged(__instance);
    }
}

[HarmonyPatch(typeof(GadgetWiringModule.WireLinkPort), nameof(GadgetWiringModule.WireLinkPort.Wire))]
public static class WireLinkPort_Wire_Patch
{
    private static void Postfix(GadgetWiringModule.WireLinkPort a, GadgetWiringModule.WireLinkPort b, bool __result)
    {
        if (!__result)
            return;

        GadgetSync.MarkDataChanged(a?.owner);
        GadgetSync.MarkDataChanged(b?.owner);
    }
}

[HarmonyPatch(typeof(GadgetWiringModule.WireLinkPort), nameof(GadgetWiringModule.WireLinkPort.Unwire),
    [typeof(GadgetWiringModule.WireLinkPort), typeof(GadgetWiringModule.WireLinkPort)])]
public static class WireLinkPort_Unwire_Patch
{
    private static void Postfix(GadgetWiringModule.WireLinkPort a, GadgetWiringModule.WireLinkPort b, bool __result)
    {
        if (!__result)
            return;

        GadgetSync.MarkDataChanged(a?.owner);
        GadgetSync.MarkDataChanged(b?.owner);
    }
}

[HarmonyPatch(typeof(TrainCarCustomization.TrainCarCustomizerBase))]
public static class TrainCarCustomizerBase_Patch
{
    [HarmonyPatch(nameof(TrainCarCustomization.TrainCarCustomizerBase.MakeSoldered))]
    [HarmonyPostfix]
    private static void MakeSoldered(TrainCarCustomization.TrainCarCustomizerBase __instance)
    {
        GadgetSync.MarkDataChanged(__instance as GadgetBase);
    }

    [HarmonyPatch(nameof(TrainCarCustomization.TrainCarCustomizerBase.RemoveSoldering))]
    [HarmonyPostfix]
    private static void RemoveSoldering(TrainCarCustomization.TrainCarCustomizerBase __instance)
    {
        GadgetSync.MarkDataChanged(__instance as GadgetBase);
    }

    [HarmonyPatch(nameof(TrainCarCustomization.TrainCarCustomizerBase.PopFuse))]
    [HarmonyPostfix]
    private static void PopFuse(TrainCarCustomization.TrainCarCustomizerBase __instance)
    {
        GadgetSync.MarkDataChanged(__instance as GadgetBase);
    }
}
