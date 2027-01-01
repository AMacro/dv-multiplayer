using Multiplayer.Components.Networking;
using Multiplayer.Networking.Data.Player;
using Multiplayer.Networking.Packets.Common.PlayerModel;
using Multiplayer.Networking.TransportLayers;
using MultiplayerCharacter.Framework;
using System.Collections.Generic;
using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System;
using UnityEngine;

namespace Multiplayer.Models;

public class PlayerModelRegistry
{
    public const string USER_MODEL_DIRECTORY = "Characters";
    private const string USER_MODEL_EXTENSION = ".char";
    private const string USER_MODEL_CACHE_DIRECTORY = "Cache";
    public const ushort MAX_BUNDLE_SIZE_MB = 50;
    public const int MAX_BUNDLE_SIZE_BYTES = MAX_BUNDLE_SIZE_MB * 1024 * 1024;
    private const int CHUNK_RATE_LIMIT = 32; // Maximum number of chunks to send per frame

    public event Action<PlayerModelInfo> OnModelTransferred;

    private readonly HashSet<PlayerModelInfo> baseModels = [];

    private readonly Dictionary<string, List<Tuple<Action<ITransportPeer, string, string, int>, ITransportPeer>>> pendingTransfers = new(StringComparer.OrdinalIgnoreCase); //SHA256 hash of models that are currently being transferred from clients to the server
    private readonly Dictionary<string, PlayerModelInfo> playerModels = new(StringComparer.OrdinalIgnoreCase); //CharacterId to PlayerModelInfo mapping for local and built-in models
    private readonly Dictionary<string, PlayerModelInfo> cachedModels = new(StringComparer.OrdinalIgnoreCase); //SHA256 hash to PlayerModelInfo mapping for cached models
    private readonly Dictionary<string, PlayerModelTransferData> transferReceivers = new(StringComparer.OrdinalIgnoreCase); //SHA256 hash to PlayerModelTransferData mapping for ongoing receiving transfers
    private readonly List<PlayerModelTransferData> transferSenders = []; //SHA256 hash to PlayerModelTransferData mapping for ongoing sending transfers

    private Coroutine sendCoroutine;

    public PlayerModelInfo DefaultModel;
    private RuntimeAnimatorController defaultAnimator;
    public IReadOnlyList<PlayerModelInfo> Models => playerModels.Values.ToList();

    private long preloadTotalSize = 0;
    private long preloadReceivedSize = 0;
    private bool preloadInProgress = false;
    public float PreloadProgress => (preloadTotalSize > 0 ? (float)preloadReceivedSize / preloadTotalSize : 1f) * 100f;
    public int PendingReceiveCount => transferReceivers.Count;

    public void Reload()
    {
        baseModels.Clear();
        playerModels.Clear();
        cachedModels.Clear();

        LoadBuiltInModels();
        LoadLocalModels();
    }

    private void LoadBuiltInModels()
    {
        // Set up the default model
        Multiplayer.AssetIndex.defaultModel.TryGetComponent<CharacterMetadata>(out var charMetadata);

        if (charMetadata == null)
            throw new Exception("Default model does not have a CharacterMetadata component!");

        DefaultModel = new PlayerModelInfo(charMetadata.Id, charMetadata.DisplayName, Multiplayer.AssetIndex.defaultModel);
        defaultAnimator = Multiplayer.AssetIndex.defaultModel.GetComponent<AnimationHandler>()?.animator.runtimeAnimatorController;

        // Import MP base models
        foreach (var model in Multiplayer.AssetIndex.modelPrefabs)
        {
            charMetadata = model.GetComponent<CharacterMetadata>();
            if (charMetadata == null)
            {
                Multiplayer.LogWarning($"Model {model.name} does not have a CharacterMetadata component, skipping.");
                continue;
            }

            if (playerModels.ContainsKey(charMetadata.Id))
            {
                Multiplayer.LogWarning($"Model {model.name} has a duplicate characterId {charMetadata.Id}, skipping.");
                continue;
            }

            var modelInfo = new PlayerModelInfo(charMetadata.Id, charMetadata.DisplayName, model);
            baseModels.Add(modelInfo);
            playerModels.Add(modelInfo.CharacterId, modelInfo);
        }
    }

