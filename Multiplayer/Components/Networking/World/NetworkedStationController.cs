using DV.Booklets;
using DV.Logic.Job;
using DV.ServicePenalty;
using DV.ThingTypes;
using Multiplayer.Components.Networking.Jobs;
using Multiplayer.Components.Networking.Train;
using Multiplayer.Networking.Data.Items;
using Multiplayer.Networking.Data.Jobs;
using Multiplayer.Patches.Jobs;
using Multiplayer.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Multiplayer.Components.Networking.World;

public class NetworkedStationController : IdMonoBehaviour<uint, NetworkedStationController>
{
    #region Lookup Cache
    private static readonly Dictionary<StationController, NetworkedStationController> stationControllerToNetworkedStationController = [];
    private static readonly Dictionary<string, NetworkedStationController> stationIdToNetworkedStationController = [];
    private static readonly Dictionary<string, StationController> stationIdToStationController = [];
    private static readonly Dictionary<Station, NetworkedStationController> stationToNetworkedStationController = [];
    private static readonly Dictionary<JobValidator, NetworkedStationController> jobValidatorToNetworkedStation = [];
    private static readonly List<JobValidator> jobValidators = [];

    public static bool Get(uint netId, out NetworkedStationController obj)
    {
        bool b = Get(netId, out IdMonoBehaviour<uint, NetworkedStationController> rawObj);
        obj = (NetworkedStationController)rawObj;
        return b;
    }

    public static bool TryGet(uint netId, out StationController stationController)
    {
        if (Get(netId, out var networkedStationController))
        {
            stationController = networkedStationController.StationController;
            return true;
        }

        stationController = null;
        return false;
    }

    public static bool TryGet(uint netId, out Station station)
    {
        if (Get(netId, out var networkedStationController))
        {
            station = networkedStationController.StationController.logicStation;
            return true;
        }

        station = null;
        return false;
    }

    public static bool TryGet(uint netId, out JobValidator jobValidator)
    {
        if (Get(netId, out var networkedStationController))
        {
            jobValidator = networkedStationController.JobValidator;
            return true;
        }

        jobValidator = null;
        return false;
    }

    public static bool TryGetNetId(StationController stationController, out uint netId)
    {
        if (GetFromStationController(stationController, out var networkedStationController))
        {
            netId = networkedStationController.NetId;
            return true;
        }

        netId = 0;
        return false;
    }

    public static bool TryGetNetId(Station station, out uint netId)
    {
        if (GetFromStation(station, out var networkedStationController))
        {
            netId = networkedStationController.NetId;
            return true;
        }

        netId = 0;
        return false;
    }

    public static bool TryGetNetId(JobValidator jobValidator, out uint netId)
    {
        if (GetFromJobValidator(jobValidator, out var networkedStationController))
        {
            netId = networkedStationController.NetId;
            return true;
        }

        netId = 0;
        return false;
    }

    public static bool GetStationController(uint netId, out StationController obj)
    {
        bool b = Get(netId, out NetworkedStationController networkedStationController);
        obj = b ? networkedStationController.StationController : null;
        return b;
    }

    public static bool GetFromStationId(string stationId, out NetworkedStationController networkedStationController)
    {
        return stationIdToNetworkedStationController.TryGetValue(stationId, out networkedStationController);
    }

    public static bool GetFromStation(Station station, out NetworkedStationController networkedStationController)
    {
        return stationToNetworkedStationController.TryGetValue(station, out networkedStationController);
    }
    public static bool GetStationControllerFromStationId(string stationId, out StationController stationController)
    {
        return stationIdToStationController.TryGetValue(stationId, out stationController);
    }

    public static bool GetFromStationController(StationController stationController, out NetworkedStationController networkedStationController)
    {
        return stationControllerToNetworkedStationController.TryGetValue(stationController, out networkedStationController);
    }

    public static bool GetFromJobValidator(JobValidator jobValidator, out NetworkedStationController networkedStationController)
    {
        if (jobValidator == null)
        {
            networkedStationController = null;
            return false;
        }

        return jobValidatorToNetworkedStation.TryGetValue(jobValidator, out networkedStationController);
    }

    public static void RegisterStationController(NetworkedStationController networkedStationController, StationController stationController)
    {
        string stationID = stationController.logicStation.ID;
        networkedStationController.NetId = StringHashing.Fnv1aHash(stationID);

        stationControllerToNetworkedStationController.Add(stationController, networkedStationController);
        stationIdToNetworkedStationController.Add(stationID, networkedStationController);
        stationIdToStationController.Add(stationID, stationController);
        stationToNetworkedStationController.Add(stationController.logicStation, networkedStationController);
    }

    public static void QueueJobValidator(JobValidator jobValidator)
    {
        //Multiplayer.Log($"QueueJobValidator() {jobValidator.transform.parent.name}");

        jobValidators.Add(jobValidator);
    }

