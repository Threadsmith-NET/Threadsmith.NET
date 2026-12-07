namespace Threadsmith.ModelTooling.Tests.Tooling;

using Threadsmith.Models;
using Xunit;

/// <summary>Verifies bounded cause inspection cannot authorize an unassessed retry.</summary>
public sealed class ModelTransportFailureTests
{
    /// <summary>Omitted causes could contain a permanent error and must prevent classification as transient.</summary>
    [Fact]
    public void Inspect_TruncatedChainWithKnownTransientCause_DoesNotAuthorizeRetry()
    {
        Exception failure = new HttpRequestException(HttpRequestError.ConnectionError, "private");
        for (var index = 0; index < 16; index++)
        {
            failure = new HttpRequestException(HttpRequestError.ConnectionError, "private", failure);
        }

        var details = ModelTransportFailure.Inspect(failure);

        Assert.Equal(16, details.ExceptionChain.Count);
        Assert.True(details.ChainTruncated);
        Assert.False(details.IsTransient);
    }
}
