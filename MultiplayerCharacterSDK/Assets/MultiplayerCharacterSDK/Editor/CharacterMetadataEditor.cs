using MultiplayerCharacter.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling.Memory.Experimental;

[CustomEditor(typeof(CharacterMetadata))]
public class CharacterMetadataEditor : Editor
{
    private const float EYE_LEVEL_HEIGHT = 1.62f;
    private const float MAX_HEAD_HEIGHT = 1.75f;
    private const float RULER_X_OFFSET = 0.55f;

    public const float MAX_LIC_SIZE_MB = 1;
    public const float MAX_LIC_SIZE_BYTES = MAX_LIC_SIZE_MB * (1024 * 1024);
    private const string PROP_ID = "Id";
    private const string PROP_DISPLAY_NAME = "DisplayName";
    private const string PROP_LIC_EXT = "licenseExtension";
    private const string PROP_LIC_B64 = "isBase64License";
    private const string PROP_LIC_DATA = "licenseData";

    private static GUIStyle _labelStyle;
    private static GUIStyle LabelStyle
    {
        get
        {
            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 11,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleLeft
                };
                _labelStyle.normal.textColor = Color.white;
            }
            return _labelStyle;
        }
    }

    private bool isShowingDialogue = false;

    public override void OnInspectorGUI()
    {
        CharacterMetadata metadata = (CharacterMetadata)target;
        var tempId = metadata.Id;

        serializedObject.Update();

        SerializedProperty idProp = serializedObject.FindProperty(PROP_ID);
        SerializedProperty displayNameProp = serializedObject.FindProperty(PROP_DISPLAY_NAME);

        EditorGUI.BeginChangeCheck();
        //DrawDefaultInspector();
        string newId = EditorGUILayout.DelayedTextField
        (
            new GUIContent(ObjectNames.NicifyVariableName(idProp.name)),
            idProp.stringValue
        );
        if (EditorGUI.EndChangeCheck())
        {
            string sanitizedId = SanitizeCharacterId(newId);

            if (!CheckIdUnique(sanitizedId, metadata.gameObject))
            {
                GUIUtility.keyboardControl = 0;

                if (!isShowingDialogue)
                {
                    isShowingDialogue = true;
                    EditorApplication.delayCall += () =>
                    {
                        try
                        {
                            EditorUtility.DisplayDialog("Duplicate ID", $"The character ID {sanitizedId} is being used by another character, please use a unique ID.", "OK");
                        }
                        finally
                        {
                            isShowingDialogue = false;
                        }
                    };
                }
            }
            else
            {
                idProp.stringValue = sanitizedId;
            }
        }

        DrawPropertiesExcluding(serializedObject, "m_Script", PROP_ID);

        serializedObject.ApplyModifiedProperties();

        EditorGUILayout.Space(10);

        EditorGUILayout.Toggle("Has License File", metadata.HasLicense);

        EditorGUILayout.Space(5);

        EditorGUILayout.BeginHorizontal();
        {
            string importLabel = metadata.HasLicense ? "Update License..." : "Import License...";
            if (GUILayout.Button(importLabel))
            {
                string filePath = EditorUtility.OpenFilePanel("Select License File", Application.dataPath, string.Join(",", CharacterMetadata.ALLOWED_LIC_EXTENSIONS));
                if (!string.IsNullOrEmpty(filePath))
                {
                    ImportLicense(serializedObject, filePath);
                }
            }

            EditorGUI.BeginDisabledGroup(!metadata.HasLicense);
            if (GUILayout.Button("View License"))
            {
                PreviewLicense(metadata);
            }

            if (GUILayout.Button("Clear License"))
            {
                ClearLicense(serializedObject);
            }
            EditorGUI.EndDisabledGroup();
        }
        EditorGUILayout.EndHorizontal();
    }

    private void OnValidate()
    {
        CharacterMetadata metadata = (CharacterMetadata)target;
        metadata.Id = SanitizeCharacterId(metadata.Id);
    }

    private void OnSceneGUI()
    {
        CharacterMetadata metadata = (CharacterMetadata)target;

        if (metadata == null)
            return;

        //    Transforms all 'Handles' drawing calls from local character coordinates
        //    (0,0,0 = character's root feet) into world space automatically.
        Matrix4x4 previousMatrix = Handles.matrix;
        Handles.matrix = metadata.transform.localToWorldMatrix;

        // Draw floor disc and cross
        Handles.color = Color.cyan;
        Handles.DrawWireDisc(Vector3.zero, Vector3.up, 0.5f);
        Handles.DrawLine(new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f));
        Handles.DrawLine(new Vector3(0f, 0f, -0.5f), new Vector3(0f, 0f, 0.5f));

        //Draw vertical rulers
        Handles.color = Color.white;
        Handles.DrawAAPolyLine
        (
            100f,
            new Vector3(RULER_X_OFFSET, 0f, 0f),
            new Vector3(RULER_X_OFFSET, MAX_HEAD_HEIGHT, 0f)
        );

        Handles.color = Color.yellow;
        for (float h = 0f; h <= MAX_HEAD_HEIGHT + 0.001f; h += 0.25f)
        {
            Handles.DrawAAPolyLine
            (
                2f,
                new Vector3(RULER_X_OFFSET, h, 0f),
                new Vector3(RULER_X_OFFSET - 0.06f, h, 0f)
            );
            Handles.Label(new Vector3(RULER_X_OFFSET + 0.05f, h, 0f), $"{h:0.00}m", LabelStyle);
        }

        DrawHeightGuide(EYE_LEVEL_HEIGHT, Color.green, "Recommended Eye Level / Pupils (1.62m)");
        DrawHeightGuide(MAX_HEAD_HEIGHT, new Color(0.5f, 0.85f, 1f), "Recommended Head Height (1.75m)");

        // Restore the previous matrix to avoid affecting other scene drawing
        Handles.matrix = previousMatrix;
    }

    private static void DrawHeightGuide(float height, Color color, string labelText)
    {
        Handles.color = color;
        // Draw a 3px horizontal crossbar across the character
        Handles.DrawAAPolyLine
        (
            3f,
            new Vector3(-0.45f, height, 0f),
            new Vector3(0.45f, height, 0f)
        );
        // Place the callout badge on the left side (opposite the vertical ruler)
        Handles.Label(new Vector3(-0.48f, height, 0f), labelText, LabelStyle);
    }

    public static void ImportLicense(SerializedObject so, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        string ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (!CharacterMetadata.ALLOWED_LIC_EXTENSIONS.Any(e => e == ext))
        {
            EditorUtility.DisplayDialog("Invalid File Type", $"Only files of type {string.Join(", ", CharacterMetadata.ALLOWED_LIC_EXTENSIONS)} are allowed.", "OK");
            return;
        }

        if (new FileInfo(path)?.Length > MAX_LIC_SIZE_BYTES)
        {
            EditorUtility.DisplayDialog("File Too Large", $"License files must be no larger than {MAX_LIC_SIZE_MB}MB.", "OK");
            return;
        }

        so.Update();
        so.FindProperty(PROP_LIC_EXT).stringValue = ext;

        if (ext == "pdf")
        {
            byte[] bytes = File.ReadAllBytes(path);
            so.FindProperty(PROP_LIC_B64).boolValue = true;
            so.FindProperty(PROP_LIC_DATA).stringValue = System.Convert.ToBase64String(bytes);
        }
        else
        {
            string data = File.ReadAllText(path, System.Text.Encoding.UTF8);
            so.FindProperty(PROP_LIC_B64).boolValue = false;
            so.FindProperty(PROP_LIC_DATA).stringValue = data;
        }

        so.ApplyModifiedProperties();
    }

    private static void ClearLicense(SerializedObject so)
    {
        so.Update();
        so.FindProperty(PROP_LIC_EXT).stringValue = string.Empty;
        so.FindProperty(PROP_LIC_B64).boolValue = false;
        so.FindProperty(PROP_LIC_DATA).stringValue = string.Empty;
        so.ApplyModifiedProperties();
    }

    private static void PreviewLicense(CharacterMetadata metadata)
    {
        if (!metadata.HasLicense)
            return;

        string safeId = string.IsNullOrWhiteSpace(metadata.Id) ? "preview" : metadata.Id;
        string tempPath = Path.Combine(Path.GetTempPath(), $"{safeId}-license.{metadata.LicenseExtension}");

        if (metadata.ExportLicense(tempPath))
            Application.OpenURL("file:///" + tempPath.Replace("\\", "/"));
    }

    public static string SanitizeCharacterId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string cleaned = input.Trim().Replace(' ', '_');
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"[^a-zA-Z0-9_-]", "");
        return cleaned;
    }

    private static bool CheckIdUnique(string id, GameObject prefabToIgnore = null)
    {
        //Debug.Log($"Checking uniqueness of ID: {id} (ignoring prefab: {prefabToIgnore?.name ?? "none"})");
        string ignoredAssetPath = GetPrefabAssetPath(prefabToIgnore);
        //Debug.Log($"Ignored Asset Path: {ignoredAssetPath}");

        string[] guids = AssetDatabase.FindAssets("t:Prefab");
        foreach (string guid in guids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (path == ignoredAssetPath)
            {
                //Debug.Log($"Ignoring prefab at path: {path}");
                continue;
            }
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab != null && prefab != prefabToIgnore)
            {
                if (!prefab.TryGetComponent<CharacterMetadata>(out var metadata))
                    continue;
                if (metadata.Id.Equals(id, StringComparison.InvariantCultureIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    public static bool CheckIdUnique(string sanitisedId)
    {
        return CheckIdUnique(sanitisedId, null);
    }

    private static string GetPrefabAssetPath(GameObject obj)
    {
        if (obj == null)
            return null;

        // Editing inside Prefab Stage (Isolation Mode)
        var prefabStage = UnityEditor.Experimental.SceneManagement.PrefabStageUtility.GetPrefabStage(obj);
        //Debug.Log($"Prefab Stage: {prefabStage?.prefabAssetPath ?? "null"}");
        if (prefabStage != null)
            return prefabStage.prefabAssetPath;

        // Selecting the Prefab Asset directly in the Project window
        //Debug.Log($"Is Part of Prefab Asset: {PrefabUtility.IsPartOfPrefabAsset(obj)}");
        if (PrefabUtility.IsPartOfPrefabAsset(obj))
            return AssetDatabase.GetAssetPath(obj);

        // Selecting a Prefab Instance inside a Scene
        //Debug.Log($"Is Part of Prefab Instance: {PrefabUtility.IsPartOfPrefabInstance(obj)}");
        if (PrefabUtility.IsPartOfPrefabInstance(obj))
            return PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(obj);

        return null;
    }
}
