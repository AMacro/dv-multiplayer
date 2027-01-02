using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Multiplayer.Patches.Jobs
{
    [HarmonyPatch(typeof(JobsManager))]
    public static class JobsManagerPatch
    {
        //Don´t reset time to 0 when no jobs are active, makes synchronizing hard
        [HarmonyPatch(nameof(JobsManager.AdvanceTime))]
        [HarmonyPrefix]
        public static bool Prefix(JobsManager __instance, float amountOfTimeToSkip)
        {
            __instance._time += amountOfTimeToSkip;
            if (NetworkLifecycle.Instance.IsHost() && __instance.currentJobs.Count > 0)
            {
                __instance.currentJobs.ForEach(j => j.tasks.ForEach(t => t.UpdateTaskState()));
            }
            return false;
        }
    }
}
