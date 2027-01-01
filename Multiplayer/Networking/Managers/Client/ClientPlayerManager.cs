using DV;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Player;
using Multiplayer.Models;
using Multiplayer.Networking.Data.Player;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Multiplayer.Networking.Managers.Client;

public class ClientPlayerManager : IDisposable
{
    private const float CULLING_CHECK_INTERVAL = 2f;
    private const float CULLING_CHECK_INTERVAL_EXTERNAL_CAM = 1f;
    private const float CULL_SQR_DISTANCE = 150f * 150f;
    private const float ACTIVATE_SQR_DISTANCE = 145f * 145f;

    private readonly Dictionary<byte, NetworkedPlayer> playerMap = new();
    private readonly Dictionary<string, List<NetworkedPlayer>> pendingModels = new(StringComparer.OrdinalIgnoreCase);

    public Action<NetworkedPlayer> OnPlayerConnected;
    public Action<NetworkedPlayer> OnPlayerDisconnected;
    public Action<NetworkedPlayer> OnPlayerPrefsUpdated;
    public IReadOnlyCollection<NetworkedPlayer> Players => playerMap.Values;

    private GameObject playerTagPrefab => Multiplayer.AssetIndex.PlayerTag;

    private Coroutine cullingRoutine;

    public ClientPlayerManager()
    {
        StartCulling();
        Multiplayer.PlayerModelRegistry.OnModelTransferred += OnModelTransferred;
    }

    public void StartCulling()
    {
        if (cullingRoutine != null)
        {
            CoroutineManager.Instance.Stop(cullingRoutine);
            cullingRoutine = null;
        }

        cullingRoutine = CoroutineManager.Instance.StartCoroutine(CullingCoro());
    }

    void IDisposable.Dispose()
    {
        if (UnloadWatcher.isQuitting)
            return;

        if (cullingRoutine != null)
            CoroutineManager.Instance?.Stop(cullingRoutine);
    }

    public bool TryGetPlayer(byte playerid, out NetworkedPlayer player)
    {
        return playerMap.TryGetValue(playerid, out player);
    }

    public void AddPlayer(byte playerId, string username, string crewName, string characterId, string sha256Hash, bool isVr)
    {
        if (playerMap.ContainsKey(playerId))
        {
            Multiplayer.LogWarning($"Player with id {playerId} already exists. Removing existing player {playerMap[playerId].Username}");
            RemovePlayer(playerId);
        }

        // Player model holder
        GameObject go = new($"Player[{username}]");
        go.transform.SetParent(WorldMover.OriginShiftParent);
        go.layer = LayerMask.NameToLayer(Layers.Player);

        // Setup player tag
        Object.Instantiate(playerTagPrefab, go.transform);
        NetworkedPlayer networkedPlayer = go.AddComponent<NetworkedPlayer>();

        networkedPlayer.PlayerId = playerId;
        networkedPlayer.Username = username;
        networkedPlayer.CrewName = crewName;
        networkedPlayer.IsVR = isVr;

        // Get player model from registry and apply it to the player
        if (!Multiplayer.PlayerModelRegistry.TryGetModelById(out var model, characterId, sha256Hash))
        {
            Multiplayer.LogDebug(() => $"AddPlayer() Model with characterId {characterId} and SHA256 hash {sha256Hash} not found in registry. Requesting from server.");
            if (pendingModels.TryGetValue(sha256Hash, out var pendingPlayers))
                pendingPlayers.Add(networkedPlayer);
            else
                pendingModels[sha256Hash] = new List<NetworkedPlayer> { networkedPlayer };
            NetworkLifecycle.Instance.Client.SendCharacterRequest(characterId, sha256Hash);
        }

        // If the model is not present the default model will be used and will be replaced once the model is received from the server
        networkedPlayer.ChangeModel(model.Prefab);

        playerMap.Add(playerId, networkedPlayer);
        OnPlayerConnected?.Invoke(networkedPlayer);
    }

    public void RemovePlayer(byte playerid)
    {
        if (!TryGetPlayer(playerid, out NetworkedPlayer networkedPlayer))
            return;

        OnPlayerDisconnected?.Invoke(networkedPlayer);
        Object.Destroy(networkedPlayer.gameObject);
        playerMap.Remove(playerid);
    }

    public void UpdatePing(byte playerId, int ping)
    {
        if (!TryGetPlayer(playerId, out NetworkedPlayer player))
            return;
        player.SetPing(ping);
    }

    public void UpdatePosition(byte playerId, PlayerTrackingData trackingData, PlayerPostureFlags posture, bool isOnCar, ushort carId)
    {
        if (!TryGetPlayer(playerId, out NetworkedPlayer player))
            return;
        player.UpdateCar(carId);
        player.UpdatePosition(trackingData, posture, isOnCar);
    }

    public void UpdatePreferences(byte playerId, Dictionary<PlayerPreference, string> preferences)
    {
        Multiplayer.LogDebug(() => $"Updating preferences for playerId: {playerId}, Preference count : {preferences?.Count}");

        if (!TryGetPlayer(playerId, out NetworkedPlayer player))
            return;

        if (preferences.TryGetValue(PlayerPreference.CrewName, out string crewName))
            player.CrewName = crewName;

        OnPlayerPrefsUpdated?.Invoke(player);
    }

    public void ChangeModel(byte playerId, string characterId, string sha256Hash)
    {
        if (!TryGetPlayer(playerId, out NetworkedPlayer player))
            return;
        if (!Multiplayer.PlayerModelRegistry.TryGetModelById(out var model, characterId, sha256Hash))
        {
            Multiplayer.Log($"Model with characterId {characterId} and SHA256 hash {sha256Hash} not found in registry. Requesting from server.");
            if (pendingModels.TryGetValue(sha256Hash, out var pendingPlayers))
                pendingPlayers.Add(player);
            else
                pendingModels[sha256Hash] = new List<NetworkedPlayer> { player };
            NetworkLifecycle.Instance.Client.SendCharacterRequest(characterId, sha256Hash);
        }
        else
        {
            player.ChangeModel(model.Prefab);
        }
    }

    private void OnModelTransferred(PlayerModelInfo model)
    {
        Multiplayer.LogDebug(() => $"Model with SHA256 hash {model.SHA256Hash} has been loaded");
        if (!pendingModels.TryGetValue(model.SHA256Hash, out var players))
        {
            Multiplayer.LogWarning($"Received model loaded callback for SHA256 hash {model.SHA256Hash}, but no pending transfer data was found");
            return;
        }

        pendingModels.Remove(model.SHA256Hash);

        foreach (var player in players)
            player.ChangeModel(model.Prefab);
    }

    private IEnumerator CullingCoro()
    {
        while (true)
        {
            float interval = PlayerManager.ActiveCamera == PlayerManager.PlayerCamera ? CULLING_CHECK_INTERVAL : CULLING_CHECK_INTERVAL_EXTERNAL_CAM;

            yield return new WaitForSeconds(interval);

            var localPlayer = PlayerManager.ActiveCamera?.transform ?? PlayerManager.PlayerTransform;
            Vector3 localPos = localPlayer?.position ?? Vector3.zero;

            if (Players == null || Players.Count == 0)
                continue;

            foreach (var player in Players)
            {
                if (player == null)
                    continue;

                float sqrDist = (player.transform.position - localPos).sqrMagnitude;

                if (player.IsCulled && sqrDist < ACTIVATE_SQR_DISTANCE)
                    player.IsCulled = false;
                else if (!player.IsCulled && sqrDist > CULL_SQR_DISTANCE)
                    player.IsCulled = true;
            }
        }
    }
}
