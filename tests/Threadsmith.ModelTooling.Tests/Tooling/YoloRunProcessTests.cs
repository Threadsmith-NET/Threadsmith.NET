namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public static class YoloRunProcessTests
{
    [Fact]
    public static async Task RawCommandUsesPipelineWithoutApprovalAndCannotSurviveModeOffAsync()
    {
        // Use a synthetic shell file: preparation resolves it, but the process boundary never executes it.
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "threadsmith-yolo-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var shell = Path.Combine(root, OperatingSystem.IsWindows() ? "pwsh.exe" : "bash");
            await File.WriteAllTextAsync(shell, string.Empty, ct);
            var binding = new SessionPolicyBinding();
            binding.Publish(new EffectiveSessionPolicy
            {
                BindingId = Guid.NewGuid(),
                Generation = 1,
                RepositoryPath = root,
                Fingerprint = "yolo-process",
                MaximumTrust = RepositoryTrustLevel.UntrustedInspection,
                ReadFolders = [],
                AllowedExecutables = [],
            });
            var invocation = new ToolInvocationContext
            {
                RepositoryPath = root,
                RequestedBy = "test",
                PolicyBinding = binding,
                SecurityPolicy = binding.Current,
                TrustLevel = RepositoryTrustLevel.UntrustedInspection,
                ApprovedRoots = [],
            };
            var manager = new RecordingProcessManager();
            var tool = new RunProcessTool(manager, TestPromptLoader.Instance, requireApproval: true, shellExecutable: shell);
            var input = new RunProcessInput { Command = "unknown *.cs $(nested) > output.txt; other", WorkingDirectory = root };
            var policy = new DefaultPolicyEngine();
            Assert.False(policy.Evaluate(tool, input, invocation).IsAllowed);
            Assert.True(binding.YoloMode.TrySetEnabled(true));

            // A raw prepared request has no command-policy authority, and the ordinary pipeline needs no approval service.
            var decision = policy.Evaluate(tool, input, invocation);
            Assert.True(decision.IsAllowed);
            Assert.Equal(ApprovalLevel.None, decision.RequiredApproval);
            Assert.Null(decision.CommandDecision);
            Assert.Null(decision.CommandSnapshot);
            var prepared = Assert.IsType<RunProcessInput>(decision.PreparedRun);
            await using var events = new DomainEventStream();
            var coordinator = new CommandPolicyCoordinator();
            using var approval = coordinator.Attach((_, _) => throw new InvalidOperationException("YOLO must not prompt for command approval."));
            var pipeline = new ToolInvocationPipeline(
                new ToolRegistry([tool]),
                policy,
                coordinator,
                events,
                new SecretOutputSanitizer(),
                NullLogger<ToolInvocationPipeline>.Instance,
                timeProvider: new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
            var result = await pipeline.InvokeAsync(
                new ToolInvocationRequest
                {
                    SessionId = SessionId.New(),
                    RunId = RunId.New(),
                    ToolId = "run_process",
                    ArgumentsJson = JsonSerializer.Serialize(input),
                    Context = invocation,
                },
                ct);
            Assert.True(result.Succeeded);
            var request = Assert.Single(manager.Requests);
            Assert.Equal(input.Command, request.Arguments[^1]);
            Assert.Equal(shell, request.FileName);
            Assert.Equal(ProcessRequestOrigin.Model, request.Origin);
            Assert.NotNull(request.PreparedLaunch);

            // Explicit denial is independent of permissions; disabling YOLO invalidates retained raw preparation.
            Assert.False(policy.Evaluate(tool, input, invocation with { DeniedToolIds = ["run_process"] }).IsAllowed);
            Assert.True(binding.YoloMode.TrySetEnabled(false));
            var execution = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), invocation);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(prepared, execution, ct));
            Assert.Single(manager.Requests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingProcessManager : IProcessManager
    {
        public IReadOnlyList<ActiveProcessInfo> ActiveProcesses => [];

        internal List<ProcessExecutionRequest> Requests { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new ProcessExecutionResult(42, 0, "recorded", string.Empty, false, false, false, TimeSpan.Zero));
        }
    }
}
