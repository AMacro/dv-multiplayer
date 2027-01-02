using DV.CabControls;
using DV.Items;
using DV.Logic.Job;
using DV.ThingTypes;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Data.Jobs;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(JobValidator))]
public static class JobValidator_Patch
{
    private const float TIME_OUT = 10f;

    [HarmonyPatch(nameof(JobValidator.Start))]
    [HarmonyPostfix]
    private static void Start(JobValidator __instance)
    {
        //Multiplayer.Log($"JobValidator Awake!");
        NetworkedStationController.QueueJobValidator(__instance);
    }


    [HarmonyPatch(nameof(JobValidator.ProcessJobOverview))]
    [HarmonyPrefix]
    private static bool ProcessJobOverview(JobValidator __instance, JobOverview jobOverview)
    {

        if (__instance.bookletPrinter.IsOnCooldown || jobOverview?.job?.State == null)
        {
            __instance.bookletPrinter.PlayErrorSound();
            return false;
        }

        if (!NetworkedJob.TryGetFromJob(jobOverview.job, out NetworkedJob networkedJob) || jobOverview.job.State != JobState.Available)
        {
            Multiplayer.LogWarning($"Processing JobOverview {jobOverview.job.ID} {(networkedJob == null ? "NetworkedJob not found!, " : "")}Job state: {jobOverview.job.State}", true);
            __instance.bookletPrinter.PlayErrorSound();
            jobOverview.DestroyJobOverview();
            return false;
        }

        if (NetworkLifecycle.Instance.IsHost())
        {
            NetworkLifecycle.Instance.Server.Log($"Processing JobOverview {jobOverview?.job?.ID}");
            networkedJob.JobValidator = __instance;
            return true;
        }

        if (!networkedJob.ValidatorRequestSent)
            SendValidationRequest(__instance, networkedJob, ValidationType.JobOverview);

        return false;
    }


    [HarmonyPatch(nameof(JobValidator.ValidateJob))]
    [HarmonyPrefix]
    private static bool ValidateJob_Prefix(JobValidator __instance, JobBooklet jobBooklet)
    {
        if (__instance.bookletPrinter.IsOnCooldown || jobBooklet?.job?.State == null)
        {
            __instance.bookletPrinter.PlayErrorSound();
            return false;
        }

        NetworkedJob networkedJob = null;
        if (jobBooklet.job.State != JobState.InProgress || !NetworkedJob.TryGetFromJob(jobBooklet.job, out networkedJob) || networkedJob == null)
        {
            NetworkLifecycle.Instance.Client.LogWarning($"Validating Job {jobBooklet.job.ID} {(networkedJob == null ? "NetworkedJob not found!, " : "")}Job state: {jobBooklet.job.State}");
            __instance.bookletPrinter.PlayErrorSound();
            jobBooklet.DestroyJobBooklet();
            return false;
        }

        if (NetworkLifecycle.Instance.IsHost())
        {
            NetworkLifecycle.Instance.Server.Log($"Validating Job {jobBooklet.job.ID}");
            networkedJob.JobValidator = __instance;
            return true;
        }

        if (!networkedJob.ValidatorRequestSent)
            SendValidationRequest(__instance, networkedJob, ValidationType.JobBooklet);

        return false;
    }

    private static void SendValidationRequest(JobValidator validator, NetworkedJob netJob, ValidationType type)
    {
        //find the current station we're at
        if (NetworkedStationController.GetFromJobValidator(validator, out NetworkedStationController networkedStation))
        {
            //Set initial job state parameters
            netJob.ValidatorRequestSent = true;
            netJob.ValidatorResponseReceived = false;
            netJob.ValidationAccepted = false;
            netJob.JobValidator = validator;
            netJob.ValidationType = type;

            NetworkLifecycle.Instance.Client.SendJobValidateRequest(netJob, networkedStation);
            CoroutineManager.Instance.StartCoroutine(ValidationNoResponseClear(netJob));
        }
        else
        {
            NetworkLifecycle.Instance.Client.LogError($"Failed to validate {type} for {netJob?.Job?.ID}. NetworkedStation not found!");
            validator.bookletPrinter.PlayErrorSound();
        }
    }

    private static IEnumerator ValidationNoResponseClear(NetworkedJob netJob)
    {
        yield return NetworkedTask.AwaitConditionOrTimeout(() => netJob.ValidatorResponseReceived == true, TIME_OUT, 0.1f, () =>
        {
            if (netJob == null) return;
            netJob.ValidatorRequestSent = false;
            CoroutineManager.Instance.StartCoroutine(NetworkedStationController.BeepMultiple(netJob.JobValidator, 3));
        });
    }

