using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.World;
using System.Collections;
using System.Collections.Generic;

namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(Station), nameof(Station.AddJobToStation))]
public static class Station_AddJobToStation_Patch
{
    private static void Postfix(Station __instance, Job job)
    {
        if (!NetworkLifecycle.Instance.IsHost())
        {
            Multiplayer.Log($"Station.AddJobToStation_Postfix() Added job {job.ID} from netJob");
        }
        else
        {
            if (!NetworkedStationController.GetFromStationId(__instance.ID, out NetworkedStationController netStationController))
                return;

            /*if (PlayerManager.PlayerCamera != null)
                CoroutineManager.Instance.StartCoroutine(AddWaitOverview(netStationController, job));
            else*/
                netStationController.AddJob(job);
        }
    }

    private static IEnumerator AddWaitOverview(NetworkedStationController netStationController, Job job)
    {
        //processedNewJobs represents jobs for which the station has already generated overviews
        HashSet<Job> processedNewJobs = netStationController.StationController.processedNewJobs;
        yield return NetworkedTask.AwaitConditionOrTimeout(() => processedNewJobs.Contains(job), 5f, 0.2f, () => Multiplayer.LogWarning($"Station.AddJobToStation() Job {job.ID} in {netStationController.StationController.logicStation.ID} added without its overview"));
        yield return null;
        netStationController.AddJob(job); 
    }
}
