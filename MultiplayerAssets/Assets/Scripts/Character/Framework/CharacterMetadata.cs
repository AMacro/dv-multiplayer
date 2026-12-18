using UnityEngine;

namespace MultiplayerCharacter.Framework
{
    [AddComponentMenu("Multiplayer/Framework/Character Metadata", 0)]
    public class CharacterMetadata : MonoBehaviour
    {
        [SerializeField]
        public string Id;
        [SerializeField]
        public string DisplayName;
    }
}
