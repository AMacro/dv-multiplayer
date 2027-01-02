using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.World;
using Multiplayer.Utils;
using System.Collections;


namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(JobBooklet))]
public static class JobBooklet_Patch
{
    //[HarmonyPatch(nameof(JobBooklet.AssignJob))]
    //[HarmonyPostfix]
    //private static void AssignJob(JobBooklet __instance, Job jobToAssign)
    //{
    //    if (!NetworkedJob.TryGetFromJob(__instance.job, out NetworkedJob networkedJob))
    //    {
    //        Multiplayer.LogError($"JobBooklet.AssignJob() NetworkedJob not found for Job ID: {__instance.job?.ID}");
    //        return;
    //    }

    //    networkedJob.JobBooklet = __instance;
    //    if(networkedJob.TryGetComponent(out NetworkedItem netItem))
    //        networkedJob.ValidationItem = netItem;
    //}

    [HarmonyPatch(nameof(JobBooklet.AssignJob))]
    [HarmonyPostfix]
    private static void AssignJob_Postfix(JobBooklet __instance, Job jobToAssign)
    {
        Multiplayer.LogDebug(() => $"Booklet for job {jobToAssign?.ID} getting created");

        if (!NetworkLifecycle.Instance.IsHost() || jobToAssign == null)
            return;

        if (!NetworkedJob.TryGetFromJob(jobToAssign, out NetworkedJob networkedJob))
        {
            Multiplayer.LogError($"JobBooklet.AssignJob_Postfix() NetworkedJob not found for Job ID: {jobToAssign.ID}, waiting for it.");
            CoroutineManager.Instance.StartCoroutine(WaitForNetJob(__instance, jobToAssign));
        }
        else
        {
            InitBooklet(__instance, networkedJob);
        }
    }

    private static IEnumerator WaitForNetJob(JobBooklet __instance, Job jobToAssign)
    {
        yield return NetworkedTask.AwaitConditionOrTimeout(() => (NetworkedJob.TryGetFromJob(jobToAssign, out var _)), 10f, 0.1f, () => Multiplayer.LogError($"Timed out waiting for NetworkedJob of {jobToAssign.ID}"));
        if (NetworkedJob.TryGetFromJob(jobToAssign, out NetworkedJob networkedJob))
            InitBooklet(__instance, networkedJob);
    }

    private static void InitBooklet(JobBooklet __instance, NetworkedJob networkedJob)
    {
        NetworkedItem netItem = __instance.GetOrAddComponent<NetworkedItem>();
        netItem.Initialize(__instance, 0, false);
        networkedJob.JobBooklet = netItem;
    }

    [HarmonyPatch(nameof(JobBooklet.OnDestroy))]
    [HarmonyPrefix]
    private static void DestroyJobBooklet(JobBooklet __instance)
    {
        if (__instance == null || __instance.job == null || UnloadWatcher.isUnloading || UnloadWatcher.isQuitting)
            return;

        Multiplayer.LogDebug(() => $"Booklet for job {__instance.job.ID} getting destroyed");

        if (!NetworkedJob.TryGetFromJob(__instance?.job, out NetworkedJob networkedJob))
            Multiplayer.LogError($"JobBooklet.DestroyJobBooklet() NetworkedJob not found for Job ID: {__instance?.job?.ID}");
        else if (networkedJob.JobBooklet?.GetTrackedItem<JobBooklet>() == __instance)
            networkedJob.JobBooklet = null;
    }
}
