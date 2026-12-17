namespace Threadsmith.NativeTools.Tests.NativeTools;

using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed class ToolRuntimeOutputLimitTests
{
    [Fact]
    public void DefaultsRaiseSmallDeclarationsAndPreserveLargerOnes()
    {
        // Arrange and act: register declarations below, at, and above the default floor.
        var small = new OutputTool("small", 65536);
        var equal = new OutputTool("equal", 1048576);
        var large = new OutputTool("large", 2097152);
        var registry = new ToolRegistry([small, equal, large]);

        // Assert: only the small declaration changes, without replacing its implementation.
        Assert.Equal(1048576, registry.Get("small").Definition.MaximumOutputBytes);
        Assert.Equal(1048576, registry.Get("equal").Definition.MaximumOutputBytes);
        Assert.Equal(2097152, registry.Get("large").Definition.MaximumOutputBytes);
        Assert.Same(small, registry.GetRegistration("small").Implementation);
        Assert.Same(large, registry.Get("large"));
    }

    [Theory]
    [InlineData(ToolActivitySourceKind.Mcp)]
    [InlineData(ToolActivitySourceKind.Extension)]
    public void DefaultsApplyToDynamicReplacements(ToolActivitySourceKind kind)
    {
        // Arrange: dynamic tools use the same defaults as built-ins.
        var registry = new ToolRegistry([]);
        var source = new ToolActivitySource(kind, "output-test");
        var original = new OutputTool("server:output", 65536);
        registry.RegisterOrReplace(original, source);
        var first = registry.GetRegistration("server:output");
        Assert.Equal(1048576, first.Tool.Definition.MaximumOutputBytes);
        Assert.Equal(source, first.Source);

        // Act and assert: replacement retains its own larger bound and identity checks.
        var replacement = new OutputTool("server:output", 2097152);
        registry.RegisterOrReplace(replacement, source, original);
        Assert.Equal(2097152, registry.Get("server:output").Definition.MaximumOutputBytes);
        Assert.False(registry.Remove("server:output", original));
        Assert.True(registry.Remove("server:output", replacement));
    }

    [Theory]
    [InlineData(32768, null, 32768)]
    [InlineData(null, 16384, 16384)]
    [InlineData(2097152, 16384, 16384)]
    public void OverridesMayRemainBelowDefaultFloor(int? global, int? specific, int expected)
    {
        // Arrange: explicit limits must take precedence even when smaller than the floor.
        var options = new ToolRuntimeOptions
        {
            Defaults = new() { MaximumOutputBytes = global },
            ByTool = specific is { } value ? [new() { ToolId = "output", MaximumOutputBytes = value }] : [],
        };

        // Act and assert.
        var registry = new ToolRegistry([new OutputTool("output", 65536)], runtimeOptions: options);
        Assert.Equal(expected, registry.Get("output").Definition.MaximumOutputBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FloorReachesExecutionWithoutWideningMandatoryCeilingsAsync(bool applyCeiling)
    {
        // Arrange: a payload above the former 64 KiB declaration exercises the real pipeline.
        var tool = new OutputTool("output", 65536, new string('a', 70000));
        var registry = new ToolRegistry([tool]);
        await using var events = new DomainEventStream();
        var pipeline = new ToolInvocationPipeline(
            registry,
            new DefaultPolicyEngine(),
            new AllowApprovalPolicy(),
            events,
            new SecretOutputSanitizer(),
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var policy = new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = Path.GetFullPath("."),
            Fingerprint = "output-test",
            ResourceLimits = ImmutableDictionary<string, int>.Empty.Add("tools:runtime:defaults:maximumOutputBytes", 65536),
        };
        var invocation = new ToolInvocationContext
        {
            RepositoryPath = Path.GetFullPath("."),
            TrustLevel = RepositoryTrustLevel.TrustedRead,
            RequestedBy = "output-tests",
            SecurityPolicy = applyCeiling ? policy : null,
        };

        // Act: the pipeline forwards the final effective bound to the implementation.
        var result = await pipeline.InvokeAsync(
            new ToolInvocationRequest
            {
                SessionId = SessionId.New(),
                RunId = RunId.New(),
                ToolId = "output",
                ArgumentsJson = "{}",
                Context = invocation,
            },
            TestContext.Current.CancellationToken);

        // Assert: defaults admit the larger response; captured policy can still reject it.
        Assert.Equal(applyCeiling ? 65536 : 1048576, tool.ObservedMaximumOutputBytes);
        Assert.Equal(!applyCeiling, result.Succeeded);
        if (applyCeiling)
        {
            Assert.Equal(ToolErrorClassification.OutputLimitExceeded, result.ErrorClassification);
        }
    }

    private sealed class OutputTool : Tool<DateTimeInput, string>
    {
        private readonly string _output;

        public OutputTool(string id, int maximumOutputBytes, string output = "done")
        {
            _output = output;
            Definition = new DateTimeTool(TestPromptLoader.Instance).Definition with
            {
                Id = id,
                Timeout = Timeout.InfiniteTimeSpan,
                MaximumOutputBytes = maximumOutputBytes,
            };
        }

        public override ToolDefinition Definition { get; }

        public int? ObservedMaximumOutputBytes { get; private set; }

        public override Task<ToolExecution<string>> ExecuteAsync(DateTimeInput input, ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObservedMaximumOutputBytes = context.MaximumOutputBytes;
            return Task.FromResult(new ToolExecution<string>(_output, []));
        }

        protected override void ValidateInput(DateTimeInput input)
        {
        }
    }
}