    private static void RegisterJobValidator(JobValidator jobValidator, NetworkedStationController stationController)
    {
        Multiplayer.LogDebug(() => $"RegisterJobValidator() {jobValidator.transform.parent.name}, {stationController.name}");
        stationController.JobValidator = jobValidator;
        jobValidatorToNetworkedStation[jobValidator] = stationController;
    }
    #endregion

    public static readonly HashSet<uint> WaitingNSCs = [];
    public static readonly HashSet<ushort> DelayedJobs = [];
    public static readonly HashSet<ushort> PendingJobs = [];

    private static readonly HashSetQueue<CarPlateUpdate> CarPlateUpdates = new();

    const int MAX_FRAMES = 120;

    protected override bool IsIdServerAuthoritative => false;

    public StationController StationController;

    public JobValidator JobValidator;

    private static Coroutine UpdateCarPlatesRoutine;

    public HashSet<NetworkedJob> NetworkedJobs { get; } = [];
    private readonly List<NetworkedJob> NewJobs = [];
    private readonly List<NetworkedJob> DirtyJobs = [];
    private readonly HashSet<ushort> TimeoutJobs = [];

    private List<Job> availableJobs;
    private List<Job> takenJobs;
    private List<Job> abandonedJobs;
    private List<Job> completedJobs;


    protected override void Awake()
    {
        base.Awake();
        StationController = GetComponent<StationController>();
        StartCoroutine(WaitForLogicStation());
    }

    protected void Start()
    {
        if (NetworkLifecycle.Instance.IsHost())
        {
            NetworkLifecycle.Instance.OnTick += Server_OnTick;
        }
        else
        {
            NetworkLifecycle.Instance.OnTick += Client_OnTick;
        }
    }

    protected void OnDisable()
    {
        if (UpdateCarPlatesRoutine is not null)
        {
            //any station is disabled only when world is unloading, safe to stop once
            CoroutineManager.Instance.StopCoroutine(UpdateCarPlatesRoutine);
            UpdateCarPlatesRoutine = null;
        }
        CarPlateUpdates.Clear();
        DelayedJobs.Clear();
        PendingJobs.Clear();
        WaitingNSCs.Clear();
        NetworkedTask.ClientboundTaskUpdateQueue.Clear();
        NetworkedTask.taskUpdateProcessing = false;
        NetworkedTask.UnknownJobNetIdToWaitingTaskUpdates.Clear();
        JobOverview_Patch.JobToJobOverview.Clear();

        if (UnloadWatcher.isQuitting)
            return;

        if (NetworkLifecycle.Instance.IsHost())
        {
            NetworkLifecycle.Instance.OnTick -= Server_OnTick;
        }
        else
        {
            NetworkLifecycle.Instance.OnTick -= Client_OnTick;
        }

        if (StationController != null)
        {
            string stationId = StationController.logicStation?.ID;

            stationControllerToNetworkedStationController.Remove(StationController);

            if (stationId != null)
            {
                stationIdToNetworkedStationController.Remove(stationId);
                stationIdToStationController.Remove(stationId);
            }

            if (StationController.logicStation != null)
                stationToNetworkedStationController.Remove(StationController.logicStation);

            if (JobValidator != null)
            {
                jobValidatorToNetworkedStation.Remove(JobValidator);
                jobValidators.Remove(this.JobValidator);
            }
        }

        Destroy(this);
    }

    private IEnumerator WaitForLogicStation()
    {
        while (StationController.logicStation == null)
            yield return null;

        RegisterStationController(this, StationController);

        availableJobs = StationController.logicStation.availableJobs;
        takenJobs = StationController.logicStation.takenJobs;
        abandonedJobs = StationController.logicStation.abandonedJobs;
        completedJobs = StationController.logicStation.completedJobs;

        Multiplayer.LogDebug(() => $"NetworkedStation.Awake({StationController.logicStation.ID})");

        foreach (JobValidator validator in jobValidators)
        {
            string stationName = validator.transform.parent.name ?? "";
            stationName += "_office_anchor";

            if (this.transform.parent.name.Equals(stationName, StringComparison.OrdinalIgnoreCase))
            {
                JobValidator = validator;
                RegisterJobValidator(validator, this);
                jobValidators.Remove(validator);
                break;
            }
        }
    }

    #region Server
    //Adding job
    public void AddJob(Job job)
    {
        NetworkedJob networkedJob = new GameObject($"NetworkedJob {job.ID}").AddComponent<NetworkedJob>();
        networkedJob.Initialize(job, this);
        NetworkedJobs.Add(networkedJob);

        NewJobs.Add(networkedJob);

        //Setup handlers
        networkedJob.OnJobDirty += OnJobDirty;

        Multiplayer.Log($"NetworkedStationController.AddJob() adding NetworkJob for stationId: {this.StationController.logicStation.ID}, jobId: {job.ID}");
    }

