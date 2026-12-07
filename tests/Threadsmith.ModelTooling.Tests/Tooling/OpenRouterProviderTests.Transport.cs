namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCompatible.OpenRouter;
using Threadsmith.Telemetry;
using Xunit;

public static partial class OpenRouterProviderTests
{
    /// <summary>Configured dispatch retains safe cause details after replacing the original exception.</summary>
    [Fact]
    public static async Task TransportFailure_ConfiguredLoggingPreservesSanitizedCauseChain()
    {
        var failure = new HttpRequestException(
            HttpRequestError.ConnectionError,
            "PRIVATE_OUTER test-key",
            new IOException("PRIVATE_INNER", new SocketException((int)SocketError.ConnectionReset)));
        using var handler = new TransportFailureHandler(failure, bodyRead: false);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var model = Model() with { RetryMaxAttempts = 2, RetryDelayMilliseconds = 0 };
        var catalog = new EffectiveModelProviderCatalog(new() { Providers = [Configuration(model)] }, new([new OpenRouterProviderRegistration()]));
        var configured = new ConfiguredModelProvider(
            client,
            catalog,
            (_, _) => Task.FromResult<string?>("test-key"),
            timeProvider: new AdvancingTimeProvider(),
            sanitizer: new SecretOutputSanitizer());
        var path = Path.Combine(Path.GetTempPath(), $"threadsmith-transport-{Guid.NewGuid():N}.jsonl");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = new LoggingModelProvider(configured, new JsonlModelExchangeLog(path));

            var error = await Assert.ThrowsAsync<TransientModelException>(() => CollectAsync(provider, Request(), []));

            Assert.Null(error.InnerException);
            Assert.NotNull(error.FailureDetails);
            Assert.Equal(2, handler.Calls);

            // Inspect persisted cause metadata separately from the sanitized exception returned to callers.
            var lines = await File.ReadAllLinesAsync(path, token);
            using var entry = JsonDocument.Parse(lines[^1]);
            Assert.Equal("failure", entry.RootElement.GetProperty("Kind").GetString());
            var details = entry.RootElement.GetProperty("Payload").GetProperty("ExceptionDetails");
            var chain = details.GetProperty("ExceptionChain");
            Assert.Equal(4, chain.GetArrayLength());
            Assert.Equal("ConnectionError", chain[1].GetProperty("HttpRequestError").GetString());
            Assert.Equal("ConnectionReset", chain[3].GetProperty("SocketErrorCode").GetString());
            Assert.True(details.GetProperty("IsTransient").GetBoolean());
            Assert.All(lines, line =>
            {
                Assert.DoesNotContain("PRIVATE_", line, StringComparison.Ordinal);
                Assert.DoesNotContain("test-key", line, StringComparison.Ordinal);
                Assert.DoesNotContain("StackTrace", line, StringComparison.Ordinal);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Transport categories survive both failure phases and the existing retry budget without exposing upstream prose.</summary>
    [Theory]
    [InlineData(false, HttpRequestError.NameResolutionError)]
    [InlineData(false, HttpRequestError.ConnectionError)]
    [InlineData(false, HttpRequestError.HttpProtocolError)]
    [InlineData(false, HttpRequestError.ResponseEnded)]
    [InlineData(true, HttpRequestError.NameResolutionError)]
    [InlineData(true, HttpRequestError.ConnectionError)]
    [InlineData(true, HttpRequestError.HttpProtocolError)]
    [InlineData(true, HttpRequestError.ResponseEnded)]
    public static async Task TransportFailure_PreservesSafeCategoryAfterRetries(bool bodyRead, HttpRequestError category)
    {
        var failure = new HttpRequestException(category, "private-upstream-message https://private.invalid/?credential=secret");
        using var handler = new TransportFailureHandler(failure, bodyRead);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var model = Model() with { RetryMaxAttempts = 3, RetryDelayMilliseconds = 0 };
        var chunks = new List<ModelChunk>();

        var error = await Assert.ThrowsAsync<TransientModelException>(() => CollectAsync(Provider(client, model), Request(), chunks));

        var expectedMessage = bodyRead ? $"OpenRouter connection ended before completion (HTTP {category})."
            : $"OpenRouter transport remained unavailable after 3 attempts (HTTP {category}).";
        Assert.Equal(expectedMessage, error.Message);
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(chunks), StringComparison.Ordinal);
        Assert.Empty(chunks);
        Assert.Equal(3, handler.Calls);
    }

    /// <summary>HTTP I/O errors and wrapped categories retain bounded diagnostics; unclassified I/O stays generic.</summary>
    [Theory]
    [InlineData("http-io", "HTTP ResponseEnded")]
    [InlineData("wrapped-http", "HTTP ConnectionError")]
    [InlineData("io", "I/O failure")]
    public static async Task ResponseBodyFailure_ClassifiesIoWithoutCopyingMessages(string kind, string category)
    {
        const string privateMessage = "private-response-body";
        var failure = kind switch
        {
            "http-io" => new HttpIOException(HttpRequestError.ResponseEnded, privateMessage),
            "wrapped-http" => new IOException(privateMessage, new HttpRequestException(HttpRequestError.ConnectionError, privateMessage)),
            _ => new IOException(privateMessage),
        };
        using var handler = new TransportFailureHandler(failure, bodyRead: true);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var chunks = new List<ModelChunk>();

        var error = await Assert.ThrowsAsync<TransientModelException>(() => CollectAsync(Provider(client, Model() with { RetryMaxAttempts = 3, RetryDelayMilliseconds = 0 }), Request(), chunks));

        Assert.Equal($"OpenRouter connection ended before completion ({category}).", error.Message);
        Assert.DoesNotContain(privateMessage, error.Message, StringComparison.Ordinal);
        Assert.Empty(chunks);
        Assert.Equal(3, handler.Calls);
    }

    /// <summary>Restoring diagnostics does not turn TLS or authentication faults into retryable failures.</summary>
    [Theory]
    [InlineData(false, HttpRequestError.SecureConnectionError)]
    [InlineData(true, HttpRequestError.SecureConnectionError)]
    [InlineData(false, HttpRequestError.UserAuthenticationError)]
    [InlineData(true, HttpRequestError.UserAuthenticationError)]
    public static async Task NontransientTransportFailure_DoesNotRetry(bool bodyRead, HttpRequestError category)
    {
        using var handler = new TransportFailureHandler(new HttpRequestException(category, "fixture"), bodyRead);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var chunks = new List<ModelChunk>();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CollectAsync(Provider(client, Model() with { RetryMaxAttempts = 3, RetryDelayMilliseconds = 0 }), Request(), chunks));

        Assert.Equal(category, error.HttpRequestError);
        Assert.Empty(chunks);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class TransportFailureHandler : HttpMessageHandler
    {
        private readonly Exception _failure;
        private readonly bool _bodyRead;

        public TransportFailureHandler(Exception failure, bool bodyRead)
        {
            _failure = failure;
            _bodyRead = bodyRead;
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return _bodyRead ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TransportFailureStream(_failure)) })
                : Task.FromException<HttpResponseMessage>(_failure);
        }
    }

    private sealed class TransportFailureStream : MemoryStream
    {
        private readonly Exception _failure;

        public TransportFailureStream(Exception failure) => _failure = failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromException<int>(_failure);
        }
    }
}
