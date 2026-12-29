namespace Multiplayer.Networking.Data.Jobs;

public enum ValidationType : byte
{
    JobOverview,
    JobBooklet
}

public enum JobRejectReason : byte
{
    None,
    TutorialRestricted,
    ConcurrentJobsLimit,
    MissingLicense,
    Debt
}