    private void OnJobDirty(NetworkedJob job)
    {
        if (!DirtyJobs.Contains(job))
            DirtyJobs.Add(job);
    }

    private void Server_OnTick(uint tick)
    {
        //Send new jobs
        if ((NewJobs.Count > 0) && (tick % 3 == 0))
        {
            NetworkLifecycle.Instance.Server.SendJobsCreatePacket(this, NewJobs.ToArray());
            NewJobs.Clear();
            return;
        }

        //Send jobs with a changed status (not in the same tick as creation to leave time for papers)
        if ((DirtyJobs.Count > 0) && (tick % 5 == 0))
        {
            NetworkLifecycle.Instance.Server.SendJobsUpdatePacket(NetId, DirtyJobs.ToArray());
            DirtyJobs.Clear();
        }
    }
    #endregion Server

    #region Client

    private void Client_OnTick(uint tick)
    {
        //Try get previously timed out jobs if player is in station (not on every tick)
        if ((TimeoutJobs.Count > 0) && tick % 50 == 0 && StationController.stationRange.IsPlayerInJobGenerationZone(StationController.stationRange.PlayerSqrDistanceFromStationCenter))
        {
            RequestSpecificJobs(TimeoutJobs, this);
        }
    }

    public void AddJobs(JobData[] jobs, bool noTimeout = false)
    {

        foreach (JobData jobData in jobs)
        {
            if (DelayedJobs.Contains(jobData.NetID))
            {
                Multiplayer.Log($"Job[{jobData.ID}, {jobData.NetID}] is already in DelayedJobs, not adding second copy");
                PendingJobs.Remove(jobData.NetID);
                continue;
            }

            //check for duplicates and not let them pass  --> !!!TODO: this shouldn't be necessary - need to find reason for second send of the jobs
            NetworkedJob duplicateNetJob = NetworkedJobs.FirstOrDefault(nj => nj.Job.ID == jobData.ID);
            if (duplicateNetJob != null)
            {
                Multiplayer.LogWarning($"Client already has job [{jobData.ID}, {duplicateNetJob.NetId}], not adding second copy");
                DelayedJobs.Remove(jobData.NetID);
                TimeoutJobs.Remove(jobData.NetID);
                PendingJobs.Remove(jobData.NetID);

                if (duplicateNetJob.Job.State == JobState.Available && duplicateNetJob.JobOverview == null)
                    GenerateOverview(duplicateNetJob, jobData.ItemNetID, jobData.ItemPosition);
                if (duplicateNetJob.Job.State == JobState.InProgress && duplicateNetJob.JobBooklet == null)
                    GenerateBooklet(duplicateNetJob, jobData.ItemNetID);
                continue;
            }

            //Cars may still be loading, we shouldn't spawn the job until they are ready
            if (CheckCarsLoaded(jobData))
            {
                Multiplayer.LogDebug(() => $"AddJobs() calling AddJob({jobData.ID})");
                AddJob(jobData);
            }
            else
            {
                Multiplayer.LogDebug(() => $"AddJobs() Delaying({jobData.ID})");
                DelayedJobs.Add(jobData.NetID);
                PendingJobs.Remove(jobData.NetID);
                StartCoroutine(DelayCreateJob(jobData, noTimeout));
            }
        }
    }

