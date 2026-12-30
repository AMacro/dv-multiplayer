using MultiplayerCharacter.Framework;
using MultiplayerCharacter.Physics;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

public class NewCharacterInstantiator : EditorWindow
{
    private const string DEFAULT_PREFAB_CREATE_PATH = "/Character Prefabs";
    private const string TEMPLATE_MODEL_PLACEHOLDER = "<Replace With Your Model>";
    private static string lastCreatePath = null;

    private string displayName = "";
    private string rawId = "";
    private bool autoGenerateId = true;
    private GameObject characterModel;
    private string licenseFilePath;

    [MenuItem("Multiplayer SDK/New Character", false, 100)]
    private static void CreateNewCharacter()
    {
        NewCharacterInstantiator window = GetWindow<NewCharacterInstantiator>(true, "Create New Character", true);
        window.minSize = new Vector2(300, 320);
        window.maxSize = new Vector2(680, 620);

        window.ShowModalUtility();
    }

    private void OnGUI()
    {
        GUILayout.Space(10);

        // Track changes to Display Name so we can auto-fill Character ID until the user edits ID manually
        EditorGUI.BeginChangeCheck();
        displayName = EditorGUILayout.TextField("Character Name:", displayName);

        EditorGUILayout.HelpBox
        (
            "Display name / name shown in the character selector.",
            MessageType.Info
        );

        if (EditorGUI.EndChangeCheck() && autoGenerateId)
        {
            rawId = displayName;
        }

        // Character ID field
        EditorGUI.BeginChangeCheck();
        rawId = EditorGUILayout.TextField("Character ID:", rawId);

        EditorGUILayout.HelpBox
        (
            "Character ID must be unique across all characters.\n" +
            "Tip: Prefix with your name (e.g. 'yourname_driver') to avoid conflicts.",
            MessageType.Info
        );

        if (EditorGUI.EndChangeCheck())
        {
            // Once the modder types directly into Character ID, stop auto-overwriting it
            autoGenerateId = false;
        }

        string sanitisedId = CharacterMetadataEditor.SanitizeCharacterId(rawId);

        // Live preview of the sanitized ID & output filenames
        EditorGUILayout.LabelField("Sanitised ID:", string.IsNullOrEmpty(sanitisedId) ? "(invalid)" : sanitisedId, EditorStyles.miniLabel);
        EditorGUILayout.LabelField("Output Files:", string.IsNullOrEmpty(sanitisedId) ? "-" : $"{sanitisedId}.prefab  →  {sanitisedId}.char", EditorStyles.miniLabel);

        GUILayout.Space(8);

        EditorGUILayout.LabelField("Optional Setup", EditorStyles.boldLabel);

        EditorGUI.BeginChangeCheck();
        // Pre-imported character model (FBX or Prefab asset)
        GameObject pickedObject = (GameObject)EditorGUILayout.ObjectField
        (
            "Character Model",
            characterModel,
            typeof(GameObject),
            false
        );

        if (EditorGUI.EndChangeCheck())
        {
            // Allow clearing the field (null) or verify it is a Model asset
            if (pickedObject == null)
            {
                characterModel = null;
            }
            else if (PrefabUtility.GetPrefabAssetType(pickedObject) == PrefabAssetType.Model && HasValidGeometry(pickedObject))
            {
                characterModel = pickedObject;
            }
            else
            {
                //Debug.Log($"Picked Object is {PrefabUtility.GetPrefabAssetType(pickedObject)}");
                EditorUtility.DisplayDialog
                (
                    "Invalid Asset Type",
                    $"'{pickedObject.name}' is not an imported 3D model (FBX, OBJ, Blend, etc.). Please select a 3D model file.",
                    "OK"
                );
            }
        }

        // License file picker (.txt, .md, .pdf)
        EditorGUILayout.BeginHorizontal();
        {
            string licenseLabel = string.IsNullOrEmpty(licenseFilePath) ? "None" : Path.GetFileName(licenseFilePath);
            EditorGUILayout.LabelField($"License File ({CharacterMetadataEditor.MAX_LIC_SIZE_MB}MB Max)", licenseLabel);

            if (GUILayout.Button("Browse...", GUILayout.Width(75)))
            {
                string picked = EditorUtility.OpenFilePanel("Select License File", Application.dataPath, string.Join(",", CharacterMetadata.ALLOWED_LIC_EXTENSIONS));
                if (!string.IsNullOrEmpty(picked))
                {
                    if (new FileInfo(picked).Length <= CharacterMetadataEditor.MAX_LIC_SIZE_BYTES)
                        licenseFilePath = picked;
                    else
                        EditorUtility.DisplayDialog("File Too Large", $"License files must be no larger than {CharacterMetadataEditor.MAX_LIC_SIZE_MB}MB.", "OK");
                }
            }

            if (!string.IsNullOrEmpty(licenseFilePath) && GUILayout.Button("X", GUILayout.Width(24)))
            {
                licenseFilePath = null;
            }
        }
        EditorGUILayout.EndHorizontal();

        GUILayout.FlexibleSpace();

        bool isValid = !string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrEmpty(sanitisedId);
        bool isUnique = CharacterMetadataEditor.CheckIdUnique(sanitisedId);
        isValid &= isUnique;

        if (!isUnique && !string.IsNullOrEmpty(sanitisedId))
        {
            EditorGUILayout.HelpBox
            (
                "Character ID has been used, please choose a unique ID.",
                MessageType.Error
            );
        }

        EditorGUI.BeginDisabledGroup(!isValid);
        if (GUILayout.Button("Choose Folder & Create Prefab", GUILayout.Height(30)))
        {
            CreatePrefab(displayName.Trim(), sanitisedId, licenseFilePath, characterModel);
        }
        EditorGUI.EndDisabledGroup();

        GUILayout.Space(8);
    }

