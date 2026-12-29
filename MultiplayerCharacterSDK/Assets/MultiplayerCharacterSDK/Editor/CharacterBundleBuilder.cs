using MultiplayerCharacter.Framework;
using MultiplayerCharacterSDK.Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class CharacterBundleBuilder
{
    public const string BUNDLE_EXTENSION = ".char";
    public const string DEFAULT_TARGET_DIRECTORY = "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Derail Valley\\Mods\\Multiplayer\\Characters";

    public const string TEMPLATE_PREFAB_PATH = "Assets/MultiplayerCharacterSDK/Prefabs/TemplateCharacter.prefab";
    public const string DEFAULT_CONTROLLER_PATH = "Assets/MultiplayerCharacterSDK/Animators/DefaultController.controller";

    private static string lastTargetDirectory;

    [MenuItem("Multiplayer SDK/Export All Characters", false, 50)]
    public static void ExportCharacters()
    {
        if (lastTargetDirectory == null)
        {
            string targetDirectory = GetExportDirectory();
            if (string.IsNullOrEmpty(targetDirectory))
                return;
        }

        List<GameObject> prefabsToExport = new List<GameObject>();

        string[] prefabGuids = AssetDatabase.FindAssets("t:Prefab");
        foreach (string guid in prefabGuids)
        {
            string assetPath = AssetDatabase.GUIDToAssetPath(guid);
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);

            if (IsTemplatePrefab(prefab))
                continue;

            if (!ValidatePrefab(prefab))
                continue;

            if (!ValidateAnimator(prefab))
                continue;

            prefabsToExport.Add(prefab);
        }

        if (prefabsToExport.Count == 0)
        {
            Debug.LogWarning("Character export cancelled: No valid character prefabs found in the project.");
            return;
        }

        ExportBundles(lastTargetDirectory, prefabsToExport);
    }

    [MenuItem("Multiplayer SDK/Export Single Character", false, 50)]
    public static void ExportCharacter()
    {
        if (lastTargetDirectory == null)
        {
            string targetDirectory = GetExportDirectory();
            if (string.IsNullOrEmpty(targetDirectory))
                return;
        }

        if (Selection.activeGameObject == null)
        {
            Debug.LogWarning("Character export cancelled: No character prefab selected.");
            return;
        }

        if (!PrefabUtility.IsPartOfPrefabAsset(Selection.activeGameObject))
        {
            Debug.LogWarning("Character export cancelled: Selected object is not a prefab asset.");
            return;
        }

        if (IsTemplatePrefab(Selection.activeGameObject))
        {
            Debug.LogWarning($"Character export cancelled: Selected prefab '{Selection.activeGameObject.name}' is the template prefab and cannot be exported.");
            return;
        }

        if (!ValidatePrefab(Selection.activeGameObject))
        {
            Debug.LogWarning($"Character export cancelled: Selected prefab '{Selection.activeGameObject.name}' is not a valid character prefab.");
            return;
        }

        if (!ValidateAnimator(Selection.activeGameObject))
            return;

        ExportBundles(lastTargetDirectory, new List<GameObject> { Selection.activeGameObject });
    }

    private static bool IsTemplatePrefab(GameObject prefab)
    {
        string assetPath = AssetDatabase.GetAssetPath(prefab);
        return assetPath.Equals(TEMPLATE_PREFAB_PATH, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetExportDirectory()
    {
        string targetDirectory =
            SteamUtils.GetModCharacterFolder() ??
            EditorUtility.SaveFolderPanel("Select Character Folder (Multiplayer Mod)", DEFAULT_TARGET_DIRECTORY, "");
        if (string.IsNullOrEmpty(targetDirectory))
        {
            Debug.LogWarning("Character export cancelled: No target directory selected.");
            return null;
        }
        lastTargetDirectory = targetDirectory;

        return targetDirectory;
    }

    private static bool ValidatePrefab(GameObject prefab)
    {
        if (prefab == null)
            return false;

        if (!prefab.TryGetComponent<CharacterMetadata>(out var metaData))
            return false;

        if (string.IsNullOrEmpty(metaData.DisplayName) || metaData.DisplayName.Trim().Length == 0)
        {
            Debug.LogWarning($"Character export skipped: Prefab '{prefab.name}' has no Display Name set in Character Meta Data.");
            return false;
        }

        if (string.IsNullOrEmpty(metaData.Id) || metaData.Id.Trim().Length == 0)
        {
            Debug.LogWarning($"Character export skipped: Prefab '{prefab.name}' has no Id set in Character Meta Data.");
            return false;
        }

        return true;
    }

    private static bool ValidateAnimator(GameObject prefab)
    {
        if (!prefab.TryGetComponent<AnimationHandler>(out var animationHandler))
        {
            Debug.LogWarning($"Character export skipped: Prefab '{prefab.name}' has no Animation Handler component.");
            return false;
        }

        var animator = animationHandler.animator;
        if (animator == null)
            return true; // Use default controller (applied when the prefab is instantiated)

        // Ensure the Animator has a valid Humanoid Avatar assigned
        if (animator.avatar == null || !animator.avatar.isValid || !animator.avatar.isHuman)
        {
            Debug.LogWarning($"Character export skipped: '{prefab.name}' Animator Avatar must be configured as a valid Humanoid rig.");
            return false;
        }

        // Check if default controller is being used
        string controllerPath = AssetDatabase.GetAssetPath(animator.runtimeAnimatorController);
        if (!controllerPath.StartsWith(DEFAULT_CONTROLLER_PATH, StringComparison.OrdinalIgnoreCase))
        {
            // Check animator implements required parameters
            string[] requiredParameters =
                {
                "Vertical",
                "Horizontal",
                "Jump",
                "Crouch",
                "Sit",
                "Swim",
                "SitHeight"
            };
            AnimatorControllerParameterType[] requiredParamTypes =
            {
                AnimatorControllerParameterType.Float,
                AnimatorControllerParameterType.Float,
                AnimatorControllerParameterType.Bool,
                AnimatorControllerParameterType.Bool,
                AnimatorControllerParameterType.Bool,
                AnimatorControllerParameterType.Bool,
                AnimatorControllerParameterType.Float
            };

            if (animator.runtimeAnimatorController is UnityEditor.Animations.AnimatorController editorController)
            {
                for (int i = 0; i < requiredParameters.Length; i++)
                {
                    string param = requiredParameters[i];
                    AnimatorControllerParameterType paramType = requiredParamTypes[i];

                    if (!editorController.parameters.Any(p => p.name == param && p.type == paramType))
                    {
                        Debug.LogWarning($"Character export skipped: '{prefab.name}' Animator is missing required parameter '{param}' of type '{paramType}'.");
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static void ExportBundles(string targetDirectory, List<GameObject> prefabs)
    {
        var strippedPrefabs = new Dictionary<string, RuntimeAnimatorController>();

        // Force project settings before exporting characters
        SDKProjectConfigurator.ConfigureProjectSettings();

        string tempDir = FileUtil.GetUniqueTempPathInProject();

        try
        {
            Directory.CreateDirectory(tempDir);

            foreach (GameObject prefab in prefabs)
            {
                CharacterMetadata metaData = prefab.GetComponent<CharacterMetadata>();
                string prefabPath = AssetDatabase.GetAssetPath(prefab);
                string fileName = $"{metaData.Id.ToLowerInvariant()}{BUNDLE_EXTENSION}";

                // Open prefab and strip default runtimeAnimatorController if used
                GameObject prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
                try
                {
                    AnimationHandler handler = prefabRoot.GetComponent<AnimationHandler>();
                    Animator animator = handler != null ? handler.animator : prefabRoot.GetComponentInChildren<Animator>(true);

                    if (animator != null && animator.runtimeAnimatorController != null)
                    {
                        string controllerPath = AssetDatabase.GetAssetPath(animator.runtimeAnimatorController);
                        if (controllerPath.Equals(DEFAULT_CONTROLLER_PATH, StringComparison.OrdinalIgnoreCase))
                        {
                            strippedPrefabs[prefabPath] = animator.runtimeAnimatorController;
                            animator.runtimeAnimatorController = null;
                            PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
                        }
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(prefabRoot);
                }

                // Build the asset bundle for the prefab
                AssetBundleBuild buildMap = new AssetBundleBuild
                {
                    assetBundleName = fileName,
                    assetNames = new[] { prefabPath }
                };

                BuildPipeline.BuildAssetBundles(
                    tempDir,
                    new[] { buildMap },
                    BuildAssetBundleOptions.ChunkBasedCompression,
                    BuildTarget.StandaloneWindows64
                );

                File.Copy(Path.Combine(tempDir, fileName), Path.Combine(targetDirectory, fileName), true);
                Debug.Log($"Character '{metaData.DisplayName}' exported to '{targetDirectory}'.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"Character export failed: {ex.Message}");
        }
        finally
        {
            // Restore stripped default controllers back onto the prefabs
            foreach (var kvp in strippedPrefabs)
            {
                GameObject prefabRoot = PrefabUtility.LoadPrefabContents(kvp.Key);
                try
                {
                    AnimationHandler handler = prefabRoot.GetComponent<AnimationHandler>();
                    Animator animator = handler != null ? handler.animator : prefabRoot.GetComponentInChildren<Animator>(true);
                    if (animator != null)
                    {
                        animator.runtimeAnimatorController = kvp.Value;
                        PrefabUtility.SaveAsPrefabAsset(prefabRoot, kvp.Key);
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(prefabRoot);
                }
            }

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

}