    private void AddJob(JobData jobData)
    {
        //Probably performance (allocation) hungry, figure out if really needed.
        if (NetworkedJobs.Any(nj => nj.NetId == jobData.NetID || nj.Job.ID == jobData.ID))
        {
            Multiplayer.LogWarning($"Duplicate job in NSC.AddJob [{jobData.ID}, {jobData.NetID}], this shouldn't have happened!", true);
            return;
        }

        DelayedJobs.Remove(jobData.NetID);
        TimeoutJobs.Remove(jobData.NetID);
        PendingJobs.Remove(jobData.NetID);

        var newJobData = JobData.ToJob(jobData); //contains JobsManager.RegisterGeneratedJob() call

        Job newJob = newJobData.newJob;
        var netIdToTask = newJobData.netIdToTask;

        var carNetIds = jobData.GetCarsWithID();

        NetworkedJob networkedJob = CreateNetworkedJob(newJob, jobData.NetID, carNetIds, netIdToTask);
        NetworkedJobs.Add(networkedJob);

        switch (networkedJob.Job.State)
        {
            case JobState.Available:
                StationController.logicStation.AddJobToStation(newJob);
                GenerateOverview(networkedJob, jobData.ItemNetID, jobData.ItemPosition);
                Multiplayer.LogDebug(() => $"AddJob({jobData.ID}, state:{JobState.Available}) Starting plate update {newJob.ID} count: {jobData.GetCars().Count}");
                UpdateCarPlates(carNetIds.Values.ToArray(), newJob.ID);
                break;

            case JobState.InProgress:
                BaseNotActiveJobAdd(newJob, jobData.StartTime, jobData.FinishTime);
                GenerateBooklet(networkedJob, jobData.ItemNetID);
                Multiplayer.LogDebug(() => $"AddJob({jobData.ID}, state:{JobState.InProgress}) Starting plate update {newJob.ID} count: {jobData.GetCars().Count}");
                UpdateCarPlates(carNetIds.Values.ToArray(), newJob.ID);
                break;

            case JobState.Completed:
                BaseNotActiveJobAdd(newJob, jobData.StartTime, jobData.FinishTime);
                JobsManager.Instance.CompleteTheJob(newJob);
                GenerateReport(networkedJob, jobData.ItemNetID);
                break;

            case JobState.Abandoned:
                BaseNotActiveJobAdd(newJob, jobData.StartTime, jobData.FinishTime);
                JobsManager.Instance.AbandonJob(newJob);
                break;

            case JobState.Failed:
                newJob.ExpireJob();
                break;

            case JobState.Expired:
                newJob.ExpireJob();
                break;

                /*default:
                    //we don't need to update anything, so we'll return
                    //Maybe item sync will require knowledge of the job for expired/failed/completed reports, but we currently only sync these for connected players
                    return;*/
        }

        Multiplayer.Log($"Added NetworkedJob [{newJob.ID}, {jobData.NetID}] to NetworkedStationController {StationController.logicStation.ID}");
    }

    private void BaseNotActiveJobAdd(Job newJob, float startTime, float finishTime)
    {
        StationController.logicStation.AddJobToStation(newJob);
        StationController.processedNewJobs.Add(newJob);
        JobsManager.Instance.TakeJob(newJob, true); //take job as if loaded from save to prevent debt controller kicking in
        UpdateJobAndTaskTimes(newJob, startTime, finishTime, true);
    }

    private static void UpdateJobAndTaskTimes(Job newJob, float startTime, float finishTime, bool overwriteTimes = false)
    {
        newJob.tasks.ForEach(jt => NetworkedTask.DoOnActualTask(jt, (t => { if (overwriteTimes) t.taskStartTime = startTime; if (overwriteTimes) t.taskFinishTime = finishTime; }), alsoOnParallelAndSequential: true));
        newJob.startTime = startTime;
        newJob.finishTime = finishTime;
    }

    private IEnumerator DelayCreateJob(JobData jobData, bool noTimeout = false)
    {
        Multiplayer.Log($"DelayCreateJob([{jobData.ID}, {jobData.NetID}]) job type: {jobData.JobType}");
        bool timedOut = false;
        yield return NetworkedTask.AwaitConditionOrTimeout(() => CheckCarsLoaded(jobData), (noTimeout ? 10f : 5f), (noTimeout ? 1f : 0.5f), () =>
        {
            timedOut = true;
            Multiplayer.LogWarning($"Timeout waiting for cars to load for job [{jobData.ID}, {jobData.NetID}]");
            TimeoutJobs.Add(jobData.NetID);
            DelayedJobs.Remove(jobData.NetID);
            PendingJobs.Remove(jobData.NetID);
        });

        if (!timedOut && CheckCarsLoaded(jobData))
        {
            Multiplayer.LogDebug(() => $"DelayCreateJob([{jobData.ID}, {jobData.NetID}]) job type: {jobData.JobType}. Successfully created cars!");
            AddJob(jobData);
        }
    }

    private bool CheckCarsLoaded(JobData jobData)
    {
        //extract all cars from the job and verify they have been initialised
        foreach (var carNetId in jobData.GetCars())
        {
            if (!NetworkedTrainCar.TryGet(carNetId, out NetworkedTrainCar car) || !car.Client_Initialized)
            {
                //car not spawned or not yet initialised
                return false;
            }
        }

        return true;
    }

    private NetworkedJob CreateNetworkedJob(Job job, ushort netId, Dictionary<string, ushort> carNetIds, Dictionary<ushort, Task> netIdToTask)
    {
        NetworkedJob networkedJob = new GameObject($"NetworkedJob {job.ID}").AddComponent<NetworkedJob>();
        networkedJob.NetId = netId;
        networkedJob.Initialize(job, this);
        networkedJob.SetTasksFromServer(netIdToTask);
        //duplicateNetJob.OnJobDirty += OnJobDirty;
        networkedJob.JobCars = carNetIds;
        return networkedJob;
    }

