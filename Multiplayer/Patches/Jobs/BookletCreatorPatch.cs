using DV.Booklets;
using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.World;
using Multiplayer.Utils;
using System;
using UnityEngine;


namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(BookletCreator))]
public static class BookletCreator_Patch
{
    /*
    [HarmonyPatch(nameof(BookletCreator.CreateJobOverview))]
    [HarmonyPostfix]
    private static void CreateJobOverview(JobOverview __result, Job job)
    {
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        if (!NetworkedJob.TryGetFromJob(job, out NetworkedJob networkedJob))
        {
            Multiplayer.LogError($"BookletCreatorJob_Patch.CreateJobOverview() NetworkedJob not found for Job ID: {job.ID}");
        }
        else
        {
            NetworkedItem netItem = __result.GetOrAddComponent<NetworkedItem>();
            netItem.Initialize(__result, 0, false);
            networkedJob.JobOverview =  netItem;
        }
    }*/

    [HarmonyPatch(nameof(BookletCreator.CreateJobOverview))]
    [HarmonyPrefix]
    private static bool CreateJobOverview(Job job)
    {
        if (job != null && JobOverview_Patch.JobToJobOverview.TryGetValue(job, out var existingJO))
        {
            Multiplayer.LogWarning($"Intercepted creation of JobOverview for job {job.ID} as one already exists!" + Environment.StackTrace);

            if (NetworkLifecycle.Instance.IsHost())
                CoroutineManager.Instance.StartCoroutine(JobOverview_Patch.WaitForNetJob(existingJO, job));

            return false;
        }

        //null here is only until it gets actually created and assigned in JobOverview_Patch.Start() serving as a flag for SendJobsCreatePacket to wait
        JobOverview_Patch.JobToJobOverview.Add(job, null);

        return true;
    }

    // moved further down the callchain (JobBooklet.AssignJob()) to hopefully capture existing booklets
    /*
    [HarmonyPatch(nameof(BookletCreator.CreateJobBooklet))]
    [HarmonyPostfix]
    private static void CreateJobBooklet(JobBooklet __result, Job job)
    {
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        if (!NetworkedJob.TryGetFromJob(job, out NetworkedJob networkedJob))
        {
            Multiplayer.LogError($"CreateJobBooklet() NetworkedJob not found for Job ID: {job.ID}");
        }
        else
        {
            NetworkedItem netItem = __result.GetOrAddComponent<NetworkedItem>();
            netItem.Initialize(__result, 0, false);
            networkedJob.JobBooklet = netItem;
        }
    }*/

    [HarmonyPatch(nameof(BookletCreator.CreateJobReport))]
    [HarmonyPostfix]
    private static void CreateJobReport(JobReport __result, Job job)
    {
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        if (!NetworkedJob.TryGetFromJob(job, out NetworkedJob networkedJob))
        {
            Multiplayer.LogError($"CreateJobReport() NetworkedJob not found for Job ID: {job.ID}");
        }
        else
        {
            NetworkedItem netItem = __result.GetOrAddComponent<NetworkedItem>();
            netItem.Initialize(__result, 0, false);
            networkedJob.JobReport = netItem;
        }
    }
}
