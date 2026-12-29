using UnityEngine;

namespace Multiplayer.Models;

public class PlayerModelInfo
{
    public readonly string CharacterId;
    public readonly string DisplayName;
    public readonly GameObject Prefab;
    public readonly string SourcePath;
    public readonly string SHA256Hash;

    public PlayerModelInfo(string characterId, string displayName, GameObject prefab, string sourcePath = null, string sha256Hash = null)
    {
        CharacterId = characterId;
        DisplayName = displayName;
        SourcePath = sourcePath;
        Prefab = prefab;
        SHA256Hash = sha256Hash;

        GameObject.DontDestroyOnLoad(Prefab);
    }
}
