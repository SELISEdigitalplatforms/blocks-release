namespace Devops.DomainService.VersionControlSystems.Models;

/// <summary>
/// The full name of a GitHub repository, <c>owner/name</c>. Only the format is checked: any account or
/// organization is accepted, and GitHub decides whether the caller's connection can see the repository.
/// </summary>
public static class GithubRepoName
{
    /// <summary>What a caller is told when the value is not a full repository name.</summary>
    public const string InvalidMessage = "repo must be the full repository name, owner/name.";

    /// <summary>
    /// True for exactly two parts separated by one <c>/</c>, each made of ASCII letters, digits, <c>-</c>,
    /// <c>_</c> and <c>.</c>, and neither being <c>.</c> or <c>..</c>.
    /// </summary>
    public static bool IsValid(string? fullName)
    {
        var parts = (fullName ?? string.Empty).Split('/');
        return parts.Length == 2 && parts.All(IsValidPart);
    }

    private static bool IsValidPart(string part) =>
        part.Length > 0
        && part is not ("." or "..")
        && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
