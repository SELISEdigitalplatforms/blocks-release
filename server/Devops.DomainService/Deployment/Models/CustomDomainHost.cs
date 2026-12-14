using System.Text.RegularExpressions;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Models.Request;

namespace Devops.DomainService.Deployment.Models;

/// <summary>
/// One custom domain reduced to its host, the form every comparison uses. Stored values come in several shapes
/// (<c>https://host</c> from the OS, whatever was typed from the CLI, a trailing slash or dot), so two values name
/// the same domain exactly when their hosts are equal.
/// </summary>
public static class CustomDomainHost
{
    /// <summary>The longest host name DNS allows.</summary>
    public const int MaxLength = 253;
    private const int MaxLabelLength = 63;
    private const string StoredScheme = "https://";

    /// <summary>
    /// Trims and lowercases, removes a leading <c>http://</c> or <c>https://</c>, then one trailing <c>/</c> and
    /// then one trailing <c>.</c>. The result is the host; null or blank gives an empty string.
    /// </summary>
    public static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        // Non-ASCII is refused before lowercasing: case folding can turn some (the Kelvin sign) into ASCII letters.
        if (trimmed.Any(c => c > '\u007f'))
            return trimmed;
        var host = trimmed.ToLowerInvariant();
        if (host.StartsWith("https://", StringComparison.Ordinal))
            host = host["https://".Length..];
        else if (host.StartsWith("http://", StringComparison.Ordinal))
            host = host["http://".Length..];
        if (host.EndsWith('/'))
            host = host[..^1];
        if (host.EndsWith('.'))
            host = host[..^1];
        return host;
    }

    /// <summary>
    /// True for a host name the Ingress can serve: at most 253 characters, at least two labels, each label 1-63
    /// characters of <c>a-z</c>, <c>0-9</c> and <c>-</c>, neither starting nor ending with <c>-</c>. Commas, spaces,
    /// ports, paths, <c>*</c>, <c>_</c> and non-ASCII characters are refused (Unicode names go in their xn-- form).
    /// </summary>
    public static bool IsValid(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > MaxLength)
            return false;
        var labels = host.Split('.');
        return labels.Length >= 2 && labels.All(IsValidLabel);
    }

    private static bool IsValidLabel(string label) =>
        label.Length is > 0 and <= MaxLabelLength
        && label[0] != '-'
        && label[^1] != '-'
        && label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>The stored form of a host: <c>https://host</c>.</summary>
    public static string ToStored(string host) => StoredScheme + host;

    /// <summary>
    /// The repository's custom domains as stored, primary first: <see cref="Repo.CustomDeploymentUrls"/> when it has
    /// entries, otherwise the single <see cref="Repo.CustomDeploymentUrl"/> of a document written before the list existed.
    /// </summary>
    public static IReadOnlyList<string> StoredUrls(IReadOnlyCollection<string>? urls, string? single)
    {
        if (urls is { Count: > 0 })
            return urls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    /// <inheritdoc cref="StoredUrls(IReadOnlyCollection{string}, string)"/>
    public static IReadOnlyList<string> StoredUrls(Repo? repo) =>
        repo is null ? [] : StoredUrls(repo.CustomDeploymentUrls, repo.CustomDeploymentUrl);

    /// <summary>The distinct non-empty hosts of <paramref name="values"/>, in order.</summary>
    public static List<string> Hosts(IEnumerable<string?> values) =>
        values.Select(Normalize).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The values a <c>repo-update</c> entry asks for, as sent: the full list when <c>CustomDeploymentDomains</c> is
    /// present (even empty), else the single domain, else nothing (null: leave the repository unchanged).
    /// </summary>
    public static IReadOnlyList<string?>? Requested(RepoWithDomain entry)
    {
        if (entry.CustomDeploymentDomains is not null)
            return entry.CustomDeploymentDomains;
        return string.IsNullOrWhiteSpace(entry.CustomDeploymentDomain) ? null : [entry.CustomDeploymentDomain];
    }

    /// <summary>
    /// A case-insensitive pattern matching every stored form of <paramref name="host"/>: optional scheme, optional
    /// trailing dot and slash, surrounding spaces. Lets a query find old rows without rewriting them.
    /// </summary>
    public static string StoredFormPattern(string host) =>
        $@"^\s*(https?://)?{Regex.Escape(host)}\.?/?\s*$";
}
