using UnityEditor;
using UnityEngine;

public static class MultiplayerMenuOrder
{
    // Registers the submenu priorities under Component > Multiplayer
    [MenuItem("Component/Multiplayer/Framework", false, 0)]
    private static void FrameworkOrder() { }

    [MenuItem("Component/Multiplayer/Physics", false, 1)]
    private static void PhysicsOrder() { }
}