    public void RequestAdditionalJobs(bool generateJobs)
    {
        var present = NetworkedJobs.Select(nj => nj.NetId).Union(PendingJobs).Union(DelayedJobs).ToArray();
        Multiplayer.Log($"Client asking for {(generateJobs ? "generating" : "")} jobs in {this.StationController.logicStation.ID}");
        NetworkLifecycle.Instance.Client.SendJobsRequest(this, present, generateJobs, []);
    }

    public static void RequestSpecificJobs(IEnumerable<ushort> jobIds, NetworkedStationController netSC)
    {
        var jobsToAskFor = jobIds.Except(PendingJobs).Except(DelayedJobs).ToArray();
        PendingJobs.UnionWith(jobsToAskFor);
        if (jobsToAskFor.Count() < 1) return;
        Multiplayer.Log($"Client asking for job with netIds {string.Join(", ", jobsToAskFor)} in {netSC?.StationController?.logicStation.ID}");
        NetworkLifecycle.Instance.Client.SendJobsRequest(netSC, [], false, jobsToAskFor.ToArray());
    }

    public IEnumerator UpdateJobs(JobUpdateStruct[] jobs)
    {
        Coroutine[] coroutines = jobs.Select(j => StartCoroutine(UpdateJob(j))).ToArray();
        foreach (var coroutine in coroutines)
            yield return coroutine;
    }

    private IEnumerator UpdateJob(JobUpdateStruct job)
    {
        if (DelayedJobs.Contains(job.JobNetID))
        {
            Multiplayer.LogDebug(() => $"Job with netId {job.JobNetID} is delayed in its creation, will wait with updating");
            yield return NetworkedTask.AwaitConditionOrTimeout(() => !DelayedJobs.Contains(job.JobNetID), 20f, 0.5f, () => Multiplayer.LogWarning($"NetworkedStationController.UpdateJob timed out waiting for delayed job with netId {job.JobNetID}"));
        }

        if (!NetworkedJob.Get(job.JobNetID, out NetworkedJob netJob))
        {
            Multiplayer.LogWarning($"Unknown or invalid jobNetId {job.JobNetID}, asking server to re-send job and waiting for it with update!", true);
            RequestSpecificJobs([job.JobNetID], this);
            yield return NetworkedTask.AwaitConditionOrTimeout((() => !PendingJobs.Contains(job.JobNetID)), 40f, 0.5f, () => Multiplayer.LogWarning($"NetworkedStationController.UpdateJob timed out waiting for pending job with netId {job.JobNetID}"));
        }

        yield return null;

        if (DelayedJobs.Contains(job.JobNetID))
        {
            Multiplayer.LogDebug(() => $"Job with netId {job.JobNetID} is delayed in its creation after re-request, will wait with updating");
            yield return NetworkedTask.AwaitConditionOrTimeout(() => !DelayedJobs.Contains(job.JobNetID), 20f, 0.5f, () => Multiplayer.LogWarning($"NetworkedStationController.UpdateJob timed out waiting for delayed and re-requested job with netId {job.JobNetID}"));
        }

        if (!NetworkedJob.Get(job.JobNetID, out netJob))
        {
            Multiplayer.LogWarning($"NetworkedStationController.UpdateJob Delayed and re-requested job with netId {job.JobNetID} still not loaded, skipping update!", true);
            PendingJobs.Remove(job.JobNetID);
            TimeoutJobs.Add(job.JobNetID);
            yield break;
        }

        yield return null;
        if (netJob == null) yield break;

        UpdateJobState(netJob, job);
        UpdateJobOverviewOrBooklet(netJob, job);
    }

    private void UpdateJobState(NetworkedJob netJob, JobUpdateStruct job)
    {
        if (netJob.Job.State != job.JobState)
        {
            netJob.Job.State = job.JobState;
            HandleJobStateChange(netJob, job);
        }
        else if (netJob.ShouldPrintProgressReport && job.Cause == NetworkedJob.DirtyCause.JobReport)
        {
            GenerateReport(netJob, job.ItemNetID, (job.ValidationStationId != 0 && Get(job.ValidationStationId, out var netStation)) ? netStation.JobValidator : null);
            netJob.ShouldPrintProgressReport = false;
        }
    }

    private void UpdateJobOverviewOrBooklet(NetworkedJob netJob, JobUpdateStruct job)
    {
        Multiplayer.Log($"UpdateJobOverviewOrBooklet({netJob.Job.ID}) State: {job.JobState}, ItemNetId: {job.ItemNetID}");
        if (job.ItemNetID != 0)
        {
            if (job.JobState == JobState.Available && job.Cause == NetworkedJob.DirtyCause.JobOverview && (netJob.JobOverview == null || netJob.JobOverview.NetId != job.ItemNetID))
                GenerateOverview(netJob, job.ItemNetID, job.ItemPositionData);
            else if (job.JobState == JobState.InProgress && job.Cause == NetworkedJob.DirtyCause.JobBooklet && (netJob.JobBooklet == null || netJob.JobBooklet.NetId != job.ItemNetID))
                GenerateBooklet(netJob, job.ItemNetID);
        }
    }

