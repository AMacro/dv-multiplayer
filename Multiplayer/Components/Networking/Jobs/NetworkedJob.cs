using DV.Booklets;
using DV.Booklets.Rendered;
using DV.CabControls;
using DV.InventorySystem;
using DV.Logic.Job;
using DV.RenderTextureSystem;
using DV.RenderTextureSystem.BookletRender;
using DV.Utils;
using Multiplayer.Components.Networking.World;
using Multiplayer.ModCompatibility;
using Multiplayer.Networking.Data.Jobs;
using Multiplayer.Patches.Jobs;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace Multiplayer.Components.Networking.Jobs;

public class NetworkedJob : IdMonoBehaviour<ushort, NetworkedJob>
{
    #region Lookup Cache

    private static readonly Dictionary<Job, NetworkedJob> jobToNetworkedJob = [];
    private static readonly Dictionary<string, NetworkedJob> jobIdToNetworkedJob = [];
    private static readonly Dictionary<string, Job> jobIdToJob = [];

    public static bool Get(ushort netId, out NetworkedJob obj)
    {
        bool b = Get(netId, out IdMonoBehaviour<ushort, NetworkedJob> rawObj);
        obj = (NetworkedJob)rawObj;
        return b;
    }

    public static bool TryGetJob(ushort netId, out Job obj)
    {
        bool b = Get(netId, out NetworkedJob networkedJob);
        obj = b ? networkedJob.Job : null;
        return b;
    }

    public static bool TryGetFromJob(Job job, out NetworkedJob networkedJob)
    {
        return jobToNetworkedJob.TryGetValue(job, out networkedJob);
    }

    public static bool TryGetFromJobId(string jobId, out NetworkedJob networkedJob)
    {
        return jobIdToNetworkedJob.TryGetValue(jobId, out networkedJob);
    }

    public static bool TryGetNetId(Job job, out ushort netId)
    {
        if (TryGetFromJob(job, out var networkedJob))
        {
            netId = networkedJob.NetId;
            return true;
        }

        netId = 0;
        return false;
    }

    #endregion

    private static readonly Dictionary<Job, List<Task>> pendingJobTasks = [];

    protected override bool IsIdServerAuthoritative => true;
    public enum DirtyCause
    {
        JobOverview,
        JobBooklet,
        JobReport,
        JobState
    }

    public Job Job { get; private set; }
    public NetworkedStationController Station { get; private set; }

    private NetworkedItem _jobOverview;

    public NetworkedItem JobOverview
    {
        get => _jobOverview;
        set
        {
            if (value != null && value.GetTrackedItem<JobOverview>() == null)
                return;

            _jobOverview = value;

            if (value != null)
            {
                Cause = DirtyCause.JobOverview;
                OnJobDirty?.Invoke(this);
            }
        }
    }

    private NetworkedItem _jobBooklet;

    public NetworkedItem JobBooklet
    {
        get => _jobBooklet;
        set
        {
            if (value != null && value.GetTrackedItem<JobBooklet>() == null)
                return;

            _jobBooklet = value;
            if (value != null)
            {
                Cause = DirtyCause.JobBooklet;
                OnJobDirty?.Invoke(this);
            }
        }
    }
    private NetworkedItem _jobReport;
    public NetworkedItem JobReport
    {
        get => _jobReport;
        set
        {
            if (value != null && value.GetTrackedItem<JobReport>() == null)
                return;

            _jobReport = value;
            if (value != null)
            {
                Cause = DirtyCause.JobReport;
                OnJobDirty?.Invoke(this);
            }
        }
    }

    private readonly List<NetworkedItem> JobReports = [];

    public Guid OwnedBy { get; set; } = Guid.Empty;
    public JobValidator JobValidator { get; set; }

    public bool ValidatorRequestSent { get; set; } = false;
    public bool ValidatorResponseReceived { get; set; } = false;
    public bool ValidationAccepted { get; set; } = false;
    public ValidationType ValidationType { get; set; }
    public bool ShouldPrintProgressReport { get; set; } = false;

    public DirtyCause Cause { get; private set; }

    public Action<NetworkedJob> OnJobDirty;

    public Dictionary<string, ushort> JobCars = [];


    private bool tasksInitialized = false;

    protected override void Awake()
    {
        base.Awake();
    }

    protected void Start()
    {
        if (Job != null)
        {
            AddToCache();
        }
        else
        {
            Multiplayer.LogError($"NetworkedJob Start(): Job is null for {gameObject.name}");
        }
    }

