namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Tools;
using Xunit;

/// <summary>Verifies configurable operational bounds independently of delegation authority.</summary>
public sealed partial class AgentOperationalLimitTests
{
    /// <summary>Every integer option accepts zero and larger values, but rejects negative configuration.</summary>
    [Fact]
    public void Options_AllIntegerLimitsAreDisableableAndRejectNegatives()
    {
        foreach (var property in typeof(DelegateAgentsOptions).GetProperties()
            .Where(item => item.PropertyType == typeof(int) && item.CanWrite))
        {
            foreach (var value in new[] { 0, int.MaxValue })
            {
                var options = BindOptions(property.Name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                options.Validate();
                Assert.Equal(value, Assert.IsType<int>(property.GetValue(options)));
            }

            var negative = BindOptions(property.Name, "-1");
            Assert.Throws<InvalidOperationException>(negative.Validate);
        }
    }

    /// <summary>The global switch disables request, runtime, summary, result, and child-duration limits.</summary>
    [Fact]
    public void Options_GlobalDisablePreservesConfiguredDefaultsButClearsEffectiveLimits()
    {
        var options = BindOptions(nameof(DelegateAgentsOptions.EnforceOperationalLimits), "false") with
        {
            ChildBudget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.FromMinutes(5)),
        };
        options.Validate();

        Assert.Equal(5, options.MaximumAgents);
        Assert.Equal(0, options.EffectiveLimit(options.MaximumAgents));
        Assert.Equal(0, options.MaximumSummaryCharacters);
        Assert.False(options.ResultLimits.EnforceLimits);
        Assert.False(options.CreateAssignmentLimits().EnforceLimits);
        Assert.Equal(TimeSpan.FromMinutes(5), options.ChildBudget.WallTime);
        Assert.Equal(TimeSpan.Zero, options.EffectiveChildBudget.WallTime);
        Assert.Equal(DateTimeOffset.MaxValue, options.EffectiveChildBudget.CreateDeadline(DateTimeOffset.UtcNow));
        foreach (var property in typeof(DelegateAgentsOptions).GetProperties().Where(item => item.PropertyType == typeof(int)))
        {
            Assert.Equal(0, options.EffectiveLimit(Assert.IsType<int>(property.GetValue(options))));
        }

        Assert.Throws<InvalidOperationException>(() => (options with { MaximumAgents = -1 }).Validate());
    }

    /// <summary>Delegation accepts long task and context text without a character ceiling.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Input_RaisedOrDisabledLimitsAllowValuesBeyondPriorCeilings(bool disabled)
    {
        var options = new DelegateAgentsOptions
        {
            MaximumAgents = disabled ? 0 : 17,
        };
        var input = new DelegateAgentsInput
        {
            Agents = Enumerable.Range(0, 17).Select(_ => new DelegateAgentRequest
            {
                Task = new string('t', 4_097),
                Context = new string('c', 8_193),
                ToolAccess = DelegateAgentToolAccess.ReadOnly,
            }).ToArray(),
        };

        options.Validate();
        DelegateAgentsInputValidator.Validate(input, options);
        DelegateAgentsInputValidator.Validate(input with { Agents = [input.Agents[0]] }, new DelegateAgentsOptions());
        Assert.Throws<ToolArgumentValidationException>(() => DelegateAgentsInputValidator.Validate(input, new DelegateAgentsOptions()));
        Assert.Throws<ToolArgumentValidationException>(() => DelegateAgentsInputValidator.Validate(input with { Agents = [] }, options));
        Assert.Throws<ToolArgumentValidationException>(() => DelegateAgentsInputValidator.Validate(
            input with { Agents = [input.Agents[0] with { Task = " " }] }, options));
        Assert.Throws<ToolArgumentValidationException>(() => DelegateAgentsInputValidator.Validate(
            input with { Agents = [input.Agents[0] with { AgentId = "invalid selector" }] }, options));
    }

    /// <summary>Host validation uses the frozen policy for assignment count, tasks, text, context, and scope length.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Plan_RaisedOrDisabledLimitsSurviveSerialization(bool disabled)
    {
        var limits = new AgentAssignmentLimits
        {
            MaximumAssignments = disabled ? 0 : 17,
            MaximumTasksPerAssignment = disabled ? 0 : 33,
            MaximumTextCharacters = disabled ? 0 : 4_097,
            MaximumContextCharacters = disabled ? 0 : 8_193,
            MaximumScopeCharacters = disabled ? 0 : 1_025,
        };
        var plan = CreatePlan(17) with { AssignmentLimits = limits };
        plan = plan with
        {
            Assignments = plan.Assignments.Select(assignment => assignment with
            {
                Objective = new string('t', 4_097),
                Tasks = Enumerable.Repeat("task", 33).ToArray(),
                InitialContext = new string('c', 8_193),
                Scope = new AgentAssignmentScope { Files = [new string('p', 1_025)] },
            }).ToArray(),
        };

        DelegationPlanValidator.Validate(plan);
        var restored = JsonSerializer.Deserialize<DelegationPlan>(JsonSerializer.Serialize(plan));
        Assert.NotNull(restored);
        Assert.Equal(limits, restored.AssignmentLimits);
        DelegationPlanValidator.Validate(restored);
        DelegationPlanValidator.Validate(plan with { AssignmentLimits = new() { MaximumAssignments = 17, MaximumTasksPerAssignment = 33, MaximumScopeCharacters = 1_025 } });
    }