    private void HandleJobStateChange(NetworkedJob netJob, JobUpdateStruct updateData)
    {
        JobValidator validator = null;
        string jobIdStr = $"[{netJob?.Job?.ID}, {netJob.NetId}]";

        NetworkLifecycle.Instance.Client.LogDebug(() => $"HandleJobStateChange({jobIdStr}) Current state: {netJob?.Job?.State}, New state: {updateData.JobState}, ValidationStationNetId: {updateData.ValidationStationId}, ItemNetId: {updateData.ItemNetID}");

        bool shouldPrint = updateData.JobState == JobState.InProgress || updateData.JobState == JobState.Completed;
        bool canPrint = true;

        if (shouldPrint)
        {
            if (updateData.ValidationStationId != 0 && Get(updateData.ValidationStationId, out var netStation) && netStation.JobValidator != null)
            {
                validator = netStation.JobValidator;
            }
            else
            {
                NetworkLifecycle.Instance.Client.LogError($"HandleJobStateChange({jobIdStr}) Validator not found or data missing! Validator ID: {updateData.ValidationStationId}");
                canPrint = false;
            }

            if (updateData.ItemNetID == 0)
            {
                NetworkLifecycle.Instance.Client.LogError($"HandleJobStateChange({jobIdStr}) Missing item data!");
                canPrint = false;
            }
        }

        UpdateJobAndTaskTimes(netJob.Job, updateData.StartTime, updateData.FinishTime);

        bool printed = false;
        switch (netJob.Job.State)
        {
            case JobState.InProgress:
                JobsManager.Instance.TakeJob(netJob.Job, true); //take job as if loaded from save to prevent debt controller kicking in, have to overwrite the times again, as they fall to 0 if no other job is active
                UpdateJobAndTaskTimes(netJob.Job, updateData.StartTime, updateData.FinishTime, true);

                if (canPrint && netJob.JobBooklet == null)
                {
                    GenerateBooklet(netJob, updateData.ItemNetID, validator);
                    printed = true;
                }
                netJob.DestroyJobOverview();
                break;

            case JobState.Completed:
                if (JobsManager.Instance.currentJobs.Contains(netJob.Job))
                {
                    JobsManager.Instance.CompleteTheJob(netJob.Job);
                }
                else
                {
                    Multiplayer.LogWarning($"Job [{netJob.Job.ID}, {netJob.NetId}] is not in JobsManager.currentJobs, job probably wasn't synced properly, trying to complete manually!", true);
                    BaseNotActiveJobAdd(netJob.Job, updateData.StartTime, updateData.FinishTime);
                    JobsManager.Instance.CompleteTheJob(netJob.Job);
                }
                if (canPrint)
                {
                    GenerateReport(netJob, updateData.ItemNetID, validator);
                    printed = true;
                }
                UpdateCarPlates(netJob.JobCars.Values.ToArray(), string.Empty);
                netJob.DestroyJobBooklet();
                break;

            case JobState.Abandoned:
                if (JobsManager.Instance.currentJobs.Contains(netJob.Job))
                {
                    JobsManager.Instance.AbandonJob(netJob.Job);
                }
                else
                {
                    Multiplayer.LogWarning($"Job [{netJob.Job.ID}, {netJob.NetId}] is not in JobsManager.currentJobs, job probably wasn't synced properly, trying to abandon manually!", true);
                    BaseNotActiveJobAdd(netJob.Job, updateData.StartTime, updateData.FinishTime);
                    JobsManager.Instance.AbandonJob(netJob.Job);
                }
                UpdateCarPlates(netJob.JobCars.Values.ToArray(), string.Empty);
                break;

            case JobState.Expired:
                netJob.Job.ExpireJob();
                JobsManager.Instance.currentJobs.Remove(netJob.Job);
                netJob.DestroyJobOverview();

                UpdateCarPlates(netJob.JobCars.Values.ToArray(), string.Empty);
                break;

            default:
                Multiplayer.LogError($"HandleJobStateChange({jobIdStr}) Unrecognised Job State: {updateData.JobState}", true);
                break;
        }

        if (printed)
        {
            netJob.ValidatorResponseReceived = true;
            netJob.ValidationAccepted = true;
            validator.jobValidatedSound.Play(validator.bookletPrinter.spawnAnchor.position, 1f, 1f, 0f, 1f, 500f, default, null, validator.transform, false, 0f, null);
        }
    }

