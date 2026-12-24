namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Xunit;

public sealed partial class AutomaticMemoryWorkerTests
{
    private static AutomaticMemoryTurnSnapshot Snapshot()
    {
        return new AutomaticMemoryTurnSnapshot
        {
            RepositoryIdentity = "repository",
            SessionId = SessionId.New(),
            RunId = RunId.New(),
            CompletedUtc = DateTimeOffset.UnixEpoch,
            UserRequest = "Retain a decision.",
            FinalResponse = "We accepted this approach.",
            Clarifications = ["Use the selected approach."],
            Options = new AutomaticMemoryOptions { Enabled = true },
            Profile = new ActiveTurnCompactionCandidateProfile
            {
                ProfileId = new ModelProfileId(Guid.NewGuid()),
                ContextWindowTokens = 8192,
                OutputReserveTokens = 1024,
                ReasoningLevel = ReasoningLevel.None,
                SensitiveDataPolicy = ModelSensitiveDataPolicy.Prohibited,
                Cost = new ModelCostMetadata(),
            },
        };
    }

    private sealed class TestSanitizer : IOutputSanitizer
    {
        public string Sanitize(string value) => value.Replace("unsafe", "removed", StringComparison.Ordinal);
    }

    private sealed class TestMemoryOptions : IRepositoryMemoryOptionsProvider
    {
        public RepositoryMemoryOptions CaptureCurrent() => new() { AutomaticMemory = new AutomaticMemoryOptions { Enabled = true } };

        public RepositoryMemoryOptions Capture(string repositoryIdentity) => CaptureCurrent();
    }

    private sealed class TestEmbeddings : ITextEmbeddingGenerator
    {
        public int Calls { get; private set; }

        public bool Fail { get; init; }

        public TextEmbeddingModelDescriptor Model { get; } = new("space", 1, 256);

        public Task<TextEmbeddingResult> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (Fail)
            {
                throw new InvalidDataException("Embedding failed.");
            }

            return Task.FromResult(new TextEmbeddingResult(new float[] { 1 }, 10, false));
        }
    }

    private sealed class TestStore : IAutomaticMemoryStore
    {
        private readonly HashSet<string> _turns = new(StringComparer.Ordinal);
        private int _appends;

        public ConcurrentBag<AutomaticTurnSummary> Summaries { get; } = [];

        public int AppendCalls => Volatile.Read(ref _appends);

        public TextEmbeddingModelDescriptor? Model { get; private set; }

        public Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingResult embedding, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The worker must retain the model descriptor.");

        public Task<bool> AppendAsync(AutomaticTurnSummary summary, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Model = model;
            var added = _turns.Add(summary.TurnId);
            if (added)
            {
                Summaries.Add(summary);
            }

            Interlocked.Increment(ref _appends);

            return Task.FromResult(added);
        }

        public Task<bool> UpdateSummaryAsync(string repositoryIdentity, RepositoryMemoryId id, long expectedRevision, string text, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ForgetSummaryAsync(string repositoryIdentity, RepositoryMemoryId id, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteBeforeAsync(string repositoryIdentity, DateTimeOffset? cutoff, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<AutomaticTurnSummary>> ListAsync(string repositoryIdentity, DateTimeOffset cutoff, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IManagedRepositoryMemoryStore ForRecall(DateTimeOffset cutoff) => throw new NotSupportedException();
    }

    private sealed class TestModel : IModelProvider
    {
        private readonly bool _block;

        public TestModel(bool block = false)
        {
            _block = block;
        }

        public bool FailAfterResponse { get; init; }

        public ConcurrentBag<ModelStreamRequest> Requests { get; } = [];

        public ConcurrentQueue<ModelChunk[]> Responses { get; } = [];

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            await using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            // This fixture deliberately ignores cancellation to exercise late-result discard.
            if (_block)
            {
#pragma warning disable VSTHRD003 // The test owns this explicit provider-release barrier and releases it in a finally block.
                await Release.Task;
#pragma warning restore VSTHRD003
            }

            // Return the scripted response, or the small retained result used by most cases.
            var chunks = Responses.TryDequeue(out var response)
                ? response
                : [new ModelChunk { Text = Retained("decision"), FinishReason = ModelFinishReason.Stop, Usage = new ModelUsage(10, 5) }];
            foreach (var chunk in chunks)
            {
                yield return chunk;
            }

            // An explicit failure after the stream has supplied its usage tests terminal accounting.
            if (FailAfterResponse)
            {
                throw new InvalidDataException("Stream failed.");
            }
        }
    }

    private sealed class TestSessionPrompts : IPromptLoader
    {
        public static TestSessionPrompts Instance { get; } = new();

        public string Get(string promptFileName) => promptFileName;

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens) => promptFileName;
    }

    private sealed class TestPrompts : IPromptLoader
    {
        private (string Text, string Version)? _captured;

        public string Binding { get; set; } = "repository";

        public bool FailVersion { get; set; }

        public bool HasScope => _captured is not null;

        public List<ModelProfileId?> Profiles { get; } = [];

        public IDisposable BeginModelScope(ModelProfileId? modelProfileId)
        {
            var previous = _captured;
            Profiles.Add(modelProfileId);
            _captured = ($"{Binding}/{modelProfileId}", $"version/{Binding}/{modelProfileId}");
            return new TestPromptScope(() => _captured = previous);
        }

        public string Get(string promptFileName)
        {
            Assert.Equal(PromptFileNames.ContextAutomaticMemoryExtraction, promptFileName);
            return _captured?.Text ?? throw new InvalidOperationException("A receiving-model scope is required.");
        }

        public string GetVersion(string promptFileName)
        {
            Assert.Equal(PromptFileNames.ContextAutomaticMemoryExtraction, promptFileName);
            if (FailVersion)
            {
                throw new InvalidDataException("Prompt version is not available.");
            }

            return _captured?.Version ?? throw new InvalidOperationException("A receiving-model scope is required.");
        }

        public string Render(string promptFileName, IReadOnlyDictionary<string, string> tokens)
            => throw new NotSupportedException();
    }

    private sealed class TestPromptScope : IDisposable
    {
        private readonly Action _restore;

        public TestPromptScope(Action restore)
        {
            _restore = restore;
        }

        public void Dispose() => _restore();
    }

    private sealed class TestClock : TimeProvider
    {
        public Channel<TestTimer> Timers { get; } = Channel.CreateUnbounded<TestTimer>();

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(callback, state);
            Timers.Writer.TryWrite(timer);
            return timer;
        }
    }

    private sealed class TestTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private int _disposed;

        public TestTimer(TimerCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref _disposed) == 0;

        public void Fire()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _callback(_state);
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