    private void CreatePrefab(string displayName, string sanitisedId, string licensePath, GameObject characterModel)
    {
        //Debug.Log($"CreatePrefab({displayName}, {sanitisedId}) lastCreatePath: {lastCreatePath}");

        string defaultPath = Path.Combine(Application.dataPath, DEFAULT_PREFAB_CREATE_PATH);
        if (!Directory.Exists(defaultPath))
            defaultPath = Path.Combine(Application.dataPath);

        string startPath =
            lastCreatePath != null && Directory.Exists(lastCreatePath) ?
            lastCreatePath :
            defaultPath;

        //Debug.Log($"CreatePrefab({displayName}, {sanitisedId}) start path: {startPath}");

        string destinationFolder = EditorUtility.SaveFolderPanel("Select a Folder Inside Assets/", startPath, "");

        lastCreatePath = destinationFolder;

        string relativePath = FileUtil.GetProjectRelativePath(destinationFolder);
        if (string.IsNullOrEmpty(relativePath) || !relativePath.StartsWith("Assets", System.StringComparison.InvariantCultureIgnoreCase))
        {
            EditorUtility.DisplayDialog("Invalid Folder", "Please select a folder within this project's 'Assets' directory.", "OK");
            return;
        }

        string targetPrefabPath = $"{relativePath}/{sanitisedId}.prefab";
        if (File.Exists(targetPrefabPath))
        {
            EditorUtility.DisplayDialog("Already Exists", "A prefab already exists with the same name. Choose a different character ID and try again.", "OK");
            return;
        }

        if (!AssetDatabase.CopyAsset(CharacterBundleBuilder.TEMPLATE_PREFAB_PATH, targetPrefabPath))
        {
            EditorUtility.DisplayDialog("Error", $"Failed to copy template prefab from '{CharacterBundleBuilder.TEMPLATE_PREFAB_PATH}'.", "OK");
            return;
        }

        // Set character metadata
        GameObject prefabRoot = PrefabUtility.LoadPrefabContents(targetPrefabPath);
        try
        {
            // Setup base data
            if (prefabRoot.TryGetComponent<CharacterMetadata>(out var metaData))
            {
                metaData.DisplayName = displayName;
                metaData.Id = sanitisedId;

            }

            // Import license file
            if (!string.IsNullOrEmpty(licensePath))
            {
                SerializedObject metadataSO = new SerializedObject(metaData);
                CharacterMetadataEditor.ImportLicense(metadataSO, licensePath);
            }

            // Import and config model
            if (characterModel != null)
            {
                GameObject modelInstance = (GameObject)PrefabUtility.InstantiatePrefab(characterModel, prefabRoot.transform);
                modelInstance.transform.localPosition = Vector3.zero;
                modelInstance.transform.localRotation = Quaternion.identity;

                if (!modelInstance.TryGetComponent<Animator>(out var animator))
                    animator = modelInstance.AddComponent<Animator>();

                RuntimeAnimatorController defaultController = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(CharacterBundleBuilder.DEFAULT_CONTROLLER_PATH);
                animator.runtimeAnimatorController = defaultController;
                animator.applyRootMotion = false;
                animator.updateMode = AnimatorUpdateMode.Normal;
                animator.cullingMode = AnimatorCullingMode.CullCompletely;

                if (prefabRoot.TryGetComponent<AnimationHandler>(out var animHandler))
                {
                    animHandler.animator = animator;
                }

                var placeholder = prefabRoot.transform.Find(TEMPLATE_MODEL_PLACEHOLDER);
                if (placeholder != null)
                    DestroyImmediate(placeholder.gameObject);
            }

            PrefabUtility.SaveAsPrefabAsset(prefabRoot, targetPrefabPath);
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(prefabRoot);
        }

        AssetDatabase.Refresh();

        GameObject createdPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(targetPrefabPath);
        Selection.activeObject = createdPrefab;
        EditorGUIUtility.PingObject(createdPrefab);
        AssetDatabase.OpenAsset(createdPrefab);

        Close();
    }

    private static bool HasValidGeometry(GameObject modelAsset)
    {
        foreach (var smr in modelAsset.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (smr.sharedMesh != null && smr.sharedMesh.vertexCount > 0)
                return true;
        }

        foreach (var mf in modelAsset.GetComponentsInChildren<MeshFilter>(true))
        {
            if (mf.sharedMesh != null && mf.sharedMesh.vertexCount > 0)
                return true;
        }

        return false;
    }
}