    //Why is it here if never used?
    public void RemoveJob(NetworkedJob job)
    {
        if (availableJobs.Contains(job.Job))
            availableJobs.Remove(job.Job);

        if (takenJobs.Contains(job.Job))
            takenJobs.Remove(job.Job);

        if (completedJobs.Contains(job.Job))
            completedJobs.Remove(job.Job);

        if (abandonedJobs.Contains(job.Job))
            abandonedJobs.Remove(job.Job);

        job.DestroyJobOverview();
        job.DestroyJobBooklet();

        job.ClearReports();

        JobsManager.Instance.UnregisterJob(job.Job);

        NetworkedJobs.Remove(job);
        GameObject.Destroy(job);
    }

    //!Sometimes unreliable - potentially move this over to a server authoritative model, send packet to change when host fires TrainCar.UpdateJobIdOnCarPlates()
    public static void UpdateCarPlates(IEnumerable<ushort> carNetIds, string jobId)
    {
        if (carNetIds == null || carNetIds.Count() == 0)
            return;

        if (!CarPlateUpdates.Enqueue(new(carNetIds, jobId)))
            Multiplayer.Log($"Car plate update to {jobId} for cars with netIds {string.Join(", ", carNetIds)} already scheduled!");

        UpdateCarPlatesRoutine ??= CoroutineManager.Instance.StartCoroutine(UpdateCarPlatesCoro());
    }

    private static IEnumerator UpdateCarPlatesCoro()
    {
        try
        {
            while (CarPlateUpdates.Count > 0)
            {
                if (!CarPlateUpdates.TryDequeue(out var cpu))
                {
                    yield return null;
                    continue;
                }
                else
                {
                    var (carNetIds, jobId) = cpu;
                    if (carNetIds == null)
                    {
                        yield return null;
                        continue;
                    }

                    Multiplayer.LogDebug(() => $"UpdateCarPlates({jobId}) carNetIds: [{string.Join(", ", carNetIds)}]");

                    foreach (ushort carNetId in carNetIds)
                    {
                        int frameCounter = 0;
                        TrainCar trainCar = null;

                        while (frameCounter < MAX_FRAMES)
                        {
                            if (NetworkedTrainCar.TryGet(carNetId, out trainCar) &&
                                trainCar != null &&
                                trainCar.trainPlatesCtrl?.trainCarPlates != null &&
                                trainCar.trainPlatesCtrl.trainCarPlates.Count > 0)
                            {
                                //check if car wasn't made part of another newJob in the meantime
                                if (string.IsNullOrEmpty(jobId))
                                {
                                    Job newJob = JobsManager.Instance.GetJobOfCar(trainCar.logicCar);
                                    if (newJob != null)
                                    {
                                        Multiplayer.Log($"UpdateCarPlates({jobId}), car {trainCar.ID} takes part in another job {newJob.ID}, won't clear plates");
                                        break;
                                    }
                                }

                                //Multiplayer.LogDebug(() => $"UpdateCarPlates({jobId}) car: {carNetId}, frameCount: {frameCounter}. Calling Update");
                                trainCar.UpdateJobIdOnCarPlates(jobId);
                                break;
                            }

                            Multiplayer.LogDebug(() => $"UpdateCarPlates({jobId}) car: {carNetId}, frameCount: {frameCounter}. Incrementing frames");
                            frameCounter++;
                            yield return WaitFor.EndOfFrame;
                        }

                        if (frameCounter >= MAX_FRAMES)
                        {
                            Multiplayer.LogError($"Failed to update plates for car [{trainCar?.ID}, {carNetId}] (Job: {jobId}) after {frameCounter} frames", true);
                            yield return null;
                        }
                    }
                }

                yield return null;
            }
        }
        finally
        {
            UpdateCarPlatesRoutine = null;
        }
    }

    public static IEnumerator BeepMultiple(JobValidator validator, int timesToBeep)
    {
        for (int i = 0; i < timesToBeep; i++)
        {
            validator.bookletPrinter.PlayErrorSound();
            yield return WaitFor.SecondsRealtime(1);
        }
    }

