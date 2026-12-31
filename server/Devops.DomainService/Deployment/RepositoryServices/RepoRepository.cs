using Blocks.Genesis.DataAccess.Rules;
using Blocks.Genesis.Entities.Release;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pipelines.Sockets.Unofficial.Arenas;

namespace Devops.DomainService.Deployment.RepositoryServices;

public class RepoRepository : IRepoRepository
{
    private const string ReposCollection = "Repos";
    private const string CustomDomainsCollectionName = "RepoCustomDomains";
    private const string CustomDomainsCallSite = "RepoRepository.UpdateRepoCustomDomains";
    private readonly ILogger<RepoRepository> _logger;
    private readonly IDbContextProvider _dbContextProvider;
    private readonly IConfiguration _configuration;
    private readonly IBlocksSecret _blocksSecret;
    private readonly IReleaseDataAccess _access;

    private static readonly FilterDefinition<Repo> NotArchived =
        Builders<Repo>.Filter.Ne(r => r.IsArchived, true);

    public RepoRepository(IDbContextProvider dbContextProvider, IConfiguration configuration, ILogger<RepoRepository> logger, IBlocksSecret blocksSecret, IReleaseDataAccess access)
    {
        _logger = logger;
        _dbContextProvider = dbContextProvider;
        _configuration = configuration;
        _blocksSecret = blocksSecret;
        _access = access;
    }

