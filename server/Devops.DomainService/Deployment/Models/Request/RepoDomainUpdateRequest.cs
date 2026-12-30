namespace Devops.DomainService.Deployment.Models.Request
{
    public class RepoDomainUpdateRequest
    {
        public string ProjectEnv { get; set; }
        public List<RepoWithDomain> repoWithDomains {  get; set; }
    }

    public class RepoWithDomain
    {
        public string RepoId { get; set; }
        public string RepoUrl { get; set; }

        /// <summary>
        /// One domain, for callers that send a single value. Used only when <see cref="CustomDeploymentDomains"/> is
        /// absent: a non-blank value replaces the primary (first) domain, or moves it to first place when the
        /// repository already has it; a blank or absent one leaves the repository unchanged. Nullable so that ASP.NET
        /// Core's model validation does not treat it as required: a body may send only the list.
        /// </summary>
        public string? CustomDeploymentDomain { get; set; }

        /// <summary>
        /// The repository's full, ordered list of custom domains; the first is the primary. When present (even
        /// empty) it replaces the stored list and <see cref="CustomDeploymentDomain"/> is ignored; <c>[]</c> removes
        /// every custom domain.
        /// </summary>
        public List<string>? CustomDeploymentDomains { get; set; }
    }
}
