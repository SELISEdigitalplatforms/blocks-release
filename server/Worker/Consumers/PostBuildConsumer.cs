using Blocks.Genesis;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.AnalyticsTool.Services.Capture;
using Devops.DomainService.AnalyticsTool.Services.Sca;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Models;
using Worker.Polling;

namespace Worker.Consumers
{
    public class PostBuildConsumer : IConsumer<PostBuildQueue>
    {
        private readonly ILogger<PostBuildConsumer> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly PipelineRunService _pipelineRunService;
        private readonly IBuildLogPollRunner _pollRunner;

        /// <param name="pollRunner">
        /// Takes the RetrieveLog follows, which last as long as the PipelineRun: this handler only hands them over, so
        /// the message is completed at once and never holds one of the worker's concurrent calls.
        /// </param>
        public PostBuildConsumer(
            ILogger<PostBuildConsumer> logger,
            IServiceScopeFactory scopeFactory,
            PipelineRunService pipelineRunService,
            IBuildLogPollRunner pollRunner)
        {
            _logger = logger;
            _scopeFactory = scopeFactory;
            _pipelineRunService = pipelineRunService;
            _pollRunner = pollRunner;
        }

        public async Task Consume(PostBuildQueue task)
        {
            try
            {
                _logger.LogInformation(
                    $"Received message from queue for project {task.ProjectKey}, pipeline {task.PipelineRunName}, event {task.PipelineEventType}, pipeline type {task.PipelineEventType}");

                using var scope = _scopeFactory.CreateScope();

                if (task.PipelineType == PipelineTypes.RepoDeployment)
                {
                    await HandleRepoDeployment(task, scope.ServiceProvider);
                }
                else if (task.PipelineType == PipelineTypes.DataGatewayPipeline)
                {
                    await HandleDataGatewayPipeline(task);
                }
                else
                {
                    _logger.LogWarning($"Unknown pipeline type {task.PipelineType} for project {task.ProjectKey}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to process message from queue for project {task?.ProjectKey}, pipeline {task?.PipelineRunName}");
                if (task?.PipelineType == PipelineTypes.RepoDeployment)
                    throw;
            }
        }

        private async Task HandleRepoDeployment(PostBuildQueue task, IServiceProvider services)
        {
            if (string.IsNullOrWhiteSpace(task.ProjectKey) || string.IsNullOrWhiteSpace(task.PipelineRunName))
                throw new InvalidOperationException("Repo deployment message has no target tenant or pipeline run.");

            var dependencyTrackAnalyticsService = services.GetRequiredService<DependencyTrackAnalyticsService>();
            var buildRepository = services.GetRequiredService<IBuildRepository>();

            var build = await buildRepository.GetBuildByPipelineRunName(task.PipelineRunName, task.ProjectKey);
            if (build == null)
            {
                throw new InvalidOperationException($"No build found for pipeline {task.PipelineRunName} in tenant {task.ProjectKey}.");
            }
            if (!string.Equals(build.ProjectId, task.ProjectKey, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Build does not belong to the message target tenant.");

            switch (task.PipelineEventType)
            {
                case PipelineEventTypes.RetrieveLog:
                    await _pollRunner.TryStartAsync(task, service => service.CheckPodLogsAsync(build));
                    break;

                case PipelineEventTypes.RetrieveDependencyTrackId when build.ScaReport is { } scaReport:
                    // Queued by a Worker from before the saved reports, for a build that has one: the next capture attempt.
                    await services.GetRequiredService<ScaCaptureService>().CaptureAsync(build, scaReport.Attempts + 1);
                    break;

                case PipelineEventTypes.RetrieveDependencyTrackId:
                    await dependencyTrackAnalyticsService.RetrieveScaProjectUuid(build);
                    break;

                case PipelineEventTypes.CaptureSastReport:
                    await services.GetRequiredService<SastCaptureService>().CaptureAsync(build, task.Attempt);
                    break;

                case PipelineEventTypes.CaptureScaReport:
                    await services.GetRequiredService<ScaCaptureService>().CaptureAsync(build, task.Attempt);
                    break;

                case PipelineEventTypes.DeletePipeLine:
                    await _pipelineRunService.DeletePipelineRunAsync(task.PipelineRunName);
                    break;

                default:
                    _logger.LogWarning($"Unknown build event type {task.PipelineEventType} for project {task.ProjectKey}");
                    break;
            }
        }

        private async Task HandleDataGatewayPipeline(PostBuildQueue task)
        {
            switch (task.PipelineEventType)
            {
                case PipelineEventTypes.RetrieveLog:
                    await _pollRunner.TryStartAsync(task, service => service.CheckDataGatewayLog(task.PipelineRunName, task.ProjectKey));
                    break;
                case PipelineEventTypes.DeletePipeLine:
                    await _pipelineRunService.DeletePipelineRunAsync(task.PipelineRunName);
                    break;
                default:
                    _logger.LogWarning($"Unknown build event type {task.PipelineEventType} for project {task.ProjectKey}");
                    break;
            }
        }
    }
}