    private void LoadLocalModels()
    {
        // Force directory creation for user models and cache
        var userModelPath = Path.Combine(Multiplayer.ModEntry.Path, USER_MODEL_DIRECTORY);
        Directory.CreateDirectory(userModelPath);
        Directory.CreateDirectory(Path.Combine(userModelPath, USER_MODEL_CACHE_DIRECTORY));

        // Load user models from the Characters directory
        foreach (var modelFile in Directory.EnumerateFiles(userModelPath, $"*{USER_MODEL_EXTENSION}", SearchOption.TopDirectoryOnly))
        {
            var modelFileName = Path.GetFileName(modelFile).ToLowerInvariant();
            Multiplayer.Log($"Loading user model from {modelFile} with bundle name {modelFileName}");
            try
            {
                var userModelBundle = AssetBundle.GetAllLoadedAssetBundles()
                                      .FirstOrDefault(bundle => bundle.name == modelFileName) ??
                                      AssetBundle.LoadFromFile(modelFile);

                if (userModelBundle == null)
                {
                    Multiplayer.LogWarning($"Failed to load user model from {modelFile}, skipping.");
                    continue;
                }

                foreach (var assetName in userModelBundle.GetAllAssetNames())
                {
                    LoadModel(assetName, modelFile, userModelBundle);
                }
            }
            catch (Exception ex)
            {
                Multiplayer.LogWarning($"Exception occurred while loading user model from {modelFile}: {ex.Message}");
            }
        }
    }

    private PlayerModelInfo LoadModel(string assetName, string modelFile, AssetBundle userModelBundle, bool cache = false)
    {
        Multiplayer.Log($"Bundle {Path.GetFileName(modelFile)} contains asset {assetName}");
        var asset = userModelBundle.LoadAsset<GameObject>(assetName);
        if (asset == null)
            return null;

        if (!asset.TryGetComponent<CharacterMetadata>(out var userCharMetadata) || userCharMetadata == null)
        {
            Multiplayer.LogWarning($"User model {assetName} in {modelFile} does not have a CharacterMetadata component, skipping.");
            return null;
        }

        if (!cache && playerModels.ContainsKey(userCharMetadata.Id))
        {
            Multiplayer.LogWarning($"User model {assetName} in {modelFile} has a duplicate characterId {userCharMetadata.Id}, skipping.");
            return null;
        }

        // Add default animator controller if the model doesn't have one
        if (asset.TryGetComponent<AnimationHandler>(out var animHandler) && animHandler.animator != null && animHandler.animator.runtimeAnimatorController == null)
        {
            animHandler.animator.runtimeAnimatorController = defaultAnimator;
        }

        var sha256Hash = ComputeFileSha256(modelFile);

        var modelInfo = new PlayerModelInfo(userCharMetadata.Id, userCharMetadata.DisplayName, asset, modelFile, sha256Hash);
        Multiplayer.Log($"Loaded user model {userCharMetadata.DisplayName} with characterId {userCharMetadata.Id} from {modelFile}");

        // Unpack License file if it exists
        if (userCharMetadata.HasLicense && userCharMetadata.LicenseData != null)
        {
            string licenseFilePath = Path.Combine(Path.GetDirectoryName(modelFile), $"{Path.GetFileNameWithoutExtension(modelFile)}-license.{userCharMetadata.LicenseExtension}");
            if (!File.Exists(licenseFilePath))
            {
                userCharMetadata.ExportLicense(licenseFilePath);
            }
        }

        if (cache)
            cachedModels.Add(sha256Hash, modelInfo);
        else
            playerModels.Add(modelInfo.CharacterId, modelInfo);

        return modelInfo;
    }

    private string ComputeFileSha256(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var sha256 = SHA256.Create())
        {
            byte[] hash = sha256.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }

    public bool TryGetModelById(out PlayerModelInfo playerModel, string characterId, string SHA256Hash = null)
    {
        // Ensure that the default model is loaded before attempting to retrieve any models
        if (DefaultModel == null || DefaultModel.Prefab == null)
            Reload();

        playerModel = GetModelFromLocal(characterId, SHA256Hash);

        if (playerModel != null)
            return true;

        playerModel = GetModelFromCached(characterId, SHA256Hash);

        if (playerModel != null)
            return true;

        playerModel = DefaultModel;
        return false;
    }

    private PlayerModelInfo GetModelFromLocal(string characterId, string SHA256Hash = null)
    {
        if (playerModels.TryGetValue(characterId, out var model))
        {
            // If a SHA256 hash is provided, check if it matches the model's hash - no match, we need to return null
            if (!string.IsNullOrEmpty(SHA256Hash) && !string.Equals(model.SHA256Hash, SHA256Hash, StringComparison.OrdinalIgnoreCase))
            {
                Multiplayer.Log($"Player model with characterId {characterId} has a different SHA256 hash than expected. Returning null.");
                return null;
            }

            if (playerModels.TryGetValue(characterId, out model))
                return model;
        }

        return null;
    }

