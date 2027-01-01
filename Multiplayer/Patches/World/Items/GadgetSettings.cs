using DV.CabControls;
using DV.Customization.Gadgets;
using DV.Customization.Gadgets.Implementations;
using HarmonyLib;
using Multiplayer.Components.Networking.World;
using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Multiplayer.Patches.World.Items;

/// <summary>
/// Registers the settings a player can change on a placed gadget (switches, modes, channels, text, ...) as tracked
/// values, so a change is sent as that one value instead of re-applying all of the gadget's save data.
/// </summary>
public static class GadgetSettings
{
    private const float VALUE_TOLERANCE = 0.01f;
    private const float TILT_TOLERANCE = 0.5f;

    /// <summary>Number of times an alerter was acknowledged; the count is synced so that every player's timer restarts.</summary>
    private static readonly ConditionalWeakTable<GadgetATS, StrongBox<int>> alerterAcknowledgements = new();

    public static void Register(NetworkedItem netItem, GadgetBase gadget)
    {
        if (netItem == null || gadget == null)
            return;

        RegisterMount(netItem, gadget);

        switch (gadget)
        {
            // Derives from GadgetSwitch, but its output follows from the selected interval
            case AlternatingController alternator:
                netItem.RegisterTrackedValue("interval", () => alternator.SelectedInterval, v =>
                {
                    alternator.SelectedInterval = v;
                    Refresh<AlternatingControllerLOD>(gadget, lod => lod.modeSwitchController, lod => lod.SyncControls());
                });
                break;

            case GadgetSwitch gadgetSwitch:
                netItem.RegisterTrackedValue("value", () => gadgetSwitch.outputValue, v =>
                {
                    gadgetSwitch.SetOutputValue(v);
                    Refresh<GadgetSwitchLOD>(gadget, lod => lod.controlKnobControl, lod => lod.SyncControls());
                }, ValueChanged);
                break;

            case GadgetATS alerter:
                netItem.RegisterTrackedValue("mode", () => alerter.Regime, alerter.SetRegime);
                StrongBox<int> acknowledgements = alerterAcknowledgements.GetOrCreateValue(alerter);
                netItem.RegisterTrackedValue("ack", () => acknowledgements.Value, v =>
                {
                    acknowledgements.Value = v;
                    alerter.currentTimer = alerter.CurrentRegimeTimerLength;
                });
                break;

            case GadgetAmpLimiter ampLimiter:
                netItem.RegisterTrackedValue("mode", () => ampLimiter.ModeIndex, v =>
                {
                    ampLimiter.ModeIndex = v;
                    Refresh<GadgetAmpLimiterLOD>(gadget, lod => lod.limitKnobControl, lod => lod.SyncControls());
                });
                break;

            case GadgetOverheatProtection overheatProtection:
                void RefreshOverheat() => Refresh<GadgetOverheatProtectionLOD>(gadget, lod => lod.switchMethodControl, lod => lod.SyncControls());
                netItem.RegisterTrackedValue("mode", () => overheatProtection.ModeIndex, v =>
                {
                    overheatProtection.ModeIndex = v;
                    RefreshOverheat();
                });
                netItem.RegisterTrackedValue("cut", () => overheatProtection.cutEngine, v =>
                {
                    overheatProtection.cutEngine = v;
                    RefreshOverheat();
                });
                break;

            case GadgetControlPanel controlPanel:
                netItem.RegisterTrackedValue("tilt", () => controlPanel.tilt, v => controlPanel.tilt = v,
                    (current, last) => Mathf.Abs(Mathf.DeltaAngle(current, last)) > TILT_TOLERANCE);
                break;

            case GadgetDPU dpu:
                void RefreshDpu() => Refresh<GadgetDPULOD>(gadget, lod => lod.channelSwitchControl, lod => lod.SyncControls());
                netItem.RegisterTrackedValue("regime", () => (int)dpu.Regime, v =>
                {
                    dpu.Regime = (GadgetDPU.WirelessMode)v;
                    RefreshDpu();
                });
                netItem.RegisterTrackedValue("channel", () => dpu.Channel, v =>
                {
                    dpu.Channel = v;
                    RefreshDpu();
                });
                netItem.RegisterTrackedValue("reverse", () => CanReverse(dpu) && dpu.ReverseOrientation, v =>
                {
                    if (!CanReverse(dpu))
                        return;
                    dpu.ReverseOrientation = v;
                    RefreshDpu();
                });
                break;

            case GadgetSwitchSetter switchSetter:
                // The display reads all its knobs when one of them moves, so they are refreshed after every single value
                void RefreshSetter() => Refresh<GadgetSwitchSetterLOD>(gadget, lod => lod.knbSideControl, lod => lod.SyncControls());
                netItem.RegisterTrackedValue("mode", () => switchSetter.Mode, v =>
                {
                    switchSetter.Mode = v;
                    RefreshSetter();
                });
                netItem.RegisterTrackedValue("dir", () => switchSetter.DirectionMode, v =>
                {
                    switchSetter.DirectionMode = v;
                    RefreshSetter();
                });
                netItem.RegisterTrackedValue("sideCorrection", () => switchSetter.SideCorrectRegime, v =>
                {
                    switchSetter.SideCorrectRegime = v;
                    RefreshSetter();
                });
                break;

            case GadgetProximityScreen proximityScreen:
                netItem.RegisterTrackedValue("channel", () => proximityScreen.CurrentChannel, v =>
                {
                    proximityScreen.CurrentChannel = v;
                    Refresh<GadgetProximityScreenLOD>(gadget, lod => lod.channelSwitchControl, lod => lod.channelSwitchControl.SetValue(v / 8f, default));
                });
                netItem.RegisterTrackedValue("mode", () => proximityScreen.CurrentMode, v =>
                {
                    proximityScreen.CurrentMode = v;
                    Refresh<GadgetProximityScreenLOD>(gadget, lod => lod.settingSwitchControl, lod => lod.settingSwitchControl.SetValue(v, default));
                });
                break;

            case GadgetRoadrunner roadrunner:
                netItem.RegisterTrackedValue("target", () => roadrunner.LengthMeters, v => roadrunner.LengthMeters = v);
                // Starting is sent with the save data (see GadgetRoadrunner_StartMeasure_Patch), as a restart does not change this value
                netItem.RegisterTrackedValue("running", () => roadrunner.countup >= 0, v =>
                {
                    if (v == roadrunner.countup >= 0)
                        return;
                    if (v)
                        roadrunner.StartMeasure();
                    else
                        roadrunner.Acknowledge();
                });
                break;
        }

        TextGadget text = gadget.GetComponentInChildren<TextGadget>(true);
        if (text != null && text.textMesh != null)
        {
            netItem.RegisterTrackedValue("text", () => text != null && text.textMesh != null ? text.textMesh.text ?? string.Empty : string.Empty, v =>
            {
                text.textMesh.text = v;
                text.UpdateItemText();
            });
        }
    }