    /// <summary>Disabling operational limits cannot disable graph, role, path, or tool authority checks.</summary>
    [Fact]
    public void Plan_UnlimitedStillRejectsAuthorityAndGraphViolations()
    {
        var plan = CreatePlan(1);
        var assignment = Assert.Single(plan.Assignments);
        Assert.Throws<UnauthorizedAccessException>(() => DelegationPlanValidator.Validate(plan with
        {
            Assignments = [assignment with { Policy = assignment.Policy with { AllowedToolIds = ["apply_mutation"] } }],
        }));
        Assert.Throws<UnauthorizedAccessException>(() => DelegationPlanValidator.Validate(plan with
        {
            Assignments = [assignment with { Scope = new AgentAssignmentScope { Files = ["../escape"] } }],
        }));
        Assert.Throws<InvalidDataException>(() => DelegationPlanValidator.Validate(plan with
        {
            Assignments = [assignment with { Mode = AgentRunMode.IsolatedWorktreeMutation }],
        }));
        Assert.Throws<InvalidDataException>(() => DelegationPlanValidator.Validate(plan with
        {
            Assignments = [assignment with { Dependencies = [assignment.AssignmentId] }],
        }));
        Assert.Throws<InvalidDataException>(() => DelegationPlanValidator.Validate(plan with { Assignments = [] }));
    }

