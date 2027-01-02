using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.World;
using Multiplayer.Utils;
using System;
using System.Collections;
using System.Collections.Generic;

namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(JobOverview))]
public static class JobOverview_Patch
{
    //[HarmonyPatch(nameof(JobOverview.Start))]
    //[HarmonyPostfix]
    //private static void Start(JobOverview __instance)
    //{
    //    if (!NetworkedJob.TryGetFromJob(__instance.job, out NetworkedJob networkedJob))
    //    {
    //        Multiplayer.LogError($"JobOverview.Start() NetworkedJob not found for Job ID: {__instance.job?.ID}");
    //        __instance.DestroyJobOverview();
    //        return;
    //    }

    //    networkedJob.JobOverview = __instance;
    //}

    public static Dictionary<Job, JobOverview> JobToJobOverview = [];

    // can the overview be instantiated by some other way than BookletCreator?, if yes, then something is needed here to catch those
    [HarmonyPatch(nameof(JobOverview.Start))]
    [HarmonyPrefix]
    private static bool Start(JobOverview __instance)
    {
        if (UnloadWatcher.isUnloading || UnloadWatcher.isQuitting) return false;

        if (__instance.job == null)
            return true; //vanilla logs the error with a stacktrace already, no need to duplicate

        if (JobToJobOverview.TryGetValue(__instance.job, out JobOverview existingJO))
        {
            if (existingJO != null)
            {
                Multiplayer.LogError($"JobOverview for job {__instance.job} scheduled to be created, even though one already exists, aborting!\n" + Environment.StackTrace);
                if (NetworkLifecycle.Instance.IsHost())
                    CoroutineManager.Instance.StartCoroutine(WaitForNetJob(existingJO, __instance.job));
                UnityEngine.Object.Destroy(__instance.gameObject);
                return false;
            }
            else
            {
                JobToJobOverview.Remove(__instance.job);
            }
        }

        JobToJobOverview.Add(__instance.job, __instance);
        Multiplayer.LogDebug(() => $"Overview for job {__instance.job.ID} getting created");

        if (!NetworkLifecycle.Instance.IsHost())
            return true;

        if (!NetworkedJob.TryGetFromJob(__instance.job, out NetworkedJob networkedJob))
        {
            Multiplayer.LogError($"JobOverview.Start_Postfix() NetworkedJob not found for Job ID: {__instance.job?.ID}, waiting for it.");
            CoroutineManager.Instance.StartCoroutine(WaitForNetJob(__instance, __instance.job));
        }
        else
        {
            InitOverview(__instance, networkedJob);
        }

        return true;
    }

    public static IEnumerator WaitForNetJob(JobOverview __instance, Job jobToAssign)
    {
        yield return NetworkedTask.AwaitConditionOrTimeout(() => (NetworkedJob.TryGetFromJob(jobToAssign, out var _)), 10f, 0.1f, () => Multiplayer.LogError($"Timed out waiting for NetworkedJob of {jobToAssign.ID}"));
        if (NetworkedJob.TryGetFromJob(jobToAssign, out NetworkedJob networkedJob))
            InitOverview(__instance, networkedJob);
    }

    public static void InitOverview(JobOverview __instance, NetworkedJob networkedJob)
    {
        if (networkedJob.JobOverview == null)
        {
            NetworkedItem netItem = __instance.GetOrAddComponent<NetworkedItem>();
            netItem.Initialize(__instance, 0, false);
            networkedJob.JobOverview = netItem;
        }
    }


    [HarmonyPatch(nameof(JobOverview.DestroyJobOverview))]
    [HarmonyPrefix]
    private static void DestroyJobOverview(JobOverview __instance)
    {
        Multiplayer.LogDebug(() => $"Overview for job {__instance.job?.ID} getting destroyed");

        if (__instance.job == null)
            return;

        JobToJobOverview.Remove(__instance.job);

        if (!NetworkedJob.TryGetFromJob(__instance.job, out NetworkedJob networkedJob))
            Multiplayer.LogError($"JobOverview.DestroyJobOverview() NetworkedJob not found for Job ID: {__instance.job}");
        else
        {
            networkedJob.JobOverview = null;
            networkedJob.Station.StationController.spawnedJobOverviews.Remove(__instance);
            networkedJob.Station.StationController.processedNewJobs.Remove(__instance.job);
        }
    }
}
