using MultiplayerCharacter.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System;
using UnityEngine;

namespace Multiplayer.Models;

public class PlayerModelRegistry
{
    private const string USER_MODEL_DIRECTORY = "Characters";
    private const string USER_MODEL_EXTENSION = ".char";
    private const string USER_MODEL_CACHE_DIRECTORY = "Cache";

    private readonly HashSet<PlayerModelInfo> baseModels = [];
    private readonly Dictionary<string, PlayerModelInfo> playerModels = new(StringComparer.OrdinalIgnoreCase);

    public PlayerModelInfo DefaultModel;
    public IReadOnlyList<PlayerModelInfo> Models => playerModels.Values.ToList();

    public void Reload()
    {
        baseModels.Clear();
        playerModels.Clear();

        // Set up the default model
        Multiplayer.AssetIndex.defaultModel.TryGetComponent<CharacterMetadata>(out var charMetadata);

        if (charMetadata == null)
            throw new Exception("Default model does not have a CharacterMetadata component!");

        DefaultModel = new PlayerModelInfo(charMetadata.Id, charMetadata.DisplayName, Multiplayer.AssetIndex.defaultModel);

        var defaultAnimator = Multiplayer.AssetIndex.defaultModel.GetComponent<AnimationHandler>()?.animator.runtimeAnimatorController;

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

        // Import user models
        var userModelPath = Path.Combine(Multiplayer.ModEntry.Path, USER_MODEL_DIRECTORY);
        foreach (var modelFile in Directory.EnumerateFiles(userModelPath, $"*{USER_MODEL_EXTENSION}", SearchOption.TopDirectoryOnly))
        {
            var modelFileName = Path.GetFileName(modelFile).ToLowerInvariant();
            Multiplayer.Log($"Loading user model from {modelFile} with bundle name {modelFileName}");
            try
            {
                foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
                {
                    Multiplayer.Log($"Loaded bundle: {bundle.name}");
                }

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
                    Multiplayer.Log($"Bundle {Path.GetFileName(modelFile)} contains asset {assetName}");
                    var asset = userModelBundle.LoadAsset<GameObject>(assetName);
                    if (asset == null)
                        continue;

                    if (!asset.TryGetComponent<CharacterMetadata>(out var userCharMetadata) || userCharMetadata == null)
                    {
                        Multiplayer.LogWarning($"User model {assetName} in {modelFile} does not have a CharacterMetadata component, skipping.");
                        continue;
                    }

                    if (playerModels.ContainsKey(userCharMetadata.Id))
                    {
                        Multiplayer.LogWarning($"User model {assetName} in {modelFile} has a duplicate characterId {userCharMetadata.Id}, skipping.");
                        continue;
                    }

                    // Add default animator controller if the model doesn't have one
                    if (asset.TryGetComponent<AnimationHandler>(out var animHandler) && animHandler.animator != null && animHandler.animator.runtimeAnimatorController == null)
                    {
                        animHandler.animator.runtimeAnimatorController = defaultAnimator;
                    }

                    var modelInfo = new PlayerModelInfo(userCharMetadata.Id, userCharMetadata.DisplayName, asset);
                    Multiplayer.Log($"Loaded user model {userCharMetadata.DisplayName} with characterId {userCharMetadata.Id} from {modelFile}");
                    playerModels.Add(modelInfo.CharacterId, modelInfo);
                }
            }
            catch (Exception ex)
            {
                Multiplayer.LogWarning($"Exception occurred while loading user model from {modelFile}: {ex.Message}");
            }
        }
    }

    public PlayerModelInfo GetModelById(string characterId)
    {
        if (playerModels.TryGetValue(characterId, out var model))
        {
            if (model.Prefab == null)
            {
                Reload();
                if (playerModels.TryGetValue(characterId, out model))
                    return model;
                else
                    return DefaultModel;
            }
            return model;
        }

        Multiplayer.LogWarning($"Model with characterId {characterId} not found, returning default model.");

        if (DefaultModel == null || DefaultModel.Prefab == null)
            Reload();

        return DefaultModel;
    }
}
