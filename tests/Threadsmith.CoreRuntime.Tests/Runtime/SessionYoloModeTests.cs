namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Xunit;

/// <summary>Verifies transient session authority and atomic idle-only changes.</summary>
public static class SessionYoloModeTests
{
    /// <summary>Policy replacement cannot persist or duplicate the session choice.</summary>
    [Fact]
    public static void IdleChangesAreAcceptedAndIndependentOfPolicyPublication()
    {
        var binding = new SessionPolicyBinding();
        var mode = binding.YoloMode;
        Assert.False(mode.IsEnabled);
        Assert.True(mode.TrySetEnabled(true));
        binding.Invalidate();
        Assert.Same(mode, binding.YoloMode);
        Assert.True(mode.IsEnabled);
        Assert.True(mode.TryToggle());
        Assert.False(mode.IsEnabled);
        Assert.False(new SessionPolicyBinding().YoloMode.IsEnabled);
    }

    /// <summary>All active turn owners must finish before changes resume.</summary>
    [Fact]
    public static void OverlappingLeasesFreezeChangesAndRepeatedDisposalIsSafe()
    {
        var mode = new SessionYoloMode();
        Assert.True(mode.TrySetEnabled(true));
        var admission = mode.EnterTurn();
        var run = mode.EnterTurn();

        Assert.False(mode.TryToggle());
        Assert.False(mode.TrySetEnabled(false));
        admission.Dispose();
        admission.Dispose();
        Assert.False(mode.TryToggle());
        Assert.True(mode.IsEnabled);

        run.Dispose();
        run.Dispose();
        Assert.True(mode.IsEnabled);
        Assert.True(mode.TryToggle());
        Assert.False(mode.IsEnabled);
    }
}