    public void Initialize(Job job, NetworkedStationController station)
    {
        Job = job;
        Station = station;

        transform.SetParent(station.transform);

        // Setup handlers
        job.JobTaken += OnJobTaken;
        job.JobAbandoned += OnJobAbandoned;
        job.JobCompleted += OnJobCompleted;
        job.JobExpired += OnJobExpired;

        if (PersistentJobs.Active && NetworkLifecycle.Instance.IsHost())
        {
            PersistentJobs.OnTrackChanged += OnJobTrackChanged;
            PersistentJobs.OnCarChanged += OnJobCarChanged;
        }

        // If this is called after Start(), we need to add to cache here
        if (gameObject.activeInHierarchy)
        {
            AddToCache();
        }

        // Check for any pending tasks that were added before the NetworkedJob was created
        if (pendingJobTasks.TryGetValue(job, out var taskList) && taskList != null)
        {
            pendingJobTasks.Remove(job);

            //Multiplayer.LogDebug(() => $"NetworkedJob.Initialize(): Found {taskList.Count} pending tasks for jobId {job.ID}");

            foreach (var task in taskList)
                CreateNetworkedTask(task);
        }

        tasksInitialized = true;

        //Multiplayer.LogDebug(() => $"NetworkedJob.Initialize(): Initialized NetworkedJob for jobId {job.ID} with {Job.tasks.Count} tasks");
    }

    private void AddToCache()
    {
        jobToNetworkedJob[Job] = this;
        jobIdToNetworkedJob[Job.ID] = this;
        jobIdToJob[Job.ID] = Job;
        //Multiplayer.Log($"NetworkedJob added to cache: {Job.ID}");
    }

    public static void EnqueueTask(Task task, Job job)
    {
        if (TryGetFromJob(job, out var netJob) || netJob != null && netJob.tasksInitialized)
        {
            Multiplayer.LogDebug(() => $"NetworkedJob.EnqueueTask(): Creating task immediately for jobId {task.Job.ID}");
            netJob.CreateNetworkedTask(task);
            return;
        }

        Multiplayer.LogDebug(() => $"NetworkedJob.EnqueueTask(): Enqueuing task for later creation for jobId {task.Job.ID}");

        if (!pendingJobTasks.TryGetValue(task.Job, out var taskList))
        {
            taskList = [];
            pendingJobTasks[task.Job] = taskList;
        }
        taskList.Add(task);
    }

    public void SetTasksFromServer(Dictionary<ushort, Task> netIdToTask)
    {
        if (netIdToTask == null)
        {
            Multiplayer.LogError($"NetworkedJob.SetTasksFromServer(): netIdToTask is null for jobId {Job?.ID}");
            return;
        }

        foreach (var kvp in netIdToTask)
        {
            CreateNetworkedTask(kvp.Value, kvp.Key);
        }
    }

    private void CreateNetworkedTask(Task task, ushort netId = 0)
    {
        if (task == null)
        {
            Multiplayer.LogError($"NetworkedJob.CreateNetworkedTask(): Task is null for jobId {Job?.ID}");
            return;
        }

        NetworkedTask taskObj = new GameObject().AddComponent<NetworkedTask>();
        taskObj.Initialize(task, this, netId);
        taskObj.name = $"{Job.ID}-{taskObj.NetId}";
        taskObj.transform.SetParent(transform);
    }

    private void OnJobTaken(Job job, bool viaLoadGame)
    {
        if (viaLoadGame)
            return;

        Cause = DirtyCause.JobState;
        OnJobDirty?.Invoke(this);
    }

    private void OnJobAbandoned(Job job)
    {
        Cause = DirtyCause.JobState;
        OnJobDirty?.Invoke(this);
        if (!NetworkLifecycle.Instance.IsHost()) JobsManager.Instance.UnregisterJob(job);
    }

    private void OnJobCompleted(Job job)
    {
        Cause = DirtyCause.JobState;
        OnJobDirty?.Invoke(this);
        if (!NetworkLifecycle.Instance.IsHost()) JobsManager.Instance.UnregisterJob(job);
    }

    private void OnJobExpired(Job job)
    {
        Cause = DirtyCause.JobState;
        OnJobDirty?.Invoke(this);
        if (!NetworkLifecycle.Instance.IsHost()) JobsManager.Instance.UnregisterJob(job);
        DestroyJobOverview();
    }

    private void OnJobTrackChanged(Job job)
    {
        if (job.ID == Job.ID)
        {
            foreach (var task in job.tasks)
            {
                NetworkedTask.DoOnActualTask(task, t =>
                {
                    if (NetworkedTask.TryGet(t, out var netTask))
                        netTask.UpdateDestinationTrack();
                });
            }
        }
    }

