using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking;
using Multiplayer.Components.Networking.Jobs;
using System;

namespace Multiplayer.Patches.Jobs;

[HarmonyPatch(typeof(Task))]
public static class TaskPatch
{
    [HarmonyPatch(nameof(Task.SetState))]
    [HarmonyPrefix]
    public static void SetStatePrefix(Task __instance, out TaskState __state)
    {
        __state = __instance.state;
    }

    [HarmonyPatch(nameof(Task.SetState))]
    [HarmonyPostfix]
    public static void SetStatePostfix(Task __instance, TaskState newState, TaskState __state)
    {
        if (!NetworkLifecycle.Instance.IsHost() || __state == newState)
            return;

        //if (newState == TaskState.InProgress)
        //    return;


        Multiplayer.LogDebug(()=>$"Task.SetState() called for jobId: {__instance.Job.ID}, taskType: {__instance.InstanceTaskType}, newState: {newState}");
        if(!NetworkedTask.TryGet(__instance, out var networkedTask))
        {
            Multiplayer.LogError($"Task.SetState() could not find NetworkedTask for jobId: {__instance.Job.ID}, taskType: {__instance.InstanceTaskType}");
            return;
        }

        networkedTask.SetState(newState);
    }

    //disallow tasks to "jump back" to InProgress after being Done once to avoid C/S timing inconsistencies 
    //[HarmonyPatch(nameof(Task.SetState))]
    //[HarmonyPrefix]
    //public static bool SetStatePrefix(Task __instance, TaskState newState)
    //{
    //    //return __instance.state != TaskState.Done || newState != TaskState.InProgress;
    //    return NetworkLifecycle.Instance.IsHost();
    //}

    [HarmonyPatch(nameof(Task.SetJobBelonging))]
    [HarmonyPostfix]
    public static void SetJobBelongingPostfix(Task __instance, Job Job)
    {
        if (!NetworkLifecycle.Instance.IsHost())
            return;

        NetworkedJob.EnqueueTask(__instance, Job);
    }
}
