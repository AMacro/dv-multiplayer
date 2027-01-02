using HarmonyLib;
using Multiplayer.Components.Networking;

namespace Multiplayer.Patches.Jobs
{
    [HarmonyPatch(typeof(JobAbandoner))]
    public static class JobAbandonerPatch
    {
        [HarmonyPatch(nameof(JobAbandoner.AbandonJob))]
        [HarmonyPrefix]
        public static bool Prefix()
        {
            return NetworkLifecycle.Instance.IsHost();
        }
    }
}
