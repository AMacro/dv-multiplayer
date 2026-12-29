using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace MultiplayerCharacter.Framework
{
    [AddComponentMenu("Multiplayer/Framework/Character Metadata", 0)]
    public class CharacterMetadata : MonoBehaviour
    {
        public static readonly string[] ALLOWED_LIC_EXTENSIONS = { "txt", "md", "pdf" };

        [SerializeField]
        public string Id;
        [SerializeField]
        public string DisplayName;

        [Header("License Information (Optional)")]
        [SerializeField]
        [HideInInspector]
        private string licenseExtension;
        [SerializeField]
        [HideInInspector]
        private bool isBase64License;
        [SerializeField]
        [HideInInspector]
        private string licenseData;

        public string LicenseExtension => licenseExtension;
        public bool IsBase64License => isBase64License;
        public string LicenseData => licenseData;

        public bool HasLicense => !string.IsNullOrEmpty(licenseData) && !string.IsNullOrEmpty(licenseExtension);

        public bool ExportLicense(string path)
        {
            if (!HasLicense || !ALLOWED_LIC_EXTENSIONS.Any(e => e == LicenseExtension))
                return false;

            try
            {
                if (IsBase64License)
                    File.WriteAllBytes(path, System.Convert.FromBase64String(LicenseData));
                else
                    File.WriteAllText(path, LicenseData, System.Text.Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Debug.LogError($"Failed to export license to {path}: {ex.Message}");
                return false;
            }

            return true;
        }
    }
}
