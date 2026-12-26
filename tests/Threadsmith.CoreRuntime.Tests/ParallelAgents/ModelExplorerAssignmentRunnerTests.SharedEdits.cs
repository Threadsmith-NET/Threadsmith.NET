namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Models;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class ModelExplorerAssignmentRunnerTests
{
    /// <summary>Two delegated children recover from a stale read without automatic replay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegateAgents_SharedEdits_ConflictThenReconsider(bool alreadyPresent)
    {
        // Arrange: use the normal delegation and model loop with in-memory file boundaries.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        await using var scheduler = DelegateAgentsToolExecutionTests.CreateScheduler();
        await using var scope = new ToolOperationScope(ct);
        var coordinator = new DelegationCoordinator(
            scheduler,
            DelegateAgentsToolExecutionTests.CreateRecordingCheckpoints(),
            events,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var files = new SharedEditFiles(alreadyPresent);
        var read = new SharedEditReadTool(files);
        var edit = new SourceEditTool(files, TestPromptLoader.Instance);
        var registry = new ToolRegistry([read, edit]);
        var sanitizer = new SecretOutputSanitizer();
        var evidence = new EvidenceStore(events, sanitizer);
        var provider = new SharedEditProvider(files);
        var profile = CreatePackageProfile();
        var agents = new StubAgentCatalog();

        // Give both child roles the same read and edit tools.
        foreach (var id in new[] { "implementer", "explorer" })
        {
            var package = agents.Packages[id];
            agents.Packages[id] = package with
            {
                Requirements = package.Requirements with { OptionalTools = ["read_file", "edit_source"] },
            };
        }

        // Disable operational deadlines; explicit read and receipt signals set the execution order.
        var options = new DelegateAgentsOptions { EnforceOperationalLimits = false };
        var factory = new PackageRunnerFactory(parent => CreateRunner(
            provider,
            CreatePipeline(registry, events, sanitizer),
            evidence,
            sanitizer,
            profile,
            parent,
            registry.GetRegistrations(parent.SessionId, parent.RunId),
            options: options,
            agents: agents));
        var fixture = DelegateAgentsToolExecutionTests.CreateTool(
            coordinator,
            factory,
            options,
            agents: agents,
            registrations: registry.GetRegistrations(SessionId.New(), RunId.New()),
            registry: registry,
            models: CreateSelector(profile));
        var context = fixture.Context with
        {
            Invocation = fixture.Context.Invocation with
            {
                TrustLevel = RepositoryTrustLevel.TrustedMutation,
                OperationScope = scope,
            },
        };
        var input = new DelegateAgentsInput
        {
            SharedContext = "Use Example.cs only. Read again after a conflict.",
            Agents =
            [
                new() { AgentId = "implementer", Task = "Write first after both children read.", ToolAccess = DelegateAgentToolAccess.Inherit },
                new() { AgentId = "explorer", Task = "Add Value only if it is still missing.", ToolAccess = DelegateAgentToolAccess.Inherit },
            ],
        };

        // Act: A writes first; B must receive a conflict, read again, and choose its next action.
        var result = await fixture.Tool.ExecuteAsync(input, context, ct);

        // Assert: both real child runs joined and the conflict reached B's next provider request.
        Assert.Equal(DelegateAgentsStatus.Completed, result.Value.Status);
        Assert.Equal(2, result.Value.Children.Count);
        Assert.All(result.Value.Children, child => Assert.Equal("Completed", child.Status));
        var requests = provider.Requests[files.SecondRun];
        Assert.Equal(alreadyPresent ? 4 : 5, requests.Count);
        var conflict = Assert.Single(requests[2].Messages, message =>
            message.Role == ModelMessageRole.Tool && message.ToolName == "edit_source");
        var content = conflict.GetModelVisibleContent();
        Assert.Contains("\"Status\":\"Conflict\"", content, StringComparison.Ordinal);
        Assert.Contains("Example.cs", content, StringComparison.Ordinal);
        Assert.Contains("No edit was applied", content, StringComparison.Ordinal);
        Assert.Contains("Read the current contents", content, StringComparison.Ordinal);
        Assert.Contains("change may already be present", content, StringComparison.Ordinal);
        Assert.Contains("submit a new edit", content, StringComparison.Ordinal);

        // Check the actual command and file state, not just the scripted final response.
        Assert.Equal(3, files.ReadCount);
        Assert.Equal(alreadyPresent ? 2 : 3, files.Commands.Count);
        Assert.Equal(alreadyPresent ? 1 : 2, files.Writes.Count);
        Assert.Equal("class Changed { int Value; }", files.Text);
        Assert.Equal(files.FirstRun, files.Writes[0]);
        Assert.NotEqual(files.FirstRun, files.SecondRun);
        Assert.All(files.Commands, command => Assert.True(command.RequireCurrentFileObservation));
        Assert.Equal(SharedEditFiles.Digest("class Example { }"), files.Commands[1].ObservedFileHashes!["Example.cs"]);

        // Check the second write only when the first write left work to do.
        if (!alreadyPresent)
        {
            Assert.Equal(files.SecondRun, files.Writes[1]);
            Assert.NotEqual(files.Commands[1].EffectId, files.Commands[2].EffectId);
            Assert.Equal(SharedEditFiles.Digest("class Changed { }"), files.Commands[2].ObservedFileHashes!["Example.cs"]);
        }
    }

    private sealed class SharedEditFiles : ICommandHandler<ApplySourceEditCommand, SourceEditReceipt>
    {
        private readonly HashSet<RunId> _readers = [];

        public SharedEditFiles(bool alreadyPresent)
        {
            AlreadyPresent = alreadyPresent;
        }

        public bool AlreadyPresent { get; }
        public string Text { get; private set; } = "class Example { }";
        public RunId FirstRun { get; set; }
        public RunId SecondRun { get; set; }
        public int ReadCount { get; private set; }
        public List<ApplySourceEditCommand> Commands { get; } = [];
        public List<RunId> Writes { get; } = [];
        public TaskCompletionSource BothRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstReceipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        public string Read(ToolExecutionContext context)
        {
            // Record each observation and release the writer only after both children read.
            lock (_readers)
            {
                var tracker = Assert.IsType<FileReadTracker>(FileReadTracker.For(context.Invocation));
                tracker.RecordObserved(context.RunId, Path.Combine(context.Invocation.RepositoryPath, "Example.cs"), Digest(Text));
                ReadCount++;
                _readers.Add(context.RunId);

                // Release the first writer after both children have observed the file.
                if (_readers.Count == 2)
                {
                    BothRead.TrySetResult();
                }

                // Return the same text whose digest was recorded.
                return Text;
            }
        }

        public async Task<SourceEditReceipt> HandleAsync(ApplySourceEditCommand command, CancellationToken cancellationToken = default)
        {
            // Capture the command against the current in-memory baseline.
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            var baseline = new WorkspaceBaseline(
                command.WorkspaceId,
                Environment.CurrentDirectory,
                DateTimeOffset.UnixEpoch,
                [new("Example.cs", Digest(Text), Encoding.UTF8.GetByteCount(Text))]);
            var change = Assert.IsType<ReplaceTextMutationProposal>(Assert.Single(command.Instructions.Mutations));
            Assert.Contains(change.ExpectedText, Text, StringComparison.Ordinal);

            // Exercise production scope and freshness admission even when the anchor still matches.
            var resolver = DelegateAgentsToolExecutionTests.CreateEditResolver(baseline);
            await using var workspace = resolver.GetWorkspace(command.WorkspaceId);
            var (_, rejection) = await SourceEditApplication.CheckProposalAsync(command, workspace, resolver, TestPromptLoader.Instance, cancellationToken);

            // Return a freshness conflict without changing the file.
            if (rejection is not null)
            {
                Assert.Equal(SecondRun, command.RunId);
                Assert.Single(Writes);
                Assert.Equal(AlreadyPresent ? "class Changed { int Value; }" : "class Changed { }", Text);
                return rejection;
            }

            // Simulate only the external writer; SourceEditTool records the verified own-write identity.
            var before = Digest(Text);
            Text = Text.Replace(change.ExpectedText, change.ReplacementText, StringComparison.Ordinal);
            Writes.Add(command.RunId);
            return new SourceEditReceipt(command.EffectId, MutationSetId.New(), SourceEditStatus.Applied, ["Example.cs"], "Applied")
            {
                WrittenEndpoints = [new("Example.cs", before, Digest(Text))],
            };
        }
    }

    private sealed class SharedEditReadTool : Tool<ReadFileInput, string>
    {
        private readonly SharedEditFiles _files;

        public SharedEditReadTool(SharedEditFiles files)
        {
            _files = files;
        }

        public override ToolDefinition Definition { get; } = new ReadFileTool(TestPromptLoader.Instance, new SecretOutputSanitizer()).Definition with
        {
            Timeout = Timeout.InfiniteTimeSpan,
            NumberOfExactToolInvocationsPerTurn = int.MaxValue,
        };

        public override Task<ToolExecution<string>> ExecuteAsync(ReadFileInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("Example.cs", input.Path);
            Assert.True(context.Invocation.IsChildAgent);
            Assert.Equal(AgentRunMode.SharedWorkspace, context.Invocation.ChildAssignmentMode);
            return Task.FromResult(new ToolExecution<string>(_files.Read(context), []));
        }

        protected override void ValidateInput(ReadFileInput input)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Path);
        }
    }

    private sealed class SharedEditProvider : IModelProvider
    {
        private readonly SharedEditFiles _files;

        public SharedEditProvider(SharedEditFiles files)
        {
            _files = files;
        }

        public ConcurrentDictionary<RunId, List<ModelStreamRequest>> Requests { get; } = new();

        public async IAsyncEnumerable<ModelChunk> StreamAsync(ModelStreamRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Record the request and identify the child role.
            cancellationToken.ThrowIfCancellationRequested();
            var requests = Requests.GetOrAdd(request.RunId, _ => []);
            requests.Add(request);
            var first = Assert.Single(request.Messages, message => message.SectionId == "child-role-amendment")
                .GetModelVisibleContent().Contains("implementer", StringComparison.Ordinal);

            // Record the first writer's run identity.
            if (first)
            {
                _files.FirstRun = request.RunId;
            }

            // Record the child that must recover from a stale observation.
            else
            {
                _files.SecondRun = request.RunId;
            }

            // Hold model requests, not tool leases, so both reads finish before A writes.
            ModelOutput output;

            // Read before a first edit and again after a conflict.
            if (requests.Count == 1 || (!first && requests.Count == 3))
            {
                output = new ToolRequestModelOutput("read_file", """{"path":"Example.cs"}""");
            }

            // Wait for the required read or receipt before requesting a write.
            else if (requests.Count == 2)
            {
                await (first ? _files.BothRead.Task : _files.FirstReceipt.Task).WaitAsync(cancellationToken);
                var firstReplacement = _files.AlreadyPresent ? "Changed { int Value;" : "Changed {";
                output = Edit(first ? "Example {" : "}", first ? firstReplacement : "int Value; }");
            }

            // Add the value only when the fresh read still shows it is missing.
            else if (!first && requests.Count == 4 && !request.Messages.Last(message => message.ToolName == "read_file")
                .GetModelVisibleContent().Contains("int Value;", StringComparison.Ordinal))
            {
                output = Edit("}", "int Value; }");
            }

            // Finish when the requested change is present.
            else
            {
                // Release the second child after the first receipt is visible.
                if (first)
                {
                    _files.FirstReceipt.TrySetResult();
                }

                // Report completion after the required file state is visible.
                output = new TextModelOutput("The requested change is present.");
            }

            // Deliver the selected action through the normal model stream.
            yield return new ModelChunk { Output = output };
        }

        private static ToolRequestModelOutput Edit(string expected, string replacement)
        {
            return new("edit_source", JsonSerializer.Serialize(new
            {
                rationale = "Apply the needed change.",
                mutations = new[] { new { relativePath = "Example.cs", type = "ReplaceText", expectedText = expected, replacementText = replacement } },
            }));
        }
    }
}