    /// <summary>Zero means unlimited duration, while very long positive durations remain representable.</summary>
    [Fact]
    public void Budget_ZeroAndVeryLongDurationsAggregateWithoutOverflow()
    {
        var defaults = new DelegateAgentsOptions();
        defaults.Validate();
        Assert.Equal(TimeSpan.Zero, defaults.EffectiveChildBudget.WallTime);
        Assert.Equal(DateTimeOffset.MaxValue, defaults.EffectiveChildBudget.CreateDeadline(DateTimeOffset.UtcNow));
        var configured = BindOptions("ChildBudget:WallTime", "00:05:00");
        configured.Validate();
        Assert.Equal(TimeSpan.FromMinutes(5), configured.EffectiveChildBudget.WallTime);

        var unlimited = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.Zero);
        var longBudget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.MaxValue);
        Assert.Equal(TimeSpan.Zero, AgentResourceBudget.Aggregate([unlimited, longBudget]).WallTime);
        Assert.Equal(TimeSpan.MaxValue, AgentResourceBudget.Aggregate([longBudget, longBudget]).WallTime);
        Assert.Equal(DateTimeOffset.MaxValue, longBudget.CreateDeadline(DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(() => AgentResourceBudget.CreateTelemetryOnly(TimeSpan.FromTicks(-1)));
        new DelegateAgentsOptions { ChildBudget = longBudget }.Validate();
        new DelegateAgentsOptions { ChildBudget = unlimited }.Validate();
        var plan = CreatePlan(1) with { ParentBudget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.FromMinutes(1)) };
        Assert.Throws<InvalidDataException>(() => DelegationPlanValidator.Validate(plan));
    }

    /// <summary>Elapsed child deadlines fail honestly and retain usage for both thrown and returned cancellation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduler_DeadlineIsFailureAndPreservesUsage(bool returnAfterCancellation)
    {
        var plan = CreatePlan(1, TimeSpan.FromSeconds(1));
        var clock = new DeadlineClock(plan.AcceptedAt);
        var runner = new DeadlineRunner(returnAfterCancellation);
        await using var scheduler = new AgentRunScheduler(timeProvider: clock);
        var ct = TestContext.Current.CancellationToken;
        var running = scheduler.RunAsync(plan, runner, ct);
        await runner.Started.Task.WaitAsync(ct);

        // Expire the assignment only after the runner has entered its cancellable wait.
        clock.Advance(TimeSpan.FromSeconds(1));
        var outcome = Assert.Single(await running.WaitAsync(ct));

        Assert.Equal(AgentRunStatus.Failed, outcome.Status);
        Assert.Equal("child timed out: assignment deadline elapsed", outcome.Reason);
        Assert.Equal(17, outcome.Usage.ModelTokens);
        Assert.Equal(runner.ModelProfileId, outcome.ModelProfileId);
        Assert.Null(outcome.Response);
    }

    /// <summary>A targeted user cancellation remains cancellation when no child deadline is configured.</summary>
    [Fact]
    public async Task Scheduler_TargetedCancellationIsNotTimeout()
    {
        var plan = CreatePlan(1);
        var runner = new DeadlineRunner(false);
        await using var scheduler = new AgentRunScheduler(timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var running = scheduler.RunAsync(plan, runner);
        await runner.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(await scheduler.CancelAssignmentAsync(plan.DelegationId, plan.Assignments[0].AssignmentId));
        var outcome = Assert.Single(await running.WaitAsync(TestContext.Current.CancellationToken));

        Assert.Equal(AgentRunStatus.Cancelled, outcome.Status);
        Assert.Equal("child cancellation observed", outcome.Reason);
        Assert.Equal(17, outcome.Usage.ModelTokens);
    }

    private sealed class DeadlineClock : TimeProvider
    {
        private readonly DateTimeOffset _initial;
        private long _ticks;
        private DeadlineTimer? _timer;

        public DeadlineClock(DateTimeOffset initial)
        {
            _initial = initial;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => _initial + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new DeadlineTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timer = timer;
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            Interlocked.Add(ref _ticks, elapsed.Ticks);
            _timer?.Fire();
        }

        private sealed class DeadlineTimer : ITimer
        {
            private readonly DeadlineClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private long _due;
            private bool _disposed;

            public DeadlineTimer(DeadlineClock clock, TimerCallback callback, object? state)
            {
                _clock = clock;
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : _clock.GetTimestamp() + dueTime.Ticks;
                return !_disposed;
            }

            public void Fire()
            {
                if (!_disposed && _clock.GetTimestamp() >= _due)
                {
                    _due = long.MaxValue;
                    _callback(_state);
                }
            }

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class DeadlineRunner(bool returnAfterCancellation) : IAgentAssignmentRunner
    {
        public ModelProfileId ModelProfileId { get; } = ModelProfileId.New();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentRunOutcome> RunAsync(DelegationPlan plan, AgentAssignment assignment, CancellationToken cancellationToken = default)
        {
            var usage = new AgentResourceUsage { ModelTokens = 17 };
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException exception)
            {
                if (!returnAfterCancellation)
                {
                    ChildAgentFailureDetails.Attach(exception, "child cancellation observed", usage, ModelProfileId);
                    throw;
                }
            }

            return new AgentRunOutcome
            {
                AssignmentId = assignment.AssignmentId,
                ChildRunId = assignment.ChildRunId,
                Role = assignment.Role,
                Generation = plan.Provenance.Generation,
                Status = AgentRunStatus.Completed,
                Reason = "late completion",
                Response = "Late response must not be treated as complete.",
                Usage = usage,
                ModelProfileId = ModelProfileId,
            };
        }
    }

    private static DelegateAgentsOptions BindOptions(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"agents:delegation:{key}"] = value })
            .Build();
        using var ownedConfiguration = configuration as IDisposable;
        return configuration.GetSection("agents:delegation").Get<DelegateAgentsOptions>()
            ?? throw new InvalidOperationException("Options were not bound.");
    }

    private static DelegationPlan CreatePlan(int count, TimeSpan? wallTime = null, AgentRole role = AgentRole.Explorer)
    {
        var acceptedAt = DateTimeOffset.UtcNow;
        var budget = AgentResourceBudget.CreateTelemetryOnly(wallTime ?? TimeSpan.Zero);
        var assignments = Enumerable.Range(0, count).Select(_ => new AgentAssignment
        {
            AssignmentId = AgentAssignmentId.New(),
            ChildRunId = RunId.New(),
            Role = role,
            Mode = AgentRunMode.ReadOnlyBaseline,
            Objective = "Inspect the assigned source.",
            Tasks = ["Return evidence-backed findings."],
            OutputSchema = DelegateAgentsContract.FindingSchema,
            StoppingCondition = "Stop after the assigned task.",
            Deadline = budget.CreateDeadline(acceptedAt),
            Scope = new AgentAssignmentScope { IsOwnershipProven = true },
            Policy = new AgentPolicySnapshot
            {
                ModelSelectionRationale = "test",
                ContextPolicyVersion = "agent-context/2",
                ToolPolicyVersion = "delegate-agents-read-only/1",
                ResultLimits = new AgentResultLimits { EnforceLimits = false },
            },
            Budget = budget,
        }).ToArray();
        return new DelegationPlan
        {
            DelegationId = DelegationId.New(),
            Provenance = new DelegationProvenance
            {
                SessionId = SessionId.New(),
                ParentRunId = RunId.New(),
                RepositoryIdentity = "repository",
                BaselineIdentity = "baseline",
                WorkspaceId = WorkspaceId.New(),
                ApprovedPlanIdentity = "approved-test-plan",
                ApprovedPlanRevision = 1,
            },
            Assignments = assignments,
            AssignmentLimits = new AgentAssignmentLimits { EnforceLimits = false },
            ParentBudget = AgentResourceBudget.Aggregate(assignments.Select(item => item.Budget).ToArray()),
            AcceptedAt = acceptedAt,
        };
    }
}