    private void GenerateOverview(NetworkedJob networkedJob, ushort itemNetId, ItemPositionData posData)
    {
        if (itemNetId == 0)
        {
            Multiplayer.LogWarning($"GenerateOverview[{networkedJob.Job.ID}] has a zero itemNetId, overview will be missing!", true);
            return;
        }

        if (StationController.processedNewJobs.Add(networkedJob.Job))
        {
            Multiplayer.Log($"GenerateOverview([{networkedJob.Job.ID},{networkedJob.Job.jobType}], {itemNetId}) Position: {posData.Position}, Less currentMove: {posData.Position + WorldMover.currentMove}");
            JobOverview jobOverview = BookletCreator.CreateJobOverview(networkedJob.Job, posData.Position + WorldMover.currentMove, posData.Rotation, WorldMover.OriginShiftParent);
            OverviewInit(networkedJob, itemNetId, jobOverview);
        }
        else
        {
            Multiplayer.LogWarning($"GenerateOverview() Job [{networkedJob.Job.ID}, {networkedJob.NetId}] already has an overview, this shouldn't happen!" + Environment.StackTrace);
            if (JobOverview_Patch.JobToJobOverview.TryGetValue(networkedJob.Job, out var overview))
            {
                OverviewInit(networkedJob, itemNetId, overview);
            }
            else
            {
                Multiplayer.LogError($"Overview is not in dict, but SC.processedNewJobs has the job, this shouldn't happen! Creating one anew.", true);
                Multiplayer.Log($"GenerateOverview([{networkedJob.Job.ID},{networkedJob.Job.jobType}], {itemNetId}) Position: {posData.Position}, Less currentMove: {posData.Position + WorldMover.currentMove}");
                JobOverview jobOverview = BookletCreator.CreateJobOverview(networkedJob.Job, posData.Position + WorldMover.currentMove, posData.Rotation, WorldMover.OriginShiftParent);
                OverviewInit(networkedJob, itemNetId, jobOverview);
            }
        }
    }

    private void OverviewInit(NetworkedJob networkedJob, ushort itemNetId, JobOverview jobOverview)
    {
        NetworkedItem netItem = jobOverview.GetOrAddComponent<NetworkedItem>();
        netItem.Initialize(jobOverview, itemNetId, false);
        networkedJob.JobOverview = netItem;
        StationController.spawnedJobOverviews.Add(jobOverview);
    }

    private void GenerateBooklet(NetworkedJob networkedJob, ushort itemNetId, JobValidator validator = null)
    {
        if (itemNetId == 0)
        {
            Multiplayer.LogWarning($"GenerateBooklet[{networkedJob.Job.ID}] has a zero itemNetId, booklet will be missing!", true);
            return;
        }

        if (networkedJob.JobBooklet != null && networkedJob.JobBooklet.NetId == itemNetId)
        {
            Multiplayer.LogWarning($"GenerateBooklet[{networkedJob.Job.ID}] ran even though a booklet with that netId already exists, not generating another one!");
            return;
        }

        var duplicate = JobBooklet.allExistingJobBooklets.FirstOrDefault(b => (b.job?.ID == networkedJob.Job.ID || b.jobIdLoadedData == networkedJob.Job.ID));

        if (duplicate != null)
        {
            Multiplayer.LogWarning($"GenerateBooklet[{networkedJob.Job.ID}] ran even though a booklet for that job already exists, deleting that one!");
            duplicate.DestroyJobBooklet();
        }

        validator ??= JobValidator;

        if (validator == null)
        {
            Multiplayer.LogWarning($"Cannot print Booklet for {networkedJob.Job.ID}, JobValidator is null.");
            return;
        }

        Multiplayer.Log($"GenerateBooklet([{networkedJob.Job.ID},{networkedJob.Job.jobType}], {itemNetId}) at {this.StationController.logicStation.ID} booklet printer");
        JobBooklet jobBooklet = BookletCreator.CreateJobBooklet(networkedJob.Job, validator.bookletPrinter.spawnAnchor.position, validator.bookletPrinter.spawnAnchor.rotation, WorldMover.OriginShiftParent, true);
        validator.bookletPrinter.Print(true);
        NetworkedItem netItem = jobBooklet.GetOrAddComponent<NetworkedItem>();
        netItem.Initialize(jobBooklet, itemNetId, false);
        networkedJob.JobBooklet = netItem;
    }

    private void GenerateReport(NetworkedJob networkedJob, ushort itemNetId, JobValidator validator = null)
    {
        if (itemNetId == 0)
        {
            Multiplayer.LogWarning($"GenerateReport[{networkedJob.Job.ID}] has a zero itemNetId, report will be missing!");
            return;
        }

        validator ??= JobValidator;

        if (validator == null)
        {
            Multiplayer.LogWarning($"Cannot print Booklet for {networkedJob.Job.ID}, JobValidator is null.");
            return;
        }

        Multiplayer.Log($"GenerateReport([{networkedJob.Job.ID},{networkedJob.Job.jobType}], {itemNetId}) at {this.StationController.logicStation.ID} booklet printer");
        DisplayableDebt displayableDebt = JobDebtController.Instance.LastStagedJobDebt; //debts are not synced currently, only host is reliable, the is here just so the report can be generated
        JobReport jobReport = BookletCreator.CreateJobReport(networkedJob.Job, displayableDebt, validator.bookletPrinter.spawnAnchor.position, validator.bookletPrinter.spawnAnchor.rotation, WorldMover.OriginShiftParent);
        validator.bookletPrinter.Print(true);
        NetworkedItem netItem = jobReport.GetOrAddComponent<NetworkedItem>();
        netItem.Initialize(jobReport, itemNetId, false);
        networkedJob.JobReport = netItem;
    }
    #endregion
}
