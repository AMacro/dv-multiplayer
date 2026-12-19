using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Networking.Data;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Multiplayer.Patches.World;

// The game only streams world tiles (stations, shops, registers...) around the host, so remote players
// would interact with scenery that is not loaded on the host. These patches also keep the tiles around
// every remote player loaded on the host.
[HarmonyPatch(typeof(Streamer))]
public static class StreamerPatch
{
    private static readonly MethodInfo SceneLoadingMethod = AccessTools.Method(typeof(Streamer), "SceneLoading");
    private static readonly Dictionary<Streamer, HashSet<Vector3Int>> remoteTiles = [];

    [HarmonyPostfix]
    [HarmonyPatch(nameof(Streamer.CheckPositionTiles))]
    private static void CheckPositionTiles_Postfix(Streamer __instance)
    {
        if (!NetworkLifecycle.Instance.IsHost() || NetworkLifecycle.Instance.Server == null || !WorldStreamingInit.IsLoaded)
            return;

        if (__instance.sceneCollection == null || __instance.scenesArray == null)
            return;

        var tiles = GetRemotePlayerTiles(__instance);

        if (!remoteTiles.TryGetValue(__instance, out var previous))
            previous = [];

        if (tiles.SetEquals(previous))
            return;

        bool tileRemoved = false;
        foreach (var old in previous)
        {
            if (!tiles.Contains(old))
                tileRemoved = true;
        }

        remoteTiles[__instance] = tiles;

        foreach (var tile in tiles)
        {
            if (previous.Contains(tile))
                continue;

            Multiplayer.LogDebug(() => $"Streamer[{__instance.name}] loading tiles around remote player tile {tile}");
            LoadAround(__instance, tile);
        }

        if (tileRemoved)
            __instance.StartCoroutine(UnloadLater(__instance));
    }

    // Tiles within the unload range of a remote player must survive the host's own unload pass
    [HarmonyPrefix]
    [HarmonyPatch("SceneUnloading")]
    private static void SceneUnloading_Prefix(Streamer __instance, out List<SceneSplit> __state)
    {
        __state = null;

        if (!remoteTiles.TryGetValue(__instance, out var tiles) || tiles.Count == 0)
            return;

        var kept = new List<SceneSplit>();

        foreach (var scene in __instance.loadedScenes)
        {
            if (IsProtected(__instance, scene, tiles))
                kept.Add(scene);
        }

        foreach (var scene in kept)
            __instance.loadedScenes.Remove(scene);

        __state = kept;
    }

    [HarmonyPostfix]
    [HarmonyPatch("SceneUnloading")]
    private static void SceneUnloading_Postfix(Streamer __instance, List<SceneSplit> __state)
    {
        if (__state != null)
            __instance.loadedScenes.AddRange(__state);
    }

    private static bool IsProtected(Streamer streamer, SceneSplit scene, HashSet<Vector3Int> tiles)
    {
        if (scene.sceneGo == null)
            return false;

        foreach (var tile in tiles)
        {
            int dx = Mathf.Abs(scene.posX + scene.xDeloadLimit - tile.x);
            int dy = Mathf.Abs(scene.posY + scene.yDeloadLimit - tile.y);
            int dz = Mathf.Abs(scene.posZ + scene.zDeloadLimit - tile.z);

            // Same (x for z) range quirk as the original unload check
            bool inRange = dx <= (int)streamer.deloadingRange.x && dy <= (int)streamer.deloadingRange.y && dz <= (int)streamer.deloadingRange.x;

            if (!inRange)
                continue;

            bool insideCutout = streamer.useLoadingRangeMin && dx <= streamer.loadingRangeMin.x && dy <= streamer.loadingRangeMin.y && dz <= streamer.loadingRangeMin.z;

            if (!insideCutout)
                return true;
        }

        return false;
    }

    private static HashSet<Vector3Int> GetRemotePlayerTiles(Streamer streamer)
    {
        var tiles = new HashSet<Vector3Int>();
        var server = NetworkLifecycle.Instance.Server;
        var collection = streamer.sceneCollection;

        foreach (var player in server.ServerPlayers)
        {
            if (player.PlayerId == server.SelfId || player.LoadingState != PlayerLoadingState.Complete)
                continue;

            Vector3 position = player.AbsoluteWorldPosition;

            int x = collection.xSize != 0 ? Mathf.FloorToInt(position.x / collection.xSize) : 0;
            int y = collection.ySize != 0 ? Mathf.FloorToInt(position.y / collection.ySize) : 0;
            int z = collection.zSize != 0 ? Mathf.FloorToInt(position.z / collection.zSize) : 0;

            tiles.Add(new Vector3Int(x, y, z));
        }

        return tiles;
    }

    // SceneLoading reads the streamer's own tile fields, so borrow them for the remote tile
    private static void LoadAround(Streamer streamer, Vector3Int tile)
    {
        int x = streamer.xPos;
        int y = streamer.yPos;
        int z = streamer.zPos;

        try
        {
            streamer.xPos = tile.x;
            streamer.yPos = tile.y;
            streamer.zPos = tile.z;
            SceneLoadingMethod.Invoke(streamer, null);
        }
        catch (Exception ex)
        {
            Multiplayer.LogError($"StreamerPatch.LoadAround() failed for tile {tile}: {ex.Message}");
        }
        finally
        {
            streamer.xPos = x;
            streamer.yPos = y;
            streamer.zPos = z;
        }
    }

    private static System.Collections.IEnumerator UnloadLater(Streamer streamer)
    {
        yield return new WaitForSecondsRealtime(streamer.destroyTileDelay);

        if (streamer != null)
            AccessTools.Method(typeof(Streamer), "SceneUnloading").Invoke(streamer, null);
    }
}
