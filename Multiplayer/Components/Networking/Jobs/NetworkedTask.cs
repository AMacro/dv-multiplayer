using DV.Logic.Job;
using HarmonyLib;
using Multiplayer.Components.Networking.Train;
using Multiplayer.Components.Networking.World;
using Multiplayer.Networking.Data;
using Multiplayer.Networking.Packets.Clientbound.Jobs;
using Multiplayer.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Multiplayer.Components.Networking.Jobs;

public class NetworkedTask : IdMonoBehaviour<ushort, NetworkedTask>
{
    #region Lookup Cache
    private static readonly Dictionary<Task, NetworkedTask> taskToNetworkedTask = [];

    public static bool TryGet(ushort netId, out NetworkedTask networkedTask)
    {
        bool b = Get(netId, out IdMonoBehaviour<ushort, NetworkedTask> rawObj);
        networkedTask = (NetworkedTask)rawObj;
        return b;
    }

    public static bool TryGet(Task task, out NetworkedTask networkedTask)
    {
        return taskToNetworkedTask.TryGetValue(task, out networkedTask);
    }

    public static bool TryGet(ushort netId, out Task task)
    {
        task = null;

        if (!Get(netId, out IdMonoBehaviour<ushort, NetworkedTask> rawObj) || rawObj == null)
            return false;

        task = ((NetworkedTask)rawObj).Task;

        return task != null;
    }

    public static bool TryGetNetId(Task task, out ushort netId)
    {
        if (taskToNetworkedTask.TryGetValue(task, out var networkedTask) && networkedTask != null)
        {
            netId = networkedTask.NetId;
            return true;
        }

        netId = 0;
        return false;
    }
    #endregion

    public static readonly Queue<ClientboundTaskUpdatePacket> ClientboundTaskUpdateQueue = new();
    public static bool taskUpdateProcessing = false;

    public static readonly Dictionary<ushort, Queue<ClientboundTaskUpdatePacket>> UnknownJobNetIdToWaitingTaskUpdates = [];
    protected override bool IsIdServerAuthoritative => true;

    public Task Task { get; private set; }
    public NetworkedJob NetJob { get; private set; }

    private float lastStartTime;
    private float lastFinishTime;
    private TaskState lastState;

    public void Initialize(Task task, NetworkedJob networkedJob, ushort netId = 0)
    {
        if (task == null)
        {
            Multiplayer.LogError($"NetworkedTask.Initialize(): Task is null\r\n{Environment.StackTrace}");
            return;
        }

        if (taskToNetworkedTask.ContainsKey(task))
        {
            Multiplayer.LogError($"NetworkedTask.Initialize(): Task {task.InstanceTaskType} for jobId {task.Job.ID} is already registered");
            Destroy(this);
            return;
        }

        Task = task;
        taskToNetworkedTask[Task] = this;
        if (netId != 0)
            NetId = netId;
        NetJob = networkedJob;
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();

        if (Task != null)
            taskToNetworkedTask.Remove(Task);
    }

    public static void DoOnActualTask(Task task, Action<Task> action, bool alsoOnParallelAndSequential = false)
    {
        if (task is ParallelTasks || task is SequentialTasks)
        {
            Traverse.Create(task)
                .Field("tasks")
                .GetValue<IEnumerable<Task>>()
                .Do(t => DoOnActualTask(t, action, alsoOnParallelAndSequential));

            if (alsoOnParallelAndSequential) action(task);
        }
        else
        {
            action(task);
        }
    }

    public void SetState(TaskState newState)
    {
        if ((lastState == newState && lastStartTime == Task.taskStartTime && lastFinishTime == Task.taskFinishTime) || !NetworkedJob.TryGetNetId(Task.Job, out var jobNetId))
            return;

        lastState = newState;
        lastStartTime = Task.taskStartTime;
        lastFinishTime = Task.taskFinishTime;

        NetworkLifecycle.Instance.Server.SendTaskUpdate(jobNetId, NetId, newState, Task.taskStartTime, Task.taskFinishTime);
    }

    public void UpdateDestinationTrack()
    {
        var destTrackOrNull = Traverse.Create(Task).Field("destinationTrack").GetValue<Track>();
        if (destTrackOrNull != null && NetworkedJob.TryGetNetId(Task.Job, out var jobNetId)) NetworkLifecycle.Instance.Server.SendTaskDestTrackUpdate(jobNetId, NetId, destTrackOrNull);
    }

    public void UpdateCar(Car car)
    {
        if (NetworkedTrainCar.TryGetNetId(car, out var carNetId) && NetworkedJob.TryGetNetId(Task.Job, out var jobNetId) && Task.GetCars()?.Contains(car) == true) NetworkLifecycle.Instance.Server.SendTaskCarUpdate(jobNetId, NetId, carNetId);
    }