    public async Task<Repo?> GetRepo(string repoId)
    {
        var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        var filter = Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & NotArchived;
        // Whole document on purpose: callers pass this entity back to UpdateRepo(Repo, ...), a whole-doc replace.
        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, filter, "RepoRepository.GetRepo", useProjection: false);
        if (!scope.Granted) return null;
        return await scope.Apply(collection).FirstOrDefaultAsync();
    }

    public async Task<Repo?> GetRepo(string repoId, string tenantId)
    {
        var _dbContext = _dbContextProvider.GetDatabase(tenantId);
        var collection = _dbContext.GetCollection<Repo>(ReposCollection);
        var filter = Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & NotArchived;
        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, filter, "RepoRepository.GetRepoByTenant", tenantId);
        if (!scope.Granted) return null;
        return await scope.Apply(collection).FirstOrDefaultAsync();
    }

    public async Task<Repo?> GetRepoForView(string repoId)
    {
        var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        var filter = Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & NotArchived;
        // Masked: View column (property) rules clear what the caller may not see. Never save it back.
        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, filter, "RepoRepository.GetRepoForView");
        if (!scope.Granted) return null;
        return scope.ForView(await scope.Apply(collection).FirstOrDefaultAsync());
    }

    public async Task<Repo?> GetRepoByBranch(string tenantId, string repoFullName, string branch)
    {
        var _dbContext = _dbContextProvider.GetDatabase(tenantId);
        var collection = _dbContext.GetCollection<Repo>(ReposCollection);
        var filter = Builders<Repo>.Filter.Eq(r => r.RepoName, repoFullName) &
                     Builders<Repo>.Filter.Eq(r => r.Branch, branch) &
                     NotArchived;
        // Whole document: the webhook build passes this entity to UpdateRepo(Repo, tenantId), a whole-doc replace.
        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, filter, "RepoRepository.GetRepoByBranch", tenantId, useProjection: false);
        if (!scope.Granted) return null;
        return await scope.Apply(collection).FirstOrDefaultAsync();
    }

    public async Task<List<Repo>?> GetRepos()
    {
        var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, NotArchived, "RepoRepository.GetRepos");
        if (!scope.Granted) return new List<Repo>();
        // Only the API lists these: View column (property) rules clear what the caller may not see.
        return scope.ForView(await scope.Apply(collection).ToListAsync());
    }

    // Page bounds live here rather than in the controller so that no caller, present or
    // future, can drive this query with a negative skip or an unbounded limit.
    private const int MinPageSize = 1;
    private const int MaxPageSize = 100;

    public async Task<List<Build>?> GetRepoBuildList(
        string RepoId,
        string? branch,
        int pageNumber,
        int pageSize)
    {
        var collection = _dbContextProvider.GetCollection<Build>("Builds");

        var scope = await _access.ReadAsync(ReleaseSchemas.Build, BuildListFilter(RepoId, branch), "RepoRepository.GetRepoBuildList");
        if (!scope.Granted) return new List<Build>();

        var safePageNumber = Math.Max(1, pageNumber);
        var safePageSize = Math.Clamp(pageSize, MinPageSize, MaxPageSize);

        // Computed in long: (pageNumber - 1) * pageSize overflows int for page numbers near
        // int.MaxValue and lands NEGATIVE, which is precisely the negative skip the clamp
        // above exists to prevent. An absurd page is bounded to a page that simply has no
        // documents rather than throwing.
        var skip = (long)(safePageNumber - 1) * safePageSize;
        var safeSkip = skip > int.MaxValue ? int.MaxValue : (int)skip;

        // CreatedDate alone is not a total order - two builds can share a timestamp - so
        // _id breaks the tie and makes paging deterministic. The raw field name is used
        // rather than a mapped property so the sort does not depend on how the base entity
        // maps its identifier.
        var sort = Builders<Build>.Sort
            .Descending(b => b.CreatedDate)
            .Descending("_id");

        // Only the API lists these: View column (property) rules clear what the caller may not see.
        return scope.ForView(await BuildRepository.FindWithoutReports(scope, collection)
            .Sort(sort)
            .Skip(safeSkip)
            .Limit(safePageSize)
            .ToListAsync());
    }

    public async Task<long> GetRepoBuildCount(string RepoId, string? branch)
    {
        var collection = _dbContextProvider.GetCollection<Build>("Builds");

        // Deliberately the same filter the list uses. A count built from its own copy of the
        // predicate is the classic way for a total to drift out of step with the rows it is
        // meant to describe, and a client would page into an empty tail because of it.
        var scope = await _access.ReadAsync(ReleaseSchemas.Build, BuildListFilter(RepoId, branch), "RepoRepository.GetRepoBuildCount");
        if (!scope.Granted) return 0;
        return await collection.CountDocumentsAsync(scope.Filter);
    }

    private static FilterDefinition<Build> BuildListFilter(string RepoId, string? branch)
    {
        var filter = Builders<Build>.Filter.Eq(r => r.RepoId, RepoId);
        if (!string.IsNullOrWhiteSpace(branch))
        {
            filter &= Builders<Build>.Filter.Eq(r => r.Branch, branch);
        }

        return filter;
    }

    public async Task<IReadOnlyList<RepoWithBuildsResponse>> GetReposWithBuildsAsync(string projectId)
    {
        CancellationToken ct = default;
        var blocksUserId = BlocksContext.GetContext().UserId;
        var repoCollection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        var buildsCollection = _dbContextProvider.GetCollection<Build>("Builds");
        var repoFilter = Builders<Repo>.Filter.Eq(r => r.BlocksUserId, blocksUserId) &
                         Builders<Repo>.Filter.Eq(r => r.ProjectId, projectId) &
                         NotArchived;

        var pipeline = repoCollection.Aggregate()                        // FROM repos
            .Match(repoFilter)                             // only this user, archived repos excluded
            .Lookup<Repo, Build, RepoWithBuildsResponse>(                // JOIN builds
                foreignCollection: buildsCollection,
                localField: r => r.ItemId,
                foreignField: b => b.RepoId,
                @as: rw => rw.Builds)
            // The joined builds come without their saved SAST/SCA reports; only /build/reports returns those.
            .AppendStage<RepoWithBuildsResponse>(BuildsWithoutReportsStage())
            .Project(rw => new RepoWithBuildsResponse()
            {
                ItemId = rw.ItemId,
                BlocksUserId = rw.BlocksUserId,
                ProjectId = rw.ProjectId,
                RepoName = rw.RepoName,
                Builds = rw.Builds      // keep only caller’s builds
                              .Where(b => b.BlocksUserId == blocksUserId)
                              .ToList(),
                DefaultDeploymentUrl = rw.DefaultDeploymentUrl,
                DeploySettings = rw.DeploySettings
            });

        return await pipeline.ToListAsync(ct);
    }

    /// <summary><c>$project</c> stage that drops the saved reports from every joined build.</summary>
    private static BsonDocument BuildsWithoutReportsStage()
    {
        var registry = BsonSerializer.SerializerRegistry;
        var buildsField = Builders<RepoWithBuildsResponse>.Projection.Include(r => r.Builds)
            .Render(new RenderArgs<RepoWithBuildsResponse>(registry.GetSerializer<RepoWithBuildsResponse>(), registry))
            .Names.Single(n => n != "_id");
        var exclusions = new BsonDocument(BuildRepository.ReportFields.Select(f => new BsonElement($"{buildsField}.{f}", 0)));
        return new BsonDocument("$project", exclusions);
    }

    public async Task SaveRepo(Repo repo)
    {
        var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        try
        {
            var filter = Builders<Repo>.Filter.Eq(r => r.ProjectId, repo.ProjectId) &
             Builders<Repo>.Filter.Eq(r => r.RepoName, repo.RepoName);

            bool exists = await collection.Find(filter).AnyAsync();

            if (!exists)
            {
                await _access.PrepareWriteAsync(ReleaseSchemas.Repo, repo, isInsert: true, "RepoRepository.SaveRepo");
                await collection.InsertOneAsync(repo);
            }
        }
        catch (MongoWriteException e)
        {
            _logger.LogError(e.Message);
        }
    }

    /// <summary>The fields a repo update request sets: only the ones it carries. Null when it carries none.</summary>
    private static UpdateDefinition<Repo>? BuildRepoUpdate(RepoUpdateRequest request)
    {
        var update = Builders<Repo>.Update;
        var sets = new List<UpdateDefinition<Repo>>();
        if (request.deploySettings is not null)
            sets.Add(update.Set(r => r.DeploySettings, request.deploySettings));
        if (!string.IsNullOrWhiteSpace(request.DeploymentType))
            sets.Add(update.Set(r => r.DeploymentType, request.DeploymentType));
        if (request.IsCustomDomainOnly is not null)
            sets.Add(update.Set(r => r.IsCustomDomainOnly, request.IsCustomDomainOnly.Value));
        if (!string.IsNullOrWhiteSpace(request.LastDeploymentStatus))
            sets.Add(update.Set(r => r.LastDeploymentStatus, request.LastDeploymentStatus));
        if (request.LastDeploymentDate is not null)
            sets.Add(update.Set(r => r.LastDeploymentDate, request.LastDeploymentDate));
        return sets.Count == 0 ? null : update.Combine(sets);
    }

    public async Task<bool> UpdateRepo(RepoUpdateRequest request)
    {
        try
        {
            var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);

            var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
                Builders<Repo>.Filter.Eq(r => r.ItemId, request.RepoId), "RepoRepository.UpdateRepo");
            if (filter is null) return false;
            var update = BuildRepoUpdate(request);
            if (update == null)
                return false;

            await _access.CheckUpdateAsync(ReleaseSchemas.Repo, update, "RepoRepository.UpdateRepo");
            var result = await collection.UpdateOneAsync(filter, update);
            return true;
        }
        // A rule refusing the update reaches the caller with its message, not as a quiet "false".
        catch (Exception ex) when (ex is not DataValidationException)
        {
            _logger.LogError($"Failed to update repo {ex.Message}");
            return false;
        }
        
    }

    public async Task<bool> UpdateRepo(RepoUpdateRequest request, string tenantId)
    {
        try
        {
            var _dbContext = _dbContextProvider.GetDatabase(tenantId);
            var collection = _dbContext.GetCollection<Repo>(ReposCollection);

            var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
                Builders<Repo>.Filter.Eq(r => r.ItemId, request.RepoId), "RepoRepository.UpdateRepoByTenant", tenantId);
            if (filter is null) return false;
            var update = BuildRepoUpdate(request);
            if (update == null)
                return false;

            await _access.CheckUpdateAsync(ReleaseSchemas.Repo, update, "RepoRepository.UpdateRepoByTenant", tenantId);
            var result = await collection.UpdateOneAsync(filter, update);
            return result.MatchedCount == 1 && result.ModifiedCount == 1;
        }
        // A rule refusing the update reaches the caller with its message, not as a quiet "false".
        catch (Exception ex) when (ex is not DataValidationException)
        {
            _logger.LogError($"Failed to update repo {ex.Message}");
            return false;
        }

    }

    public Task<bool> UpdateRepo(Repo repo) =>
        ReplaceRepoAsync(repo, _dbContextProvider.GetCollection<Repo>(ReposCollection), null, "RepoRepository.UpdateRepoWhole");

    public Task<bool> UpdateRepo(Repo repo, string tenantId) =>
        ReplaceRepoAsync(repo, _dbContextProvider.GetDatabase(tenantId).GetCollection<Repo>(ReposCollection), tenantId, "RepoRepository.ReplaceRepo");

    /// <summary>
    /// Replaces the whole repo when the edit policy allows it (false when it doesn't), after its validation rules.
    /// Row gate only: the repo was read whole (GetRepo/GetRepoByBranch use no projection), so no masked value is written back.
    /// </summary>
    private async Task<bool> ReplaceRepoAsync(Repo repo, IMongoCollection<Repo> collection, string? tenantId, string callSite)
    {
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repo.ItemId), callSite, tenantId);
        if (filter is null) return false;

        await _access.PrepareReplaceAsync(ReleaseSchemas.Repo, repo, collection, filter, callSite, tenantId);
        var result = await collection.ReplaceOneAsync(filter, repo, cancellationToken: default);
        return result.MatchedCount == 1;
    }

    public Task CheckRepoAsync(Repo repo, string tenantId) =>
        _access.PrepareWriteAsync(ReleaseSchemas.Repo, repo, isInsert: false, "RepoRepository.CheckRepo", tenantId);

    /// <summary>
    /// Clears the recorded deployment namespace and stamps the display status, in one atomic update against
    /// the caller's tenant database - the same database <see cref="GetRepo(string, string)"/> reads from.
    /// UpdateRepo(RepoUpdateRequest, tenantId) cannot be reused here: it skips null values, so it cannot clear a field.
    /// </summary>
    public async Task<bool> ClearDeployedNamespace(string repoId, string tenantId, string lastDeploymentStatus)
    {
        try
        {
            return await ClearDeployedNamespaceAsync(
                _dbContextProvider.GetDatabase(tenantId).GetCollection<Repo>(ReposCollection), repoId, lastDeploymentStatus, tenantId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear deployed namespace for repo {RepoId}.", repoId);
            return false;
        }
    }

    public Task<bool> ClearDeployedNamespace(string repoId, Tenant project, string lastDeploymentStatus) =>
        ClearDeployedNamespaceAsync(ProjectCollection(project), repoId, lastDeploymentStatus, project.TenantId);

    private async Task<bool> ClearDeployedNamespaceAsync(
        IMongoCollection<Repo> collection, string repoId, string lastDeploymentStatus, string tenantId)
    {
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId), "RepoRepository.ClearDeployedNamespace", tenantId);
        if (filter is null) return false;
        var update = Builders<Repo>.Update
            .Set(r => r.DeployedNamespace, null)
            .Set(r => r.LastDeploymentStatus, lastDeploymentStatus)
            // The user may choose again. DeployTarget itself stays, so a later push deploys the same way.
            .Set(r => r.DeployTargetLocked, false);

        var result = await collection.UpdateOneAsync(filter, update);
        return result.MatchedCount == 1;
    }

    /// <summary>
    /// Every repository of one project, read from that project's own tenant database rather than the
    /// caller's - the queue-driven teardown has no ambient tenant context to fall back on.
    /// Passing a resourceId narrows to the repository imported from that resource.
    ///
    /// Deliberately NOT filtered by <see cref="NotArchived"/>, unlike every other read here. blocks-os
    /// archives a repository on its own side before it publishes the delete, so an archived repository
    /// is the normal case for teardown - filtering them out would leave their namespaces running with
    /// nothing left in any list to find them by. This is the one read whose job is not to answer
    /// "what should the user see".
    /// </summary>
    public async Task<List<Repo>> GetProjectRepos(string tenantId, string? resourceId = null)
    {
        return await GetProjectReposAsync(
            _dbContextProvider.GetDatabase(tenantId).GetCollection<Repo>(ReposCollection), tenantId, resourceId);
    }

    public Task<List<Repo>> GetProjectRepos(Tenant project, string? resourceId = null) =>
        GetProjectReposAsync(ProjectCollection(project), project.TenantId, resourceId);

    private async Task<List<Repo>> GetProjectReposAsync(
        IMongoCollection<Repo> collection, string tenantId, string? resourceId)
    {
        var filter = Builders<Repo>.Filter.Eq(r => r.ProjectId, tenantId);
        if (!string.IsNullOrWhiteSpace(resourceId))
            filter &= Builders<Repo>.Filter.Eq(r => r.SourceRepoId, resourceId);

        var scope = await _access.ReadAsync(ReleaseSchemas.Repo, filter, "RepoRepository.GetProjectRepos", tenantId);
        if (!scope.Granted) return new List<Repo>();
        return await scope.Apply(collection).ToListAsync();
    }

    /// <summary>
    /// Marks a repository archived so it drops out of every read. Deliberately separate from
    /// <see cref="ClearDeployedNamespace"/>: tearing a deployment down and retiring the repository
    /// are different decisions, and the interactive delete-deployment path only does the former.
    /// </summary>
    public async Task<bool> ArchiveRepo(string repoId, string tenantId)
    {
        try
        {
            return await ArchiveRepoAsync(_dbContextProvider.GetDatabase(tenantId).GetCollection<Repo>(ReposCollection), repoId, tenantId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to archive repo {RepoId}.", repoId);
            return false;
        }
    }

    public Task<bool> ArchiveRepo(string repoId, Tenant project) =>
        ArchiveRepoAsync(ProjectCollection(project), repoId, project.TenantId);

    private async Task<bool> ArchiveRepoAsync(IMongoCollection<Repo> collection, string repoId, string tenantId)
    {
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId), "RepoRepository.ArchiveRepo", tenantId);
        if (filter is null) return false;
        var update = Builders<Repo>.Update
            .Set(r => r.IsArchived, true)
            .Set(r => r.LastUpdatedDate, DateTime.UtcNow);

        var result = await collection.UpdateOneAsync(filter, update);
        if (result.MatchedCount != 1)
            return false;

        await ReleaseCustomDomainsAsync(repoId, tenantId);
        return true;
    }

    /// <summary>
    /// Frees an archived repository's custom domains: deletes its reservation rows in its project. The archive has
    /// already happened, so a failure here is logged and does not change its result; the rows then stay until
    /// someone removes them by hand.
    /// </summary>
    private async Task ReleaseCustomDomainsAsync(string repoId, string tenantId)
    {
        try
        {
            await CustomDomainsCollection().DeleteManyAsync(
                Builders<RepoCustomDomain>.Filter.Eq(r => r.ProjectId, tenantId)
                & Builders<RepoCustomDomain>.Filter.Eq(r => r.RepoId, repoId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Archived repo {RepoId} but could not free its custom domains.", repoId);
        }
    }

    private IMongoCollection<Repo> ProjectCollection(Tenant project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(project.TenantId)
            || string.IsNullOrWhiteSpace(project.DbConnectionString)
            || string.IsNullOrWhiteSpace(project.DBName))
            throw new InvalidOperationException("Project tenant has no database placement.");

        return _dbContextProvider.GetDatabase(project.DbConnectionString, project.DBName)
            .GetCollection<Repo>(ReposCollection);
    }

    /// <remarks>
    /// The policy may be a row filter (for example "only my repositories"), which denies a repository without
    /// returning null; so the filter is tried against the repository itself (one indexed count) before any write.
    /// </remarks>
    public async Task<bool> CanEditRepoAsync(string repoId)
    {
        var projectId = BlocksContext.GetContext()?.TenantId;
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & Builders<Repo>.Filter.Eq(r => r.ProjectId, projectId) & NotArchived,
            CustomDomainsCallSite);
        if (filter is null)
            return false;
        return await _dbContextProvider.GetCollection<Repo>(ReposCollection)
            .CountDocumentsAsync(filter, new CountOptions { Limit = 1 }) > 0;
    }

    public Task CheckRepoCustomDomainAsync(string customDeploymentUrl) =>
        _access.CheckUpdateAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Update.Set(r => r.CustomDeploymentUrl, customDeploymentUrl), CustomDomainsCallSite);

    public async Task<BulkOperationSummary> UpdateRepoCustomDomainsAsync(string repoId, IReadOnlyList<string> customDeploymentUrls)
    {
        var projectId = BlocksContext.GetContext()?.TenantId;
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & Builders<Repo>.Filter.Eq(r => r.ProjectId, projectId) & NotArchived,
            CustomDomainsCallSite);
        if (filter is null)
            return new BulkOperationSummary { RequestedCount = 1, MatchedCount = 0, ModifiedCount = 0, IsAcknowledged = true };

        var urls = customDeploymentUrls.ToList();
        var update = Builders<Repo>.Update
            .Set(r => r.CustomDeploymentUrls, urls)
            .Set(r => r.CustomDeploymentUrl, urls.Count > 0 ? urls[0] : null);
        if (urls.Count == 0)
            update = update.Set(r => r.IsCustomDomainOnly, false);

        var result = await _dbContextProvider.GetCollection<Repo>(ReposCollection).UpdateOneAsync(filter, update);
        return new BulkOperationSummary
        {
            RequestedCount = 1,
            MatchedCount = result.IsAcknowledged ? (int)result.MatchedCount : 0,
            ModifiedCount = result.IsAcknowledged ? (int)result.ModifiedCount : 0,
            IsAcknowledged = result.IsAcknowledged
        };
    }

    public async Task<List<RepoCustomDomain>> FindRepoCustomDomainsAsync(
        string projectId, IReadOnlyCollection<string> repoIds, IReadOnlyCollection<string> hosts)
    {
        var filters = new List<FilterDefinition<RepoCustomDomain>>();
        if (repoIds.Count > 0)
            filters.Add(Builders<RepoCustomDomain>.Filter.Eq(r => r.ProjectId, projectId)
                        & Builders<RepoCustomDomain>.Filter.In(r => r.RepoId, repoIds));
        if (hosts.Count > 0)
            filters.Add(AnyStoredForm(hosts));
        if (filters.Count == 0)
            return [];

        return await CustomDomainsCollection().Find(Builders<RepoCustomDomain>.Filter.Or(filters)).ToListAsync();
    }

    public async Task<List<RepoCustomDomain>> FindRepoCustomDomainsByHostAsync(string projectId, string host) =>
        await CustomDomainsCollection()
            .Find(Builders<RepoCustomDomain>.Filter.Eq(r => r.ProjectId, projectId) & AnyStoredForm([host]))
            .ToListAsync();

    public Task<long> CountRepoCustomDomainsAsync(string projectId) =>
        CustomDomainsCollection().CountDocumentsAsync(Builders<RepoCustomDomain>.Filter.Eq(r => r.ProjectId, projectId));

    public Task InsertRepoCustomDomainsAsync(IReadOnlyCollection<RepoCustomDomain> rows) =>
        rows.Count == 0 ? Task.CompletedTask : CustomDomainsCollection().InsertManyAsync(rows);

    public Task DeleteRepoCustomDomainsAsync(IReadOnlyCollection<string> itemIds) =>
        itemIds.Count == 0
            ? Task.CompletedTask
            : CustomDomainsCollection().DeleteManyAsync(Builders<RepoCustomDomain>.Filter.In(r => r.ItemId, itemIds));

    /// <summary>The domain reservations: one row per repository and host, in the root database, shared by every project.</summary>
    private IMongoCollection<RepoCustomDomain> CustomDomainsCollection() =>
        _dbContextProvider.GetDatabase(_configuration["RootTenantId"]).GetCollection<RepoCustomDomain>(CustomDomainsCollectionName);

    /// <summary>
    /// Rows whose stored domain is one of <paramref name="hosts"/> in any stored form (scheme, case, trailing dot or
    /// slash): stored values were never normalized, so an equality match would miss old rows.
    /// </summary>
    private static FilterDefinition<RepoCustomDomain> AnyStoredForm(IEnumerable<string> hosts) =>
        Builders<RepoCustomDomain>.Filter.Or(hosts.Select(host =>
            Builders<RepoCustomDomain>.Filter.Regex(r => r.CustomDeploymentDomain,
                new BsonRegularExpression(CustomDomainHost.StoredFormPattern(host), "i"))));

    public async Task<DeploySettings> GetDeploySettings(string hostingProviderId, string regionId, string machineConfigId)
    {
        try
        {
            CancellationToken ct = default;
            var _dbContext = _dbContextProvider.GetDatabase(_configuration["RootTenantId"]);
            var providersCollection = _dbContext.GetCollection<HostingProvider>("HostingProviders");
            var hpId = hostingProviderId;
            var regId = regionId;
            var mcId = machineConfigId;

            // 2. Fetch the hosting‑provider document (single trip to Mongo)
            //    – keep only the one region we care about (ElemMatch)
            //      so we don’t pull unnecessary data across the wire.
            var proj = Builders<HostingProvider>.Projection
                .ElemMatch(h => h.Region, r => r.Id == regId)   // keep just this region
                .Include(h => h.Id)
                .Include(h => h.Name)
                .Include(h => h.Status);

            var provider = await providersCollection
                .Find(h => h.Id == hpId)
                .Project<HostingProvider>(proj)                  // still materialises as HostingProvider
                .FirstOrDefaultAsync(ct);

            if (provider is null)
                throw new InvalidOperationException($"Hosting provider {hpId} not found.");

            var region = provider.Region?.FirstOrDefault();      // only one due to ElemMatch
            if (region is null)
                throw new InvalidOperationException(
                    $"Region {regId} is not attached to hosting provider {hpId}.");

            // 3. Locate the machine config inside the region
            var machine = region.MachineSpecs?
                .FirstOrDefault(m => m.Id == mcId);

            if (machine is null)
                throw new InvalidOperationException(
                    $"MachineConfig {mcId} is not attached to region {regId}.");

            // 4. Assemble the DTO
            return new DeploySettings
            {
                HostingProvider = provider,
                Region = region,
                MachineConfig = machine,
            };
        }
        catch(Exception ex)
        {
            _logger.LogError($"Failed to fetch deploy settings {ex.Message}");
            return null;
        }
    }

    public async Task<List<string>> GetProjectPeopleList(string tenantId)
    {
        var _dbContext = _dbContextProvider.GetDatabase(_configuration["RootTenantId"]);
        var collection = _dbContext.GetCollection<ProjectPeople>("ProjectPeoples");

        var filter = Builders<ProjectPeople>.Filter.Eq(r => r.TenantId, tenantId);
        var result = await collection.Find(filter).ToListAsync();

        return result.Select(p => p.UserId).ToList();
    }

    public async Task<bool> UpdateRepoDependencyTrackProjectUuid(string repoId, string dependencyTrackProjectUuid, string tenantId)
    {
        var _dbContext = _dbContextProvider.GetDatabase(tenantId);
        var collection = _dbContext.GetCollection<Repo>(ReposCollection);
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId), "RepoRepository.UpdateRepoDependencyTrackProjectUuid", tenantId);
        if (filter is null) return false;
        var update = Builders<Repo>.Update.Set(r => r.DependencyTrackProjectUuid, dependencyTrackProjectUuid);

        var result = await collection.UpdateOneAsync(filter, update);
        return result.MatchedCount == 1 && result.ModifiedCount == 1;
    }

    public async Task<bool> UpdateRepoSecretStoreItemId(string repoId, string secretStoreItemId, string tenantId)
    {
        var _dbContext = _dbContextProvider.GetDatabase(tenantId);
        var collection = _dbContext.GetCollection<Repo>(ReposCollection);
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId), "RepoRepository.UpdateRepoSecretStoreItemId", tenantId);
        if (filter is null) return false;
        var update = Builders<Repo>.Update.Set(r => r.SecretStoreItemId, secretStoreItemId);

        // MatchedCount only: re-pointing a repository at the id it already holds is a no-op in
        // Mongo (ModifiedCount 0) but is still a success from the caller's point of view. The
        // DependencyTrack sibling above checks both because it is only ever called with a value
        // that differs; this one is reached on the create path where a retry can repeat the id.
        var result = await collection.UpdateOneAsync(filter, update);
        return result.MatchedCount == 1;
    }

    public async Task<bool> LockDeployTargetAsync(string repoId, string tenantId)
    {
        var collection = _dbContextProvider.GetDatabase(tenantId).GetCollection<Repo>(ReposCollection);
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId), "RepoRepository.LockDeployTarget", tenantId);
        if (filter is null) return false;

        // MatchedCount only: every later success locks a repository that is already locked.
        var result = await collection.UpdateOneAsync(filter, Builders<Repo>.Update.Set(r => r.DeployTargetLocked, true));
        return result.MatchedCount == 1;
    }

    // Keeps the stored hook in step with GitHub after a Manual/Auto switch. Sets GithubWebhook.Active
    // only; a repository with no stored hook has no field to set and is left alone.
    public async Task<bool> UpdateRepoGithubWebhookActive(string repoId, bool active)
    {
        var collection = _dbContextProvider.GetCollection<Repo>(ReposCollection);
        var filter = await _access.EditFilterAsync(ReleaseSchemas.Repo,
            Builders<Repo>.Filter.Eq(r => r.ItemId, repoId) & Builders<Repo>.Filter.Ne(r => r.GithubWebhook, null),
            "RepoRepository.UpdateRepoGithubWebhookActive");
        if (filter is null) return false;
        var update = Builders<Repo>.Update.Set(r => r.GithubWebhook.Active, active);

        // MatchedCount only: saving the state the hook already holds is still a success.
        var result = await collection.UpdateOneAsync(filter, update);
        return result.MatchedCount == 1;
    }
}