    private static Coroutine BringJobOverviewsToTable_Coro = null;

    [HarmonyPatch(nameof(JobValidator.SummonAllActiveJobBooklets))]
    [HarmonyPrefix]
    public static void SummonAllActiveJobBooklets_Prefix(JobValidator __instance)
    {
        if (NetworkedStationController.GetFromJobValidator(__instance, out var nsc))
        {
            BringJobOverviewsToTable_Coro ??= CoroutineManager.Instance.StartCoroutine(BringJobOverviewsToTable(nsc));

            if (!NetworkLifecycle.Instance.IsHost())
            {
                nsc.RequestAdditionalJobs(false);
                NetworkedStationController.RequestSpecificJobs(nsc.NetworkedJobs.Where(nj => (nj.Job.State == JobState.Available && nj.JobOverview == null) || (nj.Job.State == JobState.InProgress && nj.JobBooklet == null)).Select(nj => nj.NetId), nsc);
            }
        }
    }

    //code taken from vanilla SummonAllActiveJobBookletsCoro
    public static IEnumerator BringJobOverviewsToTable(NetworkedStationController netSc)
    {
        try
        {
            Vector3 vector = Vector3.up * 0.02f;
            Vector3 vector2 = netSc.StationController.transform.forward * 0.55f;
            int offset = 0;
            var existingOverviews = netSc.StationController.spawnedJobOverviews.ToList();
            for (int i = existingOverviews.Count - 1; i >= 0; i--)
            {
                JobOverview jobOverview = existingOverviews[i];
                if (jobOverview == null)
                {
                    Multiplayer.LogWarning("Reprint preparation failed: JobOverview was deleted in the meantime - abandoned job or some other source. Skipping");
                    existingOverviews.RemoveAt(i);
                }
                else if (!JobsManager.Instance.allJobs.Contains(jobOverview.job))
                {
                    Multiplayer.LogError($"Reprint preparation failed: JobOverview: {jobOverview.name} has an null or unregistered job {jobOverview.job} (State: {jobOverview.job?.State})! Ignoring summon request");
                    existingOverviews.RemoveAt(i);
                }
                else if (jobOverview.job.State != JobState.Available)
                {
                    Multiplayer.LogWarning($"Job overview exists for job {jobOverview.job.ID} even though it is in state {jobOverview.job.State}! Skipping");
                    existingOverviews.RemoveAt(i);
                }
                else
                {
                    ItemBase overviewItem = jobOverview.GetComponent<ItemBase>();
                    if (overviewItem != null)
                    {
                        SnappableItem snappableItem = overviewItem.SnappableItem;
                        if ((snappableItem?.SnappedTo) != null)
                        {
                            overviewItem.SnappableItem.SnappedTo.UnsnapItem(true);
                        }
                        TrainPhysicsLod.RemoveItemFromAnyCar(overviewItem);
                        Vector3 position = netSc.StationController.transform.position + vector * (float)offset + vector2;
                        Quaternion rotation = netSc.StationController.transform.rotation;
                        StorageController.RemoveItemFromCurrentStorageAndAddToWorld(overviewItem, position, rotation);
                        overviewItem.gameObject.SetActive(false);
                        offset++;
                    }
                    else
                    {
                        Multiplayer.LogError("Reprint preparation failed: JobOverview: " + jobOverview.name + " doesn't have and ItemBase overviewItem attached! Ignoring request!");
                        existingOverviews.RemoveAt(i);
                    }
                }

                yield return null;
            }

            yield return null;

            PointOnPlane pointOnPlane = netSc.StationController.jobBookletSpawnSurface;
            foreach (var prepJO in existingOverviews)
            {
                if (prepJO == null)
                {
                    Multiplayer.LogWarning("BringJobOverviewsToTable() Overview has become null (job might have been taken), won't be placed on table!");
                    continue;
                }

                var (pos, rot) = ((pointOnPlane != null) ? pointOnPlane.GetRandomPointWithRotationOnPlane() : (netSc.StationController.transform.position, netSc.StationController.transform.rotation));
                ItemBase overviewBase = prepJO.GetComponent<ItemBase>();
                overviewBase.transform.position = pos;
                overviewBase.transform.rotation = rot;
                overviewBase.gameObject.SetActive(true);
                yield return null;
            }
        }
        finally
        {
            BringJobOverviewsToTable_Coro = null;
        }
    }
}