    public static IEnumerator ProcessClientboundTaskUpdatePackets()
    {
        try
        {
            yield return AwaitConditionOrTimeout(() => NetworkLifecycle.Instance.Client.LoadingState > PlayerLoadingState.ReadyForJobs, 300f, 0.25f, () => Multiplayer.LogError($"Player loading state is still {NetworkLifecycle.Instance.Client.LoadingState} which is not enough for processing job and task updates, yet they are here!", true));

            while (ClientboundTaskUpdateQueue.Count > 0)
            {
                ClientboundTaskUpdatePacket packet = ClientboundTaskUpdateQueue.Dequeue();
                bool jobExists = (NetworkedJob.Get(packet.JobNetId, out NetworkedJob netJob) && netJob != null);
                Multiplayer.Log($"Processing ClientboundTaskUpdatePacket for task with id {packet.TaskNetId} of job [{netJob?.Job?.ID ?? "!unknown ID!"}, {packet.JobNetId}], {ClientboundTaskUpdateQueue.Count} other updates still in queue");

                if (UnknownJobNetIdToWaitingTaskUpdates.TryGetValue(packet.JobNetId, out var queue))
                {
                    queue.Enqueue(packet);
                }
                else if (jobExists)
                {
                    yield return ProcessPacket(packet);
                }
                else
                {
                    queue = new([packet]);
                    UnknownJobNetIdToWaitingTaskUpdates.Add(packet.JobNetId, queue);
                    CoroutineManager.Instance.StartCoroutine(TaskUpdateJobWaiting(packet.JobNetId));
                }

                yield return WaitFor.EndOfFrame;
            }

            yield return null;
        }
        finally
        {
            taskUpdateProcessing = false;
        }
    }

