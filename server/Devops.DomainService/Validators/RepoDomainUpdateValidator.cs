using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Configuration;

namespace Devops.DomainService.Validators
{
    /// <summary>
    /// The request checks of <c>repo-update</c> that need no database (spec checks 1-4): shape, host format, hosts
    /// repeated in the request and blocked hosts. Registered as a singleton, so it holds no repository; the checks
    /// that read data run in <c>RepoCustomDomainService</c>.
    /// Failures are keyed <see cref="RequestKey"/> for the request, or by the host (the trimmed, lowercased value for
    /// a malformed one). The shape stops the request at its first failure; every domain is checked, and a host keeps
    /// only its first failure.
    /// </summary>
    public class RepoDomainUpdateValidator : AbstractValidator<RepoDomainUpdateRequest>
    {
        public const string RequestKey = "repoWithDomains";

        private readonly IConfiguration _configuration;

        public RepoDomainUpdateValidator(IConfiguration configuration)
        {
            _configuration = configuration;
            RuleFor(x => x).Custom(Validate);
        }

        private void Validate(RepoDomainUpdateRequest request, ValidationContext<RepoDomainUpdateRequest> context)
        {
            var shapeError = ShapeError(request?.repoWithDomains);
            if (shapeError is not null)
            {
                context.AddFailure(new ValidationFailure(RequestKey, shapeError));
                return;
            }

            var blocked = BlockedDomains();
            var failed = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in request!.repoWithDomains.SelectMany(e => CustomDomainHost.Requested(e) ?? []))
            {
                var (key, message) = DomainError(value, seen, blocked);
                if (message is not null && failed.Add(key))
                    context.AddFailure(new ValidationFailure(key, message));
            }
        }

        /// <summary>Check 1: R2 empty list, R3 entry without a repository id, R4 a repository listed twice.</summary>
        private static string? ShapeError(List<RepoWithDomain>? entries)
        {
            if (entries is null || entries.Count == 0)
                return "Repo domain list is required.";
            if (entries.Any(e => e is null || string.IsNullOrWhiteSpace(e.RepoId)))
                return "Each entry needs a repository id.";
            if (entries.GroupBy(e => e.RepoId.Trim(), StringComparer.Ordinal).Any(g => g.Count() > 1))
                return "Each repository can appear only once.";
            return null;
        }

        /// <summary>Checks 2-4 for one requested value, in order: D1 format, D2 repeated, D3 blocked.</summary>
        private static (string Key, string? Message) DomainError(string? value, HashSet<string> seen, string[] blocked)
        {
            var host = CustomDomainHost.Normalize(value);
            if (!CustomDomainHost.IsValid(host))
            {
                var shown = (value ?? string.Empty).Trim().ToLowerInvariant();
                return (shown, $"{shown} isn't a valid domain name.");
            }
            if (!seen.Add(host))
                return (host, $"{host} is listed more than once.");
            if (blocked.Any(b => host.Contains(b, StringComparison.OrdinalIgnoreCase)))
                return (host, $"{host} can't be used as a custom domain.");
            return (host, null);
        }

        /// <summary>
        /// The <c>BlockedCustomDeploymentDomain</c> entries, read on every request as before. Absent: nothing is
        /// blocked. Blank entries are skipped, since every host "contains" an empty string.
        /// </summary>
        private string[] BlockedDomains() =>
            (_configuration.GetSection("BlockedCustomDeploymentDomain").Get<string[]>() ?? [])
                .Where(b => !string.IsNullOrWhiteSpace(b))
                .Select(b => b.Trim())
                .ToArray();
    }
}
