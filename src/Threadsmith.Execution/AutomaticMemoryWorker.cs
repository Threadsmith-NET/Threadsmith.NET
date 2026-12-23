namespace Threadsmith.Execution;

using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Runs one bounded extraction at a time without changing foreground request status.</summary>
public sealed class AutomaticMemoryWorker : IAsyncDisposable
{
    private readonly IModelProvider _model;
    private readonly IHookCoordinator? _hooks;
    private readonly ITextEmbeddingGenerator _embeddings;
    private readonly Func<string, IAutomaticMemoryStore> _captureStore;
    private readonly IOutputSanitizer _sanitizer;
    private readonly ILogger<AutomaticMemoryWorker> _logger;
    private readonly SessionUsageProjection? _usage;
    private readonly Func<AutomaticTurnSummary, CancellationToken, Task>? _persisted;
    private readonly Func<AutomaticMemoryTurnSnapshot, ModelRequestUsageId, ModelUsage?, CancellationToken, Task>? _requestCompleted;
    private readonly TimeProvider _clock;
    private readonly Func<ModelProfileId, ExtractionPrompt> _capturePrompt;
    private readonly Channel<WorkItem> _queue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private int _stopped;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryWorker"/> class.</summary>
    /// <remarks>
    /// The factory must capture physical storage, not a mutable repository router.
    /// When set, requestCompleted must record the supplied final usage and persist it in one lifecycle transition.
    /// A null usage report means the request returned no usage metadata. Without this callback, the worker records usage directly.
    /// </remarks>
    public AutomaticMemoryWorker(
        IModelProvider model,
        ITextEmbeddingGenerator embeddings,
        Func<string, IAutomaticMemoryStore> captureStore,
        IOutputSanitizer sanitizer,
        ILogger<AutomaticMemoryWorker> logger,
        string prompt,
        string promptVersion,
        SessionUsageProjection? usage = null,
        Func<AutomaticTurnSummary, CancellationToken, Task>? persisted = null,
        TimeProvider? clock = null,
        int queueCapacity = 8,
        Func<AutomaticMemoryTurnSnapshot, ModelRequestUsageId, ModelUsage?, CancellationToken, Task>? requestCompleted = null,
        IHookCoordinator? hooks = null)
        : this(model, embeddings, captureStore, sanitizer, logger, CreateFixedPromptCapture(prompt, promptVersion), usage, persisted, clock, queueCapacity, requestCompleted, hooks)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AutomaticMemoryWorker"/> class with per-turn prompt capture.</summary>
    /// <remarks>
    /// The loader must still refer to the turn's repository when admission starts.
    /// When set, requestCompleted must record the supplied final usage and persist it in one lifecycle transition.
    /// A null usage report means the request returned no usage metadata. Without this callback, the worker records usage directly.
    /// </remarks>
    public AutomaticMemoryWorker(
        IModelProvider model,
        ITextEmbeddingGenerator embeddings,
        Func<string, IAutomaticMemoryStore> captureStore,
        IOutputSanitizer sanitizer,
        ILogger<AutomaticMemoryWorker> logger,
        IPromptLoader prompts,
        SessionUsageProjection? usage = null,
        Func<AutomaticTurnSummary, CancellationToken, Task>? persisted = null,
        TimeProvider? clock = null,
        int queueCapacity = 8,
        Func<AutomaticMemoryTurnSnapshot, ModelRequestUsageId, ModelUsage?, CancellationToken, Task>? requestCompleted = null,
        IHookCoordinator? hooks = null)
        : this(model, embeddings, captureStore, sanitizer, logger, CreatePromptCapture(prompts), usage, persisted, clock, queueCapacity, requestCompleted, hooks)
    {
    }

    private AutomaticMemoryWorker(
        IModelProvider model,
        ITextEmbeddingGenerator embeddings,
        Func<string, IAutomaticMemoryStore> captureStore,
        IOutputSanitizer sanitizer,
        ILogger<AutomaticMemoryWorker> logger,
        Func<ModelProfileId, ExtractionPrompt> capturePrompt,
        SessionUsageProjection? usage,
        Func<AutomaticTurnSummary, CancellationToken, Task>? persisted,
        TimeProvider? clock,
        int queueCapacity,
        Func<AutomaticMemoryTurnSnapshot, ModelRequestUsageId, ModelUsage?, CancellationToken, Task>? requestCompleted,
        IHookCoordinator? hooks)
    {
        // Capture dependencies before starting the worker.
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(captureStore);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(queueCapacity, 64);
        _model = model;
        _hooks = hooks;
        _embeddings = embeddings;
        _captureStore = captureStore;
        _sanitizer = sanitizer;
        _logger = logger;
        _capturePrompt = capturePrompt;
        _usage = usage;
        _persisted = persisted;
        _requestCompleted = requestCompleted;
        _clock = clock ?? TimeProvider.System;

        // Full queues reject new work instead of waiting or discarding admitted work.
        _queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        _worker = Task.Run(RunAsync, CancellationToken.None);
    }