    private void OnJobCarChanged((Job, Car) jct)
    {
        if (jct.Item1 == this.Job)
        {
            Multiplayer.LogDebug(() => $"OnJobCarChanged() fired for {jct.Item2.ID} in {jct.Item1.ID}");
            CoroutineManager.Instance.Run(OnJobCarChangedDelayed(jct));
        }
    }

    private IEnumerator OnJobCarChangedDelayed((Job, Car) jct)
    {
        if (PersistentJobs.Active)
        {
            if (PersistentJobs.ResumeCoroRunning) Multiplayer.LogDebug(() => $"Cars still resuming, waiting with job car changes");

            yield return NetworkedTask.AwaitConditionOrTimeout((() => PersistentJobs.ResumeCoroRunning == false), 240, 0.5f, (() => Multiplayer.LogError($"Job car change for job {jct.Item1.ID} and car {jct.Item2.ID} not sent, timed out resuming cars!", true)));
        }
        yield return null;

        var (job, car) = jct;

        if (job.ID == Job.ID)
            foreach (var task in job.tasks)
                NetworkedTask.DoOnActualTask(task, t =>
                {
                    if (((t.GetType() != typeof(ParallelTasks)) && (t.GetType() != typeof(SequentialTasks))) && (NetworkedTask.TryGet(t, out var netTask)))
                        netTask.UpdateCar(car);
                });

        yield break;
    }

    public JobOverview ForceSpawnOverviewHost()
    {
        if (JobOverview != null) return _jobOverview.GetTrackedItem<JobOverview>();

        var stationController = this.Station.StationController;
        if (stationController.processedNewJobs.Add(this.Job))
        {
            return CreateJO(stationController);
        }
        else
        {
            if (JobOverview_Patch.JobToJobOverview.TryGetValue(this.Job, out var jobOverview) && jobOverview != null)
            {
                JobOverview_Patch.InitOverview(jobOverview, this);
                return jobOverview;
            }
            else
            {
                Multiplayer.LogWarning($"{stationController.logicStation.ID}.processedNewJobs contained {Job.ID} but overview was null, creating replacement!");
                return CreateJO(stationController);
            }
        }
    }

    private JobOverview CreateJO(StationController stationController)
    {
        PointOnPlane pointOnPlane = stationController.jobBookletSpawnSurface;
        ValueTuple<Vector3, Quaternion> valueTuple = ((pointOnPlane != null) ? pointOnPlane.GetRandomPointWithRotationOnPlane() : new ValueTuple<Vector3, Quaternion>(stationController.transform.position, stationController.transform.rotation));
        var jobOverview = BookletCreator.CreateJobOverview(this.Job, valueTuple.Item1, valueTuple.Item2, WorldMover.OriginShiftParent);
        stationController.spawnedJobOverviews.Add(jobOverview);
        return jobOverview;
    }

    public void AddReport(NetworkedItem item)
    {
        if (item == null || !item.UsefulItem)
        {
            Multiplayer.LogError($"Attempted to add a null or uninitialised report: JobId: {Job?.ID}, JobNetID: {NetId}");
            return;
        }

        Type reportType = item.TrackedItemType;
        if (reportType == typeof(JobReport) ||
               reportType == typeof(JobExpiredReport) ||
               reportType == typeof(JobMissingLicenseReport) /*||
               reportType == typeof(Debtre) ||*/
           )
        {
            JobReports.Add(item);
            Cause = DirtyCause.JobReport;
            OnJobDirty?.Invoke(this);
        }
    }

    private static readonly Dictionary<RenderedTexturesBooklet, BookletTextureRender> ActiveReRenders = new();

