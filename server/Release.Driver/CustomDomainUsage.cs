namespace ReleaseDriver
{
    /// <summary>
    /// The answer of <see cref="IReleaseDriverService.GetCustomDomainUsageAsync"/>: whether a non-archived
    /// repository of the project serves the domain, and which one (the first by reservation order).
    /// </summary>
    public class CustomDomainUsage
    {
        public bool InUse { get; set; }
        public string? RepoId { get; set; }
        public string? RepoName { get; set; }
    }
}
