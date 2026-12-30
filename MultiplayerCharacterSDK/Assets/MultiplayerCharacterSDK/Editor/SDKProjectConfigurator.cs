using System.Linq;
using UnityEditor;
using UnityEngine;

[InitializeOnLoad]
public class SDKProjectConfigurator
{
    static SDKProjectConfigurator()
    {
        EditorApplication.delayCall += ConfigureProjectSettings;
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
    }

    public static void ConfigureProjectSettings()
    {
        bool changed = false;

        // Force build target to Windows 64-bit if not already set
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
        {
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64);
            changed = true;
        }

        // Force VR support and required SDKs (Oculus and OpenVR)
#pragma warning disable CS0618
        if (!PlayerSettings.virtualRealitySupported)
        {
            PlayerSettings.SetVirtualRealitySupported(BuildTargetGroup.Standalone, true);
            changed = true;
        }

        string[] desiredSDKs = new[] { "Oculus", "OpenVR" };
        string[] currentSDKs = PlayerSettings.GetVirtualRealitySDKs(BuildTargetGroup.Standalone);
        if (!currentSDKs.SequenceEqual(desiredSDKs))
        {
            PlayerSettings.SetVirtualRealitySDKs(BuildTargetGroup.Standalone, desiredSDKs);
            changed = true;
        }
#pragma warning restore CS0618

        if (PlayerSettings.stereoRenderingPath != StereoRenderingPath.SinglePass)
        {
            PlayerSettings.stereoRenderingPath = StereoRenderingPath.SinglePass;
            changed = true;
        }

        // Set VR settings for Oculus (shared depth buffer and dash support)
        UnityEngine.Object playerSettingsAsset = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0];
        SerializedObject serializedSettings = new SerializedObject(playerSettingsAsset);

        SerializedProperty sharedDepth = serializedSettings.FindProperty("vrSettings.oculus.sharedDepthBuffer");
        SerializedProperty dashSupport = serializedSettings.FindProperty("vrSettings.oculus.dashSupport");

        if (sharedDepth != null && !sharedDepth.boolValue)
        {
            sharedDepth.boolValue = true;
            changed = true;
        }

        if (dashSupport != null && !dashSupport.boolValue)
        {
            dashSupport.boolValue = true;
            changed = true;
        }


        // Configure colour space
        if (PlayerSettings.colorSpace != ColorSpace.Linear)
        {
            PlayerSettings.colorSpace = ColorSpace.Linear;
            changed = true;
        }

        if (!PlayerSettings.gpuSkinning)
        {
            PlayerSettings.gpuSkinning = true;
            changed = true;
        }

        if (changed)
        {
            Debug.Log("[Multiplayer SDK] Project settings updated to match game requirements.");
            serializedSettings.ApplyModifiedProperties();
        }
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        // When returning to Edit Mode after testing in Play Mode, force Unity 2019.4
        // to re-register [AddComponentMenu] entries from MultiplayerCharacter.dll
        if (state == PlayModeStateChange.EnteredEditMode)
        {
            string[] dllGuids = AssetDatabase.FindAssets("MultiplayerCharacter");
            foreach (string guid in dllGuids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(".dll", System.StringComparison.OrdinalIgnoreCase))
                {
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                }
            }
        }
    }
}