    public void ReRenderBooklet()
    {
        if (this.JobBooklet == null)
        {
            Multiplayer.LogError($"NetJob [{this.Job.ID}, {this.NetId}] asked to re-render booklet, but no booklet present!", true);
            return;
        }

        JobBooklet booklet = this.JobBooklet.GetTrackedItem<JobBooklet>();
        var rtBooklet = booklet?.GetComponent<RenderedTexturesBooklet>();
        if (rtBooklet == null)
            return;

        if (ActiveReRenders.TryGetValue(rtBooklet, out var prevRender) && prevRender != null)
        {
            prevRender.RequestRenderCancel();
            ActiveReRenders.Remove(rtBooklet);
        }

        // Case 1: Initial generation hasn't completed yet -> safe to cancel and use normal Render()
        if (!rtBooklet.pageBook.PagesGenerated)
        {
            if (rtBooklet.bookletTextureGenerator != null)
            {
                rtBooklet.bookletTextureGenerator.TexturesGenerated -= rtBooklet.OnBookletTexturesGenerated;
                rtBooklet.bookletTextureGenerator.RequestRenderCancel();
                rtBooklet.bookletTextureGenerator = null;
            }
            BookletCreator_Job.Render(booklet.gameObject, new Job_data(this.Job));
            return;
        }

        // Case 2: Already generated -> render into a custom callback and swap textures in place
        var renderer = UnityEngine.Object.Instantiate(
            (GameObject)Resources.Load("JobBookletRender", typeof(GameObject)),
            SingletonBehaviour<RenderTextureSystem>.Instance.transform.position,
            Quaternion.identity
        ).GetComponent<JobBookletRender>();

        void OnTexturesReady(Texture[] newTextures, BookletTextureRender source)
        {
            source.TexturesGenerated -= OnTexturesReady;
            ActiveReRenders.Remove(rtBooklet);

            if (rtBooklet == null || rtBooklet.pageBook == null)
            {
                foreach (var tex in newTextures)
                    UnityEngine.Object.Destroy(tex);
                return;
            }

            PageBook pageBook = rtBooklet.pageBook;
            if (newTextures.Length != pageBook.pages.Count)
            {
                Multiplayer.LogError($"Page count changed during re-render ({pageBook.pages.Count} -> {newTextures.Length}).");
                foreach (var tex in newTextures)
                    UnityEngine.Object.Destroy(tex);
                return;
            }

            Texture[] oldTextures = rtBooklet.textures;

            for (int i = 0; i < pageBook.pages.Count; i++)
            {
                pageBook.pages[i].renderer.material.mainTexture = newTextures[i];
            }

            pageBook.pageTextures = newTextures;
            rtBooklet.textures = newTextures;
            rtBooklet.generated = true;

            if (oldTextures != null)
            {
                foreach (var tex in oldTextures)
                    UnityEngine.Object.Destroy(tex);
            }
        }

        ActiveReRenders[rtBooklet] = renderer;
        renderer.TexturesGenerated += OnTexturesReady;

        var templateData = BookletCreator_Job.GetBookletTemplateData(new Job_data(this.Job));
        renderer.GenerateTextures(templateData.ToArray());
    }

    public void DestroyJobOverview()
    {
        JobOverview joItem = JobOverview?.GetTrackedItem<JobOverview>();

        if (joItem == null && JobOverview_Patch.JobToJobOverview.TryGetValue(this.Job, out var potJo) && potJo != null)
            joItem = potJo;

        if (joItem != null)
        {
            Station?.StationController.spawnedJobOverviews?.Remove(joItem);

            var itemBase = joItem.GetComponent<ItemBase>();
            itemBase?.ForceEndInteraction();
            itemBase?.InContainer?.RemoveItem(itemBase.gameObject, false, true);
            Inventory.Instance.DropItemFromHandsOrInventory(itemBase?.gameObject);
            joItem.DestroyJobOverview();
        }
    }

    public void DestroyJobBooklet()
    {
        JobBooklet jbItem = JobBooklet?.GetTrackedItem<JobBooklet>();

        if (jbItem != null)
        {
            var itemBase = jbItem.GetComponent<ItemBase>();
            itemBase?.ForceEndInteraction();
            itemBase?.InContainer?.RemoveItem(itemBase.gameObject, false, true);
            Inventory.Instance.DropItemFromHandsOrInventory(itemBase?.gameObject);
            jbItem.DestroyJobBooklet();
        }
    }

    public void RemoveReport(NetworkedItem item)
    {

    }

    public void ClearReports()
    {
        foreach (var report in JobReports)
        {
            Destroy(report.gameObject);
        }

        JobReports.Clear();
    }

    protected void OnDisable()
    {
        if (UnloadWatcher.isQuitting || UnloadWatcher.isUnloading)
            return;

        // Remove from lookup caches
        jobToNetworkedJob.Remove(Job);
        jobIdToNetworkedJob.Remove(Job.ID);
        jobIdToJob.Remove(Job.ID);

        // Unsubscribe from events
        Job.JobTaken -= OnJobTaken;
        Job.JobAbandoned -= OnJobAbandoned;
        Job.JobCompleted -= OnJobCompleted;
        Job.JobExpired -= OnJobExpired;

        if (PersistentJobs.Active)
        {
            PersistentJobs.OnTrackChanged -= OnJobTrackChanged;
            PersistentJobs.OnCarChanged -= OnJobCarChanged;
        }

        Destroy(this);
    }

}
