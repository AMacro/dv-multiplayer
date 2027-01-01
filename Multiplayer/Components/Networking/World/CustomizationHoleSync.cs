using DV.Customization;
using Multiplayer.Components.Networking.Train;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Networking.Packets.Common;
using Multiplayer.Utils;
using System.Collections.Generic;
using UnityEngine;

namespace Multiplayer.Components.Networking.World;

/// <summary>
/// Syncs the holes that drilled gadgets leave behind. Holes in cars are also part of the car's spawn data; holes in
/// other places are sent when a player joins.
/// </summary>
public static class CustomizationHoleSync
{
    // The distance within which the game itself moves an existing hole instead of adding another
    private const float HOLE_RADIUS = 0.02f;

    private static readonly string[] staticCustomizationKeys = [":global:", ":storage:", ":player_house:", ":paint_station:"];

    /// <summary>A hole was made or filled by the local player.</summary>
    public static void OnLocalChange(Customization customization, CustomizationHoleAction action, CustomizationHoleData hole)
    {
        // Removing a gadget on instruction of another machine also leaves holes; that machine reports them itself
        if (NetworkedItem.ApplyingRemoteState > 0 || customization == null)
            return;

        CommonCustomizationHolePacket packet = CreatePacket(customization, action, hole);
        if (packet == null)
            return;

        if (NetworkLifecycle.Instance.IsHost())
            NetworkLifecycle.Instance.Server?.SendCustomizationHole(packet);
        else if (NetworkLifecycle.Instance.IsClientRunning)
            NetworkLifecycle.Instance.Client.SendCustomizationHole(packet);
    }

    /// <summary>Applies a change made on another machine. Returns false if it is not valid here.</summary>
    public static bool Apply(CommonCustomizationHolePacket packet)
    {
        Customization customization = Resolve(packet);
        if (customization == null || !IsFinite(packet.Position) || !IsFinite(packet.Direction))
        {
            Multiplayer.LogWarning($"Received hole change for car {packet.CarNetId}, key '{packet.CustomizationKey}' that can't be applied");
            return false;
        }

        switch (packet.Action)
        {
            case CustomizationHoleAction.Add:
                // The same hole may already exist, as removing the gadget leaves it on every machine
                if (customization.FindHole(packet.Position, HOLE_RADIUS, out Collider existing))
                    customization.MoveHole(existing, packet.Position, packet.Direction);
                else
                    customization.AddHole(packet.Position, packet.Direction);
                return true;

            case CustomizationHoleAction.Remove:
                if (customization.FindHole(packet.Position, HOLE_RADIUS, out Collider hole))
                {
                    NetworkedItem.RunAsRemote(() => customization.RemoveHole(hole));
                }
                return true;

            case CustomizationHoleAction.Clear:
                customization.ClearHoles();
                return true;

            default:
                return false;
        }
    }

    /// <summary>Replaces all holes of a car that is being spawned (it may be re-used from the car pool).</summary>
    public static void SetHoles(Customization customization, CustomizationHoleData[] holes)
    {
        if (customization == null)
            return;

        customization.ClearHoles();

        if (holes == null)
            return;

        foreach (CustomizationHoleData hole in holes)
            customization.AddHole(hole.Position, hole.Direction);
    }

    /// <summary>Host only: everything a joining player needs to match the holes that are not in cars.</summary>
    public static IEnumerable<CommonCustomizationHolePacket> GetStaticHoles()
    {
        foreach (string key in staticCustomizationKeys)
        {
            Customization customization = Customization.GetFromIdentificationKey(key);
            if (customization == null)
                continue;

            yield return CreatePacket(customization, CustomizationHoleAction.Clear, default);

            foreach (CustomizationHoleData hole in CustomizationHoleData.FromCustomization(customization))
                yield return CreatePacket(customization, CustomizationHoleAction.Add, hole);
        }
    }

    private static CommonCustomizationHolePacket CreatePacket(Customization customization, CustomizationHoleAction action, CustomizationHoleData hole)
    {
        ushort carNetId = 0;
        string key = string.Empty;

        if (customization is TrainCarCustomization carCustomization)
        {
            carNetId = carCustomization.TrainCar.GetNetId();
            if (carNetId == 0)
                return null;
        }
        else
        {
            key = customization.GetIdentificationKey();
        }

        return new CommonCustomizationHolePacket
        {
            CarNetId = carNetId,
            CustomizationKey = key,
            Action = action,
            Position = hole.Position,
            Direction = hole.Direction
        };
    }

    private static Customization Resolve(CommonCustomizationHolePacket packet)
    {
        if (packet.CarNetId != 0)
            return NetworkedTrainCar.TryGet(packet.CarNetId, out TrainCar car) && car != null ? car.Customization : null;

        return Customization.GetFromIdentificationKey(packet.CustomizationKey);
    }

    private static bool IsFinite(Vector3 v)
    {
        float sum = v.x + v.y + v.z;
        return !float.IsNaN(sum) && !float.IsInfinity(sum);
    }
}