    /// <summary>Reports provider activity and new appends without exposing conversation content.</summary>
    public event Action<AutomaticMemoryActivity>? ActivityChanged;

    /// <summary>Observes the processing lifetime even when a deadline ends the worker's wait early.</summary>
    internal Action<Task>? ProcessingStarted { get; init; }

    /// <summary>Copies bounded turn data and captures physical storage. Returns false when admission fails.</summary>
    public bool TryEnqueue(AutomaticMemoryTurnSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.Options.Enabled || Volatile.Read(ref _stopped) != 0)
        {
            return false;
        }

        // Failure at this optional boundary must not fail the completed foreground turn.
        try
        {
            snapshot.Options.Validate();
            ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.RepositoryIdentity);
            if (snapshot.SessionId == default || snapshot.RunId == default
                || snapshot.UserRequest.Length > 16384 || snapshot.FinalResponse.Length > 16384
                || snapshot.Clarifications.Count > 16 || snapshot.Evidence.Count > 8
                || snapshot.Clarifications.Any(text => text.Length > 2048)
                || snapshot.Evidence.Any(text => text.Length > 2048))
            {
                return false;
            }

            var copy = snapshot with
            {
                Clarifications = snapshot.Clarifications.ToArray(),
                Evidence = snapshot.Evidence.ToArray(),
                Concepts = MemoryConcepts.Normalize(snapshot.Concepts),
            };

            // Freeze the receiving profile's prompt before queueing or changing repository binding.
            var prompt = _capturePrompt(copy.Profile.ProfileId);
            var store = _captureStore(copy.RepositoryIdentity);
            return store is not null && _queue.Writer.TryWrite(new WorkItem(copy, store, prompt));
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Automatic memory admission failed: {FailureType}", exception.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Stop admission, then allow admitted work to drain within one shutdown budget.
        Interlocked.Exchange(ref _stopped, 1);
        _queue.Writer.TryComplete();
        try
        {
            await _worker.WaitAsync(TimeSpan.FromSeconds(5), _clock, CancellationToken.None);
            _shutdown.Dispose();
        }
        catch (TimeoutException)
        {
            // Cancellation callbacks must not extend the bounded disposal wait.
            _logger.LogWarning("Automatic memory shutdown did not finish before its limit.");
            _ = SettleAsync(Task.WhenAll(_worker, _shutdown.CancelAsync()), _shutdown);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                // Isolate synchronous external setup as well as asynchronous provider execution.
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var processing = Task.Run(() => ProcessAsync(item, stop.Token), stop.Token);
                var transferred = false;
                try
                {
                    ProcessingStarted?.Invoke(processing);
                    await processing.WaitAsync(TimeSpan.FromSeconds(item.Snapshot.Options.TimeoutSeconds), _clock, _shutdown.Token);
                }
                catch (Exception exception)
                {
                    if (exception is not OperationCanceledException || !_shutdown.IsCancellationRequested)
                    {
                        _logger.LogWarning("Automatic memory extraction failed: {FailureType}", exception.GetType().Name);
                    }

                    // Keep the queue open without overlapping a cancelled provider or store operation.
                    // Only shutdown may abandon the wait; settlement still owns the token source.
                    if (!processing.IsCompleted)
                    {
                        transferred = true;
                        var settlement = SettleAsync(Task.WhenAll(processing, stop.CancelAsync()), stop);
                        await settlement.WaitAsync(_shutdown.Token);
                    }
                }
                finally
                {
                    if (!transferred)
                    {
                        stop.Dispose();
                    }
                }

                if (_shutdown.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Shutdown discards queued work.
        }
        finally
        {
            while (_queue.Reader.TryRead(out _))
            {
                // Release captured stores and turn data that will not be processed.
            }
        }
    }

