using Microsoft.Win32;
using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace MultiplayerCharacterSDK.Editor
{
    public static class SteamUtils
    {
        static readonly string[] steamRegKeys = { "SOFTWARE\\WOW6432Node\\Valve\\Steam", "SOFTWARE\\Valve\\Steam" };
        const string LIBRARY_PATH = "steamapps/libraryfolders.vdf";
        const string GAME_NAME = "Derail Valley";
        const string MOD_FOLDER = "Mods/Multiplayer";
        const string CHARACTER_FOLDER = "Characters";

        public static string GetModCharacterFolder()
        {
            string steamPath = GetSteamPath();
            if (string.IsNullOrEmpty(steamPath) || !Directory.Exists(steamPath))
                return null;

            string gamePath = GetGamePath(steamPath);
            if (string.IsNullOrEmpty(gamePath) || !Directory.Exists(gamePath))
                return null;

            string modPath = Path.Combine(gamePath, MOD_FOLDER);
            if (!Directory.Exists(modPath))
                return null;

            string characterFolderPath = Path.Combine(modPath, CHARACTER_FOLDER);
            if (!Directory.Exists(characterFolderPath))
            {
                try
                {
                    Directory.CreateDirectory(characterFolderPath);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Failed to create character folder: {ex.Message}");
                    return null;
                }
            }

            return characterFolderPath;
        }

        private static string GetSteamPath()
        {
            foreach (string key in steamRegKeys)
            {
                using (RegistryKey registryKey = Registry.LocalMachine.OpenSubKey(key))
                {
                    if (registryKey != null)
                    {
                        object installPath = registryKey.GetValue("InstallPath");
                        if (installPath != null)
                            return installPath.ToString();
                    }
                }
            }
            return null;
        }

        private static string GetGamePath(string steamInstallPath)
        {
            string vdfPath = Path.Combine(steamInstallPath, LIBRARY_PATH);

            if (string.IsNullOrEmpty(steamInstallPath) || !File.Exists(vdfPath))
                return null;

            string data = File.ReadAllText(vdfPath);
            if (data == null)
                return null;

            Regex regex = new Regex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var matches = regex.Matches(data);

            foreach (Match match in matches)
            {
                string path = match.Groups[1].Value.Replace(@"\\", @"\");
                string gamePath = Path.Combine(path, "steamapps", "common", GAME_NAME);

                if (Directory.Exists(gamePath))
                {
                    Debug.Log($"Found game path: {gamePath}");
                    return gamePath;
                }
            }

            return null;
        }
    }
}
