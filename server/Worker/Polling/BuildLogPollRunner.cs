using System.Collections.Concurrent;
using System.Threading.Channels;
using Blocks.Genesis;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Utilities;

namespace Worker.Polling
{
    /// <summary>
    /// Follows PipelineRuns (a build's or a data gateway's) in the background, so the queue message that asks for it is
    /// completed as soon as it is handed over.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A follow lasts as long as its PipelineRun: the deployment and the scans beside it, up to 95 minutes. Run inside
    /// the queue handler, each follow held one of Genesis's concurrent calls (5 per worker) for all that time, so a new
    /// build's follow waited in the queue and its user saw no logs; and a message held past its lock was delivered
    /// again and followed twice. Here the handler only hands the work over, and follows are bounded by
    /// <see cref="MaxConcurrentPolls"/> instead.
    /// </para>
    /// <para>
    /// Once handed over, the message is gone. On shutdown every follow that has not finished is queued again, under
    /// the context it arrived with, so another worker picks it up and restarts it from the PipelineRun's current state.
    /// A crash skips that, and the follows it was running stop.
    /// </para>
    /// </remarks>
    public interface IBuildLogPollRunner
    {
        /// <summary>
        /// Starts <paramref name="poll"/> in the background and returns once it is handed over. False when this worker
        /// already follows the same run, or is shutting down (the message is then queued again for another worker).
        /// </summary>
        Task<bool> TryStartAsync(PostBuildQueue message, Func<LogRetrievalService, Task> poll);
    }

    /// <inheritdoc cref="IBuildLogPollRunner"/>
    public sealed class BuildLogPollRunner : BackgroundService, IBuildLogPollRunner
    {
        public const int DefaultMaxConcurrentPolls = 50;

        /// <summary>Configuration key for <see cref="MaxConcurrentPolls"/>.</summary>
        public const string MaxConcurrentPollsKey = "BuildLogPolls:MaxConcurrent";

        private sealed record PollWork(string Key, PostBuildQueue Message, BlocksContext? Context, Func<LogRetrievalService, Task> Poll);

        private readonly Channel<PollWork> _pending = Channel.CreateUnbounded<PollWork>(new UnboundedChannelOptions { SingleReader = true });
        private readonly ConcurrentDictionary<string, PollWork> _active = new(StringComparer.Ordinal);

        // Not disposed: follows still running when the host is disposed release their slot afterwards. Without its
        // wait handle, which is never asked for, a SemaphoreSlim holds nothing to dispose.
        private readonly SemaphoreSlim _slots;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IMessageClient _messageClient;
        private readonly ILogger<BuildLogPollRunner> _logger;
        private volatile bool _stopping;

        public BuildLogPollRunner(
            IServiceScopeFactory scopeFactory,
            IMessageClient messageClient,
            ILogger<BuildLogPollRunner> logger,
            int maxConcurrentPolls = DefaultMaxConcurrentPolls)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentPolls, 1);

            _scopeFactory = scopeFactory;
            _messageClient = messageClient;
            _logger = logger;
            MaxConcurrentPolls = maxConcurrentPolls;
            _slots = new SemaphoreSlim(maxConcurrentPolls, maxConcurrentPolls);
        }

        /// <summary>How many follows run at once; more wait in this worker until one ends.</summary>
        public int MaxConcurrentPolls { get; }

        /// <summary>Follows handed over and not yet ended, running or waiting for a slot.</summary>
        public int ActiveCount => _active.Count;

        /// <summary><see cref="MaxConcurrentPollsKey"/> when it holds a positive number, otherwise the default.</summary>
        public static int ReadMaxConcurrentPolls(IConfiguration? configuration) =>
            int.TryParse(configuration?[MaxConcurrentPollsKey], out var value) && value > 0 ? value : DefaultMaxConcurrentPolls;

        public async Task<bool> TryStartAsync(PostBuildQueue message, Func<LogRetrievalService, Task> poll)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(poll);

            var work = new PollWork(KeyOf(message), message, BlocksContext.GetContext(), poll);

            if (_stopping)
            {
                await HandBackAsync(work);
                return false;
            }

            if (!_active.TryAdd(work.Key, work))
            {
                _logger.LogInformation(
                    "Pipeline {PipelineRunName} of project {ProjectKey} is already followed by this worker; the repeated request is dropped.",
                    message.PipelineRunName, message.ProjectKey);
                return false;
            }

            if (_pending.Writer.TryWrite(work))
            {
                _logger.LogInformation(
                    "Following pipeline {PipelineRunName} of project {ProjectKey} in the background ({Active} active, {Max} at once).",
                    message.PipelineRunName, message.ProjectKey, _active.Count, MaxConcurrentPolls);
                return true;
            }

            // The writer closes only on shutdown, after _stopping was set: hand it back like any other unfinished follow,
            // unless StopAsync already took it from _active and handed it back itself.
            if (_active.TryRemove(new KeyValuePair<string, PollWork>(work.Key, work)))
            {
                await HandBackAsync(work);
            }
            return false;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await foreach (var work in _pending.Reader.ReadAllAsync(stoppingToken))
                {
                    await _slots.WaitAsync(stoppingToken);
                    _ = Task.Run(() => RunAsync(work), CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutting down: StopAsync hands every unfinished follow back.
            }
        }

        private async Task RunAsync(PollWork work)
        {
            try
            {
                // The context the message arrived with, as the queue handler had it: data access rules and the
                // recipients of built-in notifications read it.
                BlocksContext.SetContext(work.Context);

                using var scope = _scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<LogRetrievalService>();
                await work.Poll(service);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Following pipeline {PipelineRunName} of project {ProjectKey} failed.",
                    work.Message.PipelineRunName, work.Message.ProjectKey);
            }
            finally
            {
                // Only its own entry: on shutdown StopAsync may already have taken it and handed it back.
                _active.TryRemove(new KeyValuePair<string, PollWork>(work.Key, work));
                _slots.Release();
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            _pending.Writer.TryComplete();

            await base.StopAsync(cancellationToken);

            // Running or still waiting for a slot: either way this worker will not finish it. Whoever removes a follow
            // from _active hands it back, so each is queued again once.
            var handedBack = 0;
            foreach (var key in _active.Keys)
            {
                if (_active.TryRemove(key, out var work))
                {
                    await HandBackAsync(work);
                    handedBack++;
                }
            }

            if (handedBack > 0)
            {
                _logger.LogInformation("Shutting down: {Count} unfinished pipeline follows were queued again for another worker.", handedBack);
            }
        }

        /// <summary>
        /// Queues the message again, under the context it arrived with: the message client sends the current one.
        /// The context is async-local, so setting it here does not change the caller's.
        /// </summary>
        private async Task HandBackAsync(PollWork work)
        {
            try
            {
                BlocksContext.SetContext(work.Context);
                await _messageClient.SendToConsumerAsync(new ConsumerMessage<PostBuildQueue>
                {
                    ConsumerName = CloudBuildConstants.POST_BUILD_LISTENER,
                    Payload = work.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Could not queue pipeline {PipelineRunName} of project {ProjectKey} again; its logs stop updating.",
                    work.Message.PipelineRunName, work.Message.ProjectKey);
            }
        }

        private static string KeyOf(PostBuildQueue message) =>
            $"{message.PipelineType}:{message.ProjectKey}:{message.PipelineRunName}";
    }
}