    private async Task ProcessAsync(WorkItem item, CancellationToken cancellationToken)
    {
        // Do not call ObservePreparedRequest: it owns foreground request status.
        var snapshot = item.Snapshot;
        var request = AutomaticMemoryRequest.Prepare(_model, _sanitizer, item.Prompt.Text, snapshot);
        var identity = new ModelRequestUsageId(snapshot.RunId, "automatic-memory", 0, Guid.NewGuid());
        var boundary = new ModelRequestHookBoundary(
            snapshot.SessionId,
            snapshot.RunId,
            snapshot.RepositoryIdentity,
            identity.InvocationId,
            0,
            "automatic-memory",
            request.WorkloadClass,
            request.ContainsSensitiveData,
            request.Tools.Count);
        var activity = new AutomaticMemoryActivity(snapshot.SessionId, snapshot.RepositoryIdentity, true);
        var evaluating = 0;
        void EndEvaluation()
        {
            if (Interlocked.Exchange(ref evaluating, 0) != 0)
            {
                ReportActivity(activity with { Evaluating = false });
            }
        }

        var providerAttempted = false;
        var modelSucceeded = false;
        ModelUsage? observedUsage = null;
        var text = new StringBuilder();
        ModelFinishReason? finish = null;
        var invalid = false;
        try
        {
            await boundary.BeforeAsync(_hooks, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // A provider can ignore cancellation and outlive the worker's bounded wait.
            evaluating = 1;
            ReportActivity(activity);
            await using var cancellation = cancellationToken.Register(EndEvaluation);
            cancellationToken.ThrowIfCancellationRequested();
            providerAttempted = true;
            await foreach (var chunk in _model.StreamAsync(request, cancellationToken).WithCancellation(cancellationToken))
            {
                if (chunk.Usage is { } usage)
                {
                    // The last report replaces prior usage for this request. Lifecycle accounting waits for its gate.
                    observedUsage = usage;
                    if (_requestCompleted is null)
                    {
                        _usage?.Observe(snapshot.SessionId, identity, usage);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                invalid |= chunk.Output is not null || chunk.GeneratedImage is not null
                    || chunk.ResponseEnvelope is not null || chunk.Text?.Length > 8192 - text.Length
                    || (finish is not null && !string.IsNullOrEmpty(chunk.Text))
                    || (finish is not null && chunk.FinishReason is not null);
                if (!invalid)
                {
                    text.Append(chunk.Text);
                }

                finish = chunk.FinishReason ?? finish;
            }

            modelSucceeded = !invalid && finish == ModelFinishReason.Stop && !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            EndEvaluation();

            // Do not report unknown provider usage when policy prevented dispatch.
            try
            {
                if (providerAttempted)
                {
                    if (_requestCompleted is not null)
                    {
                        await _requestCompleted(snapshot, identity, observedUsage, CancellationToken.None);
                    }
                    else if (observedUsage is null)
                    {
                        _usage?.ObserveMissing(snapshot.SessionId, identity);
                    }
                }
            }
            finally
            {
                // Audit also runs after denial, cancellation, or a failed usage checkpoint.
                await boundary.AfterAsync(_hooks, modelSucceeded, observedUsage is not null);
            }
        }

        // False responses do not generate embeddings, writes, or notifications.
        cancellationToken.ThrowIfCancellationRequested();
        if (invalid || finish != ModelFinishReason.Stop)
        {
            throw new InvalidDataException("Automatic memory response did not complete normally.");
        }

        var summary = AutomaticMemoryResponse.Parse(snapshot, text.ToString(), item.Prompt.Version, _sanitizer);
        if (summary is null)
        {
            return;
        }

        var model = _embeddings.Model;
        var embedding = await _embeddings.GenerateAsync(summary.Summary, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        AutomaticMemoryRequest.ValidateEmbedding(snapshot.Options, model, embedding);

        // Notify once, asynchronously, only after a new physical append.
        if (await item.Store.AppendAsync(summary, model, embedding, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportActivity(activity with { Evaluating = false, RecordedKind = summary.Kind });
            if (snapshot.Options.DisplayWhenIdle && _persisted is not null)
            {
                await _persisted(summary, cancellationToken);
            }
        }
    }

    private void ReportActivity(AutomaticMemoryActivity activity)
    {
        try
        {
            ActivityChanged?.Invoke(activity);
        }
        catch (Exception exception)
        {
            _logger.LogDebug("Automatic memory presentation unavailable: {FailureType}", exception.GetType().Name);
        }
    }

    private async Task SettleAsync(Task task, CancellationTokenSource source)
    {
        try
        {
#pragma warning disable VSTHRD003 // Ownership transfers here from the bounded worker/shutdown wait.
            await task;
#pragma warning restore VSTHRD003
        }
        catch (Exception exception)
        {
            _logger.LogDebug("Discarded automatic memory work settled: {FailureType}", exception.GetType().Name);
        }
        finally
        {
            source.Dispose();
        }
    }

    private static Func<ModelProfileId, ExtractionPrompt> CreateFixedPromptCapture(string prompt, string promptVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(promptVersion);
        var captured = new ExtractionPrompt(prompt, promptVersion);
        return _ => captured;
    }

    private static Func<ModelProfileId, ExtractionPrompt> CreatePromptCapture(IPromptLoader prompts)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        return profileId =>
        {
            // Keep text and version in the same immutable receiving-model view.
            using var scope = prompts.BeginModelScope(profileId);
            var text = prompts.Get(PromptFileNames.ContextAutomaticMemoryExtraction);
            var version = prompts.GetVersion(PromptFileNames.ContextAutomaticMemoryExtraction);
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            ArgumentException.ThrowIfNullOrWhiteSpace(version);
            return new ExtractionPrompt(text, version);
        };
    }

    private sealed record ExtractionPrompt(string Text, string Version);

    private sealed record WorkItem(AutomaticMemoryTurnSnapshot Snapshot, IAutomaticMemoryStore Store, ExtractionPrompt Prompt);
}
