using MultiplayerCharacter.Framework;
using MultiplayerCharacterSDK.Editor;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class CharacterBundleBuilder
{
    public const string BUNDLE_EXTENSION = ".char";
    public const string DEFAULT_TARGET_DIRECTORY = "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Derail Valley\\Mods\\Multiplayer\\Characters";

    private const string TEMPLATE_PREFAB_PATH = "Assets/MultiplayerCharacterSDK/Prefabs/TemplateCharacter.prefab";
    private const string DEFAULT_CONTROLLER_PATH = "Assets/MultiplayerCharacterSDK/Animators/DefaultController";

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

            if (ValidatePrefab(prefab))
            {
                prefabsToExport.Add(prefab);
            }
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

        if (!prefab.TryGetComponent<AnimationHandler>(out var animationHandler))
        {
            Debug.LogWarning($"Character export skipped: Prefab '{prefab.name}' has no Animation Handler component.");
            return false;
        }

        // TODO: this check may not be required, the default should be used as a fallback
        //if (animationHandler.animator == null)
        //{
        //    Debug.LogWarning($"Character export skipped: Prefab '{prefab.name}' an Animator component has not been assigned to Animation Handler.");
        //    return false;
        //}

        // Ensure the Animator has a valid Humanoid Avatar assigned
        if (animationHandler.animator.avatar == null || !animationHandler.animator.avatar.isValid || !animationHandler.animator.avatar.isHuman)
        {
            Debug.LogWarning($"Character export skipped: '{prefab.name}' Animator Avatar must be configured as a valid Humanoid rig.");
            return false;
        }

        return true;
    }

    private static void ExportBundles(string targetDirectory, List<GameObject> prefabs)
    {
        string fileName;

        string tempDir = FileUtil.GetUniqueTempPathInProject();
        try
        {
            Directory.CreateDirectory(tempDir);
            Debug.Log($"Temporary directory created at '{tempDir}' for character bundle export.");

            foreach (GameObject prefab in prefabs)
            {
                CharacterMetadata metaData = prefab.GetComponent<CharacterMetadata>();
                fileName = $"{metaData.Id}{BUNDLE_EXTENSION}";

                AssetBundleBuild buildMap = new AssetBundleBuild
                {
                    assetBundleName = fileName,
                    assetNames = new[] { AssetDatabase.GetAssetPath(prefab) }
                };

                BuildPipeline.BuildAssetBundles(tempDir, new[] { buildMap }, BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64);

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
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