    private PlayerModelInfo GetModelFromCached(string characterId, string sha256Hash)
    {
        if (string.IsNullOrEmpty(sha256Hash))
            return null;

        if (cachedModels.TryGetValue(sha256Hash, out var model))
            return model;

        string cachePath = Path.Combine(Multiplayer.ModEntry.Path, USER_MODEL_DIRECTORY, USER_MODEL_CACHE_DIRECTORY);

        // Model not found in loaded chache, attempt to load it from the cache directory
        foreach (var modelFile in Directory.EnumerateFiles(cachePath, $"{characterId}*{USER_MODEL_EXTENSION}"))
        {
            // Files still being received are incomplete and locked
            if (transferReceivers.Values.Any(transfer => string.Equals(transfer.FilePath, modelFile, StringComparison.OrdinalIgnoreCase)))
                continue;

            try
            {
                // Check the hash
                var fileHash = ComputeFileSha256(modelFile);
                if (!string.Equals(sha256Hash, fileHash, StringComparison.OrdinalIgnoreCase))
                    continue;

                var modelFileName = Path.GetFileName(modelFile).ToLowerInvariant();
                Multiplayer.Log($"Attempting to load cached model from {modelFile} with bundle name {modelFileName}");

                var userModelBundle = AssetBundle.GetAllLoadedAssetBundles()
                                      .FirstOrDefault(bundle => bundle.name == modelFileName) ??
                                      AssetBundle.LoadFromFile(modelFile);
                if (userModelBundle == null)
                {
                    Multiplayer.LogWarning($"Failed to load cached model from {modelFile}, skipping.");
                    continue;
                }

                foreach (var assetName in userModelBundle.GetAllAssetNames())
                {
                    LoadModel(assetName, modelFile, userModelBundle, true);
                }

                if (cachedModels.TryGetValue(sha256Hash, out model))
                    return model;
            }
            catch (Exception ex)
            {
                Multiplayer.LogWarning($"Exception occurred while loading cached model from {modelFile}: {ex.Message}");
            }
        }

        return null;
    }

    public void RequestModelTransfer(ITransportPeer peer, string characterId, string sha256Hash, Action<ITransportPeer, string, string, int> SendMetadataCallback)
    {
        if (string.IsNullOrEmpty(characterId) || string.IsNullOrEmpty(sha256Hash))
            return;

        if (pendingTransfers.TryGetValue(sha256Hash, out var callbacks))
        {
            // waiting for model to be transferred from another client, add callback to list
            callbacks.Add(Tuple.Create(SendMetadataCallback, peer));
            return;
        }

        // No pending transfer for this model, check it exists and send metadata
        if (TryGetModelById(out var model, characterId, sha256Hash) && !baseModels.Contains(model))
        {
            var fileInfo = new FileInfo(model.SourcePath);
            if (fileInfo.Length > MAX_BUNDLE_SIZE_BYTES)
            {
                Multiplayer.LogWarning($"Model with characterId {characterId} and SHA256 hash {sha256Hash} exceeds maximum bundle size of {MAX_BUNDLE_SIZE_MB} MB. Transfer request denied.");
                return;
            }
            SendMetadataCallback(peer, characterId, sha256Hash, (int)fileInfo.Length);
        }
    }

    public bool RequestModel(ITransportPeer peer, string characterId, string sha256Hash, int length)
    {
        Multiplayer.Log($"Requesting model with characterId {characterId} and SHA256 hash {sha256Hash} from client {peer.Id}");

        if (length <= 0 || length > MAX_BUNDLE_SIZE_BYTES)
        {
            Multiplayer.LogWarning($"Invalid model bundle size {length} for characterId {characterId} and SHA256 hash {sha256Hash} from client {peer.Id}");
            return false;
        }

        // The host's client and server share this registry, so the model may have already arrived (potential race condition)
        if (transferReceivers.ContainsKey(sha256Hash) || TryGetModelById(out _, characterId, sha256Hash))
            return false;

        string cachePath = Path.Combine(Multiplayer.ModEntry.Path, USER_MODEL_DIRECTORY, USER_MODEL_CACHE_DIRECTORY);

        // Find an empty filename for the model transfer
        bool foundEmptyFilename = false;
        int filepostfix = 0;

        string filePath = Path.Combine(cachePath, $"{characterId}{USER_MODEL_EXTENSION}");

        if (File.Exists(filePath))
        {
            while (!foundEmptyFilename)
            {
                // Generate a potential filename
                string potentialFilename = $"{characterId}_{filepostfix}{USER_MODEL_EXTENSION}";
                filePath = Path.Combine(cachePath, potentialFilename);
                if (File.Exists(filePath))
                    filepostfix++;
                else
                    foundEmptyFilename = true;
            }
        }

        try
        {
            var transferData = new PlayerModelTransferData(filePath, characterId, sha256Hash, length, peer, false);
            transferReceivers.Add(sha256Hash, transferData);
            return true;
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"Failed to create file stream for model transfer: {ex.Message}");
            transferReceivers.Remove(sha256Hash);
        }