    public static void OnAlerterAcknowledged(GadgetATS alerter)
    {
        if (alerter != null)
            alerterAcknowledgements.GetOrCreateValue(alerter).Value++;
    }

    /// <summary>
    /// The mount a gadget sits on is sent as the network id of the mount's item. The save data refers to gadgets by a
    /// UID that every machine assigns itself, which can differ until the host's has been received.
    /// </summary>
    private static void RegisterMount(NetworkedItem netItem, GadgetBase gadget)
    {
        netItem.RegisterTrackedValue("mountedOn", () => GetMountNetId(gadget), v =>
        {
            if (v == GetMountNetId(gadget))
                return;

            if (gadget.MountedOn != null)
                gadget.MountedOn.UnmountGadget();

            if (v == 0 || !gadget.IsLinked)
                return;

            GadgetBase mountGadget = NetworkedItem.TryGet(v, out NetworkedItem mountItem) && mountItem.GadgetItem != null ? mountItem.GadgetItem.Gadget : null;
            Mount mount = mountGadget != null ? mountGadget.GetComponentInChildren<Mount>(true) : null;
            if (mount != null && !mount.IsInUse)
                mount.MountGadget(gadget);
            else
                Multiplayer.LogDebug(() => $"GadgetSettings: mount {v} for {gadget.name} is missing or in use");
        });
    }

    private static ushort GetMountNetId(GadgetBase gadget)
    {
        if (gadget == null || gadget.MountedOn == null)
            return 0;

        return GadgetSync.TryGetNetworkedItem(gadget.MountedOn.ThisGadget, out NetworkedItem mountItem) ? mountItem.NetId : (ushort)0;
    }

    private static bool CanReverse(GadgetDPU dpu)
    {
        return dpu.IsLinked && dpu.IsOnTrainCar && dpu.ArePlacementRequirementsMet && dpu.TrainCar.muModule != null;
    }

    private static bool ValueChanged(float current, float last)
    {
        // End positions are always sent, or a switch could stay just short of fully on or off
        return current != last && (Mathf.Abs(current - last) > VALUE_TOLERANCE || current == 0f || current == 1f);
    }

    /// <summary>Moves the gadget's visible controls to its new value. Displays that did not start yet do so themselves when they start.</summary>
    private static void Refresh<T>(GadgetBase gadget, Func<T, ControlImplBase> control, Action<T> refresh) where T : Component
    {
        T lod = gadget.GetComponentInChildren<T>(true);
        if (lod != null && control(lod) != null)
            refresh(lod);
    }
}

[HarmonyPatch(typeof(GadgetATSLOD), nameof(GadgetATSLOD.OnAckButton))]
public static class GadgetATSLOD_OnAckButton_Patch
{
    private static void Postfix(GadgetATSLOD __instance)
    {
        GadgetSettings.OnAlerterAcknowledged(__instance.Base);
    }
}

[HarmonyPatch(typeof(GadgetRoadrunner), nameof(GadgetRoadrunner.StartMeasure))]
public static class GadgetRoadrunner_StartMeasure_Patch
{
    private static void Postfix(GadgetRoadrunner __instance)
    {
        GadgetSync.MarkDataChanged(__instance);
    }
}

[HarmonyPatch(typeof(Drillable), nameof(Drillable.SetMountPointState))]
public static class Drillable_SetMountPointState_Patch
{
    private static void Postfix(Drillable __instance)
    {
        GadgetSync.MarkDataChanged(__instance.ThisGadget);
    }
}