    private static IEnumerator TaskUpdateJobWaiting(ushort jobNetId)
    {
        try
        {
            Multiplayer.LogDebug(() => $"{nameof(TaskUpdateJobWaiting)}Coro started for jobNetId {jobNetId}");
            if (UnknownJobNetIdToWaitingTaskUpdates.TryGetValue(jobNetId, out var queue))
            {
                while (queue.Count > 0)
                {
                    if (!NetworkedJob.Get(jobNetId, out NetworkedJob netJob))
                    {
                        Multiplayer.Log($"Processing ClientboundTaskUpdatePacket for task of unknown job with netId {jobNetId} sent request and waits.");
                        NetworkedStationController.RequestSpecificJobs([jobNetId], null);
                        yield return AwaitConditionOrTimeout((() => !NetworkedStationController.PendingJobs.Contains(jobNetId)), 40f, 0.5f, () => Multiplayer.LogWarning($"NetworkClient.ProcessClientboundTaskUpdatePackets job with netId {jobNetId} still pending after timeout!"));
                        yield return null;

                        if (NetworkedStationController.WaitingNSCs.Any())
                        {
                            Multiplayer.LogDebug(() => $"NetworkClient.ProcessClientboundTaskUpdatePackets: Stations are waiting for new jobs, task updates will be processed later");
                            yield return NetworkedTask.AwaitConditionOrTimeout(() => !NetworkedStationController.WaitingNSCs.Any(), 20f, 0.5f, () => Multiplayer.LogWarning($"NetworkClient.ProcessClientboundTaskUpdatePackets for job with netId {jobNetId} timed out waiting for waitingNSCs {((Func<string>)(() =>
                            {
                                StringBuilder names = new();
                                foreach (var id in NetworkedStationController.WaitingNSCs) if (NetworkedStationController.TryGet(id, out StationController sc)) names.Append($"{sc.logicStation.ID}, ");
                                return names.ToString();
                            }))()}"));
                        }

                        if (NetworkedStationController.DelayedJobs.Contains(jobNetId))
                        {
                            Multiplayer.LogDebug(() => $"NetworkClient.ProcessClientboundTaskUpdatePackets: Job with netId {jobNetId} is delayed in its creation, will wait with task updating");
                            yield return NetworkedTask.AwaitConditionOrTimeout(() => !NetworkedStationController.DelayedJobs.Contains(jobNetId), 40f, 0.5f, () => Multiplayer.LogWarning($"NetworkClient.ProcessClientboundTaskUpdatePackets timed out waiting for delayed job with netId {jobNetId}"));
                        }
                    }

                    if (NetworkedJob.Get(jobNetId, out netJob))
                    {
                        yield return ProcessPacket(queue.Dequeue());
                        yield return WaitFor.EndOfFrame;
                    }
                    else
                    {
                        Multiplayer.LogError($"Job with netId {jobNetId} still not present, throwing away task updates!", true);
                        NetworkedStationController.PendingJobs.Remove(jobNetId);
                        break;
                    }
                }
            }
        }
        finally
        {
            UnknownJobNetIdToWaitingTaskUpdates.Remove(jobNetId);
        }
    }

    private static IEnumerator ProcessPacket(ClientboundTaskUpdatePacket packet)
    {
        if (NetworkedTask.TryGet(packet.TaskNetId, out NetworkedTask netTask) && netTask != null)
        {
            yield return netTask.ApplyUpdate(packet);
        }
        else
        {
            Multiplayer.LogError($"Received task update for taskNetId {packet.TaskNetId} of job [{netTask?.Task?.Job?.ID ?? "!unknown ID!"}, {packet.JobNetId}] but netTask was not found!", true);
        }
    }

    public static IEnumerator AwaitConditionOrTimeout(Func<bool> condition, float timeoutSeconds, float checkIntervalSeconds = 0.1f, Action onTimeout = null)
    {
        var startTime = Time.unscaledTime;
        while (!condition.Invoke() && Time.unscaledTime - startTime < timeoutSeconds)
        {
            yield return WaitFor.SecondsRealtime(checkIntervalSeconds);
        }
        if ((onTimeout != null) && !condition.Invoke() && (Time.unscaledTime - startTime >= timeoutSeconds)) onTimeout.Invoke();
    }

    private IEnumerator ApplyUpdate(ClientboundTaskUpdatePacket packet)
    {
        if (packet.TaskStateUpdate == true)
        {
            TaskStateUpdate(packet);
        }

        if (packet.ReplaceDestTrack == true)
        {
            ReplaceDestTrack(packet);
            yield return null;
            NetJob.ReRenderBooklet();
        }

        if (packet.ReplaceCar == true)
        {
            Multiplayer.LogDebug(() => $"NetworkClient.ProcessClientboundTaskUpdatePackets: Car update for task with id {packet.TaskNetId} started");
            yield return AwaitConditionOrTimeout(() => NetworkedTrainCar.TryGet(packet.CarNetID, out Car _), 10f, 1f);
            ReplaceCar(packet);
        }
        yield return WaitFor.EndOfFrame;
    }

    private void ReplaceCar(ClientboundTaskUpdatePacket packet)
    {
        if (!NetworkedTrainCar.TryGet(packet.CarNetID, out Car car))
        {
            Multiplayer.LogError($"No car for netId {packet.CarNetID} found, skipping replacement!");
        }
        else
        {
            var cars = Task.GetCars();
            Car carToReplace = cars?.FirstOrDefault(c => c.ID == car.ID);
            if (cars != null && carToReplace != null && cars.Contains(carToReplace))
            {
                var job = Task.Job;
                var jobToCarsDict = JobsManager.Instance.jobToJobCars;
                if (jobToCarsDict.TryGetValue(job, out var dictCars))
                    jobToCarsDict[job] = (dictCars?.Replace(carToReplace, car).ToHashSet());

                if (NetworkedJob.Get(packet.JobNetId, out NetworkedJob netJob))
                {
                    netJob.JobCars[car.ID] = packet.CarNetID;
                }

                cars.Replace(carToReplace, car);
                NetworkedStationController.UpdateCarPlates([packet.CarNetID], job.ID);
                Multiplayer.Log($"ProcessClientboundTaskUpdatePackets() successfully updated car reference {car.ID} in {Task.GetType().Name} with netId {packet.TaskNetId} for job {Task.Job.ID}");
            }
            else
                Multiplayer.LogWarning($"{Task.GetType().Name} with netId {packet.TaskNetId} for job {Task.Job.ID} doesn't have relevant cars, or task cars are null!");
        }
    }

    private void ReplaceDestTrack(ClientboundTaskUpdatePacket packet)
    {
        var track = (NetworkedRailTrack.TryGet(packet.DestTrackId, out RailTrack railTrack) ? railTrack.LogicTrack() : null);
        if (track != null) Traverse.Create(Task).Field("destinationTrack").SetValue(track);
        Multiplayer.Log($"NetworkClient.ProcessClientboundTaskUpdatePackets: Successful destination track update for task with id {packet.TaskNetId}");
    }

    private void TaskStateUpdate(ClientboundTaskUpdatePacket packet)
    {
        Task.SetState(packet.NewState);
        Task.taskStartTime = packet.TaskStartTime;
        Task.taskFinishTime = packet.TaskFinishTime;
        Multiplayer.Log($"NetworkClient.ProcessClientboundTaskUpdatePackets: Successful task state update to {packet.NewState} for task with id {packet.TaskNetId} of job {this.NetJob.Job.ID}");
    }
}