        return false;
    }

    public void ProcessChunk(string sha256Hash, ushort chunkIndex, byte[] chunkData, ITransportPeer fromPeer)
    {
        if (!transferReceivers.TryGetValue(sha256Hash, out var transferData))
        {
            Multiplayer.LogWarning($"Received chunk for unknown model transfer with SHA256 hash {sha256Hash}");
            return;
        }

        if (chunkIndex >= transferData.TotalChunks)
        {
            Multiplayer.LogWarning($"Received chunk index {chunkIndex} exceeds total chunks {transferData.TotalChunks} for characterId {sha256Hash}");
            return;
        }

        if (transferData.HasFailed)
        {
            Multiplayer.LogWarning($"Received chunk for model transfer with SHA256 hash {sha256Hash}, but transfer has already failed");
            transferReceivers.Remove(sha256Hash);
            transferData.Dispose();
            return;
        }

        if (transferData.IsComplete)
        {
            Multiplayer.LogWarning($"Received chunk for model transfer with SHA256 hash {sha256Hash}, but transfer is already complete");
            transferReceivers.Remove(sha256Hash);
            transferData.Dispose();
            return;
        }

        transferData.WriteChunk(chunkData, chunkIndex, fromPeer);
        if (transferData.HasFailed)
        {
            Multiplayer.LogWarning($"Model transfer with SHA256 hash {sha256Hash} has failed during chunk processing");
            transferReceivers.Remove(sha256Hash);
            pendingTransfers.Remove(sha256Hash); // If the server fails to receive the model it can't send it to other players

            transferData.CancelTransfer();
            transferData.Dispose();
            transferData.TryDeleteFile();

            if (preloadInProgress && PendingReceiveCount == 0)
                preloadInProgress = false;
            return;
        }

        if (preloadInProgress)
            preloadReceivedSize += chunkData.Length;

        if (transferData.IsComplete)
        {
            transferReceivers.Remove(sha256Hash);

            Multiplayer.Log($"Completed model transfer for SHA256 hash {sha256Hash}");

            // Check SHA256 hash of the received file
            string receivedFileHash = ComputeFileSha256(transferData.FilePath);
            if (!string.Equals(receivedFileHash, transferData.SHA256Hash, StringComparison.OrdinalIgnoreCase))
            {
                Multiplayer.LogWarning($"SHA256 hash mismatch for received model with characterId {transferData.CharacterId}");
                transferData.Dispose();
                transferData.TryDeleteFile();
            }
            else
            {
                var model = GetModelFromCached(transferData.CharacterId, transferData.SHA256Hash);
                if (model != null)
                {
                    Multiplayer.Log($"Successfully loaded model with characterId {transferData.CharacterId} from transfer");
                    OnModelTransferred?.Invoke(model);

                    if (pendingTransfers.TryGetValue(transferData.SHA256Hash, out var callbacks))
                    {
                        foreach (var (callback, callbackPeer) in callbacks)
                            callback(callbackPeer, transferData.CharacterId, transferData.SHA256Hash, transferData.Length);
                    }
                }
                else
                {
                    Multiplayer.LogWarning($"Failed to load model with characterId {transferData.CharacterId} from transfer");
                    transferData.Dispose();
                    transferData.TryDeleteFile();
                }
            }

            pendingTransfers.Remove(transferData.SHA256Hash);

            transferData.Dispose();
        }

        if (preloadInProgress && PendingReceiveCount == 0)
        {
            Multiplayer.Log($"Preload of models complete");
            preloadInProgress = false;
        }
    }

    public void SendPlayerModel(ITransportPeer peer, Action<ITransportPeer, CommonModelChunkPacket> SenderCallback, string characterId, string sha256Hash)
    {
        if (!TryGetModelById(out var model, characterId, sha256Hash))
        {
            Multiplayer.LogWarning($"Attempted to send player model with characterId {characterId} and SHA256 hash {sha256Hash}, but model was not found.");
            return;
        }
        if (string.IsNullOrEmpty(model.SourcePath) || !File.Exists(model.SourcePath))
        {
            Multiplayer.LogWarning($"Attempted to send player model with characterId {characterId} and SHA256 hash {sha256Hash}, but source file was not found.");
            return;
        }

        var transferData = new PlayerModelTransferData(model.SourcePath, characterId, sha256Hash, (int)new FileInfo(model.SourcePath).Length, peer, true, SenderCallback);
        transferSenders.Add(transferData);

        // Uploads can start in the main menu (during connecting sequence), we need to ensure the coroutine survives scene changes
        // CoroutineManager is stopped at scene change.
        sendCoroutine ??= NetworkLifecycle.Instance.StartCoroutine(SendBatches());
    }

    private IEnumerator SendBatches()
    {
        int senderCtr = 0;
        bool incSenderCtr;
        int sentChunksThisFrame = 0;

        while (transferSenders.Count > 0)
        {
            var transferData = transferSenders[senderCtr];

            incSenderCtr = true;

            Status status = Status.Success;
            while (status == Status.Success && sentChunksThisFrame < CHUNK_RATE_LIMIT)
            {
                if (transferData.HasFailed)
                {
                    Multiplayer.LogWarning($"Model transfer with SHA256 hash {transferData.SHA256Hash} has failed, removing from send queue.");
                    transferSenders.RemoveAt(senderCtr);
                    transferData.Dispose();
                    incSenderCtr = false;
                    break;
                }
                if (transferData.IsComplete)
                {
                    Multiplayer.Log($"Model transfer with SHA256 hash {transferData.SHA256Hash} is complete, removing from send queue.");
                    transferSenders.RemoveAt(senderCtr);
                    transferData.Dispose();
                    incSenderCtr = false;
                    break;
                }
                status = transferData.TrySendNextChunk();
                if (status == Status.Error)
                {
                    Multiplayer.LogWarning($"Failed to read next chunk for model transfer with SHA256 hash {transferData.SHA256Hash}, removing from send queue.");
                    transferSenders.RemoveAt(senderCtr);
                    transferData.Dispose();
                    incSenderCtr = false;
                    break;
                }
                if (status == Status.Success)
                    sentChunksThisFrame++; // chunks may be full or partial
            }

            if (incSenderCtr)
                senderCtr++;

            bool resetSenderCtr = senderCtr >= transferSenders.Count;
            if (resetSenderCtr)
                senderCtr = 0;

            if (resetSenderCtr || sentChunksThisFrame >= CHUNK_RATE_LIMIT)
            {
                sentChunksThisFrame = 0;
                yield return null;
            }
        }

        sendCoroutine = null;
    }

    public void PreloadModels(string[] characterIds, string[] sha256Hashes, long totalSize)
    {
        if (NetworkLifecycle.Instance.Client == null)
        {
            Multiplayer.LogWarning($"Attempted to preload models, but client is not connected.");
            return;
        }

        if (sha256Hashes.Length != characterIds.Length)
            return;

        preloadTotalSize = totalSize;
        preloadReceivedSize = 0;
        preloadInProgress = true;

        for (int i = 0; i < characterIds.Length; i++)
        {
            if (!Multiplayer.PlayerModelRegistry.TryGetModelById(out _, characterIds[i], sha256Hashes[i]))
                NetworkLifecycle.Instance.Client.SendCharacterRequest(characterIds[i], sha256Hashes[i]);
        }
    }

    public void CancelTransfers(ITransportPeer peer)
    {
        if (peer == null)
            return;

        // clean up ongoing receiver transfers
        var transferHashes = transferReceivers
                        .Where(kvp => kvp.Value.Peer == peer)
                        .Select(kvp => kvp.Key)
                        .ToList();

        foreach (var hash in transferHashes)
        {
            var transfer = transferReceivers[hash];
            transferReceivers.Remove(hash);
            pendingTransfers.Remove(hash);
            transfer.CancelTransfer();
        }

        // clean up ongoing sender transfers
        foreach (var transfer in transferSenders)
            if (transfer.Peer == peer)
                transfer.CancelTransfer();

        // clean up pending transfers
        foreach (var list in pendingTransfers.Values)
            list.RemoveAll(item => item.Item2 == peer);
    }
}
