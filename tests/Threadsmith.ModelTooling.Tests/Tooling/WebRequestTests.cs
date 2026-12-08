namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed class WebRequestTests
{
    [Fact]
    public static void RequestPolicy_BoundsUtf8BytesAndNormalizesContentType()
    {
        var request = new WebFetchRequest
        {
            Reference = "https://example.com/api",
            Method = "post",
            Body = new string('é', 64 * 1024),
        };

        var normalized = WebFetchRequestPolicy.Validate(request);
        var exception = Assert.Throws<WebFetchException>(() =>
            WebFetchRequestPolicy.Validate(request with { Body = request.Body + "a" }));

        Assert.Equal("POST", normalized.Method);
        Assert.Equal("text/plain; charset=utf-8", normalized.ContentType);
        Assert.Equal(WebFetchFailureKind.InvalidRequest, exception.Kind);
        Assert.Equal("post", request.Method);
    }

    [Theory]
    [InlineData("TRACE", null, null)]
    [InlineData("GET", "", null)]
    [InlineData("HEAD", "body", null)]
    [InlineData("POST", null, "text/plain")]
    [InlineData("POST", "body", "text/plain; charset=iso-8859-1")]
    [InlineData("POST", "body", "text/plain\r\nX-Injected: yes")]
    public static void RequestPolicy_RejectsInvalidRequests(string method, string? body, string? contentType)
    {
        var exception = Assert.Throws<WebFetchException>(() => WebFetchRequestPolicy.Validate(
            new WebFetchRequest { Reference = "https://example.com/api", Method = method, Body = body, ContentType = contentType }));

        Assert.Equal(WebFetchFailureKind.InvalidRequest, exception.Kind);
    }

    [Fact]
    public async Task Transport_ForwardsNormalizedMethodExactUtf8BodyAndContentTypeAsync()
    {
        using var handler = new RecordingHandler();
        var transport = CreateTransport(handler);
        var request = new WebFetchRequest
        {
            Reference = "https://example.com/api",
            Method = "patch",
            Body = "{\"value\":\"é\"}",
            ContentType = "application/json",
        };
        var fetcher = new WebContentFetcher(transport, new WebFetchOptions(), TestPromptLoader.Instance, new FakeTimeProvider());

        var response = await fetcher.FetchAsync(
            new Uri(request.Reference),
            WebFetchSourceKind.SearchResult,
            new HashSet<string>(),
            request: request,
            cancellationToken: TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("PATCH", sent.Method);
        Assert.Equal(Encoding.UTF8.GetBytes(request.Body), sent.Body);
        Assert.Equal("application/json; charset=utf-8", sent.ContentType);
        Assert.Equal("PATCH", response.Method);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("content", response.Text);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("HEAD")]
    public async Task Transport_NonGetRedirectDoesNotResendAsync(string method)
    {
        using var handler = new RecordingHandler { RedirectFirst = true };
        var transport = CreateTransport(handler);
        var uri = new Uri("https://example.com/start");
        var options = new WebFetchOptions { Request = new WebFetchRequest { Reference = uri.AbsoluteUri, Method = method } };

        var exception = await Assert.ThrowsAsync<WebFetchException>(() => transport.GetAsync(
            uri,
            WebFetchSourceKind.SearchResult,
            new HashSet<string>(),
            options,
            TestContext.Current.CancellationToken));

        Assert.Equal(WebFetchFailureKind.RedirectDenied, exception.Kind);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Transport_GetStillFollowsSameOriginRedirectAsync()
    {
        using var handler = new RecordingHandler { RedirectFirst = true };
        var transport = CreateTransport(handler);
        var uri = new Uri("https://example.com/start");

        var response = await transport.GetAsync(
            uri,
            WebFetchSourceKind.SearchResult,
            new HashSet<string>(),
            new WebFetchOptions(),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal("GET", request.Method));
        Assert.Equal(new Uri("https://example.com/final"), response.FinalUri);
        Assert.Single(response.Redirects);
    }

    [Theory]
    [InlineData("HEAD", HttpStatusCode.OK)]
    [InlineData("POST", HttpStatusCode.NoContent)]
    [InlineData("DELETE", HttpStatusCode.ResetContent)]
    public async Task Fetcher_HeadAndNoContentStatusesSucceedWithoutTextualMediaAsync(string method, HttpStatusCode status)
    {
        using var handler = new RecordingHandler { Status = status, OmitContentType = true };
        var fetcher = new WebContentFetcher(CreateTransport(handler), new WebFetchOptions(), TestPromptLoader.Instance, new FakeTimeProvider());
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = method };

        var response = await fetcher.FetchAsync(
            new Uri(request.Reference),
            WebFetchSourceKind.SearchResult,
            new HashSet<string>(),
            request: request,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(method, response.Method);
        Assert.Equal((int)status, response.StatusCode);
        Assert.Empty(response.Text);
        Assert.Equal(0, response.DecodedBytes);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(DirectFetchApprovalOutcome.Denied, ToolErrorClassification.ApprovalDenied)]
    [InlineData(DirectFetchApprovalOutcome.Unavailable, ToolErrorClassification.DirectAuthorizationRequired)]
    [InlineData(DirectFetchApprovalOutcome.ApprovedForUser, ToolErrorClassification.ApprovalDenied)]
    public async Task Tool_NonGetCannotUseSearchHostGrantOrUnsupportedApprovalAsync(
        DirectFetchApprovalOutcome outcome, ToolErrorClassification classification)
    {
        var fixture = new ApprovalFixture(outcome);
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "POST", Body = "é" };

        var exception = await Assert.ThrowsAsync<ToolExecutionException>(() => fixture.Tool.ExecuteAsync(
            request, fixture.Context, TestContext.Current.CancellationToken));

        Assert.Equal(classification, exception.ErrorClassification);
        Assert.Empty(fixture.Fetcher.Requests);
        var approval = Assert.Single(fixture.Prompt.Requests);
        Assert.Equal("POST", approval.Method);
        Assert.Equal(2, approval.BodyBytes);
        Assert.Equal("text/plain; charset=utf-8", approval.ContentType);
        Assert.NotNull(approval.RequestDigest);
        Assert.NotNull(approval.RequestDetails);
        using var details = JsonDocument.Parse(approval.RequestDetails);
        Assert.Equal(request.Body, details.RootElement.GetProperty("body").GetString());
        Assert.Equal(request.Reference, details.RootElement.GetProperty("url").GetString());
        Assert.DoesNotContain("RequestDetails", JsonSerializer.Serialize(approval), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_OneAttemptPromptsAgainAndDoesNotConsumeGetAuthorityAsync()
    {
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.Approved);
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "PUT", Body = "value" };
        fixture.Authority.GrantDirectUrlChain(fixture.Context.Invocation.RepositoryPath, fixture.Context.SessionId, [request.Reference]);

        await fixture.Tool.ExecuteAsync(request, fixture.Context, TestContext.Current.CancellationToken);
        await fixture.Tool.ExecuteAsync(request, fixture.Context with { ToolInvocationId = ToolInvocationId.New() }, TestContext.Current.CancellationToken);
        await fixture.Tool.ExecuteAsync(request with { Method = "GET", Body = null }, fixture.Context, TestContext.Current.CancellationToken);

        Assert.Equal(2, fixture.Prompt.Requests.Count);
        Assert.Equal(3, fixture.Fetcher.Requests.Count);
        Assert.Equal("PUT", fixture.Fetcher.Requests[0].Method);
        Assert.Equal("value", fixture.Fetcher.Requests[0].Body);
        Assert.Equal("text/plain; charset=utf-8", fixture.Fetcher.Requests[0].ContentType);
    }

    [Fact]
    public async Task Tool_SessionApprovalNormalizesAndBindsEveryRequestComponentThenRevokesAsync()
    {
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.ApprovedForSession);
        var request = new WebFetchRequest { Reference = "https://example.com/api?q=1", Method = "post", Body = "value" };

        // Equivalent normalized requests share approval; each semantic change requires a new decision.
        await fixture.Tool.ExecuteAsync(request, fixture.Context, TestContext.Current.CancellationToken);
        await fixture.Tool.ExecuteAsync(
            request with { Method = "POST", ContentType = "text/plain; charset=utf-8" },
            fixture.Context with { ToolInvocationId = ToolInvocationId.New() },
            TestContext.Current.CancellationToken);
        Assert.Single(fixture.Prompt.Requests);
        WebFetchRequest[] changed =
        [
            request with { Method = "PUT" },
            request with { Reference = "https://example.com/api?q=2" },
            request with { Body = "changed" },
            request with { ContentType = "application/json" },
        ];
        foreach (var candidate in changed)
        {
            await fixture.Tool.ExecuteAsync(candidate, fixture.Context, TestContext.Current.CancellationToken);
        }

        Assert.Equal(5, fixture.Prompt.Requests.Count);
        Assert.Equal(5, fixture.Prompt.Requests.Select(item => item.RequestDigest).Distinct().Count());
        fixture.Authority.RevokeAll();
        fixture.Activate();
        await fixture.Tool.ExecuteAsync(request, fixture.Context, TestContext.Current.CancellationToken);
        Assert.Equal(6, fixture.Prompt.Requests.Count);
        Assert.Equal(7, fixture.Fetcher.Requests.Count);
    }

    [Fact]
    public async Task Tool_CancellationDuringApprovalDoesNotSendAsync()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.Approved);
        fixture.Prompt.BeforeReturn = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Tool.ExecuteAsync(
            new WebFetchRequest { Reference = "https://example.com/api", Method = "DELETE" }, fixture.Context, cancellation.Token));

        Assert.Single(fixture.Prompt.Requests);
        Assert.Empty(fixture.Fetcher.Requests);
    }

    [Fact]
    public async Task Tool_SessionRequestApprovalSurvivesRunCompletionButNotSessionChangeAsync()
    {
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.ApprovedForSession);
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "HEAD" };
        await fixture.Tool.ExecuteAsync(request, fixture.Context, TestContext.Current.CancellationToken);
        fixture.Authority.RevokeRun(fixture.Context.SessionId, fixture.Context.RunId);
        var next = fixture.Context with { RunId = RunId.New(), ToolInvocationId = ToolInvocationId.New() };

        await fixture.Tool.ExecuteAsync(request, next, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<WebFetchException>(() => fixture.Tool.ExecuteAsync(
            request, next with { SessionId = SessionId.New() }, TestContext.Current.CancellationToken));

        Assert.Single(fixture.Prompt.Requests);
        Assert.Equal(2, fixture.Fetcher.Requests.Count);
    }

    [Fact]
    public async Task Tool_RevocationWhileApprovalPendingPreventsSendingAsync()
    {
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.ApprovedForSession);
        fixture.Prompt.BeforeReturn = fixture.Authority.RevokeAll;

        await Assert.ThrowsAsync<WebFetchException>(() => fixture.Tool.ExecuteAsync(
            new WebFetchRequest { Reference = "https://example.com/api", Method = "POST" },
            fixture.Context,
            TestContext.Current.CancellationToken));

        Assert.Single(fixture.Prompt.Requests);
        Assert.Empty(fixture.Fetcher.Requests);
    }

    [Fact]
    public async Task Tool_ReadOnlyChildCannotSendNonGetEvenWithSessionApprovalAsync()
    {
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.ApprovedForSession);
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "POST" };
        await fixture.Tool.ExecuteAsync(request, fixture.Context, TestContext.Current.CancellationToken);
        var child = fixture.Context with
        {
            Invocation = fixture.Context.Invocation with { IsChildAgent = true, ChildAssignmentMode = AgentRunMode.ReadOnlyReview },
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Tool.ExecuteAsync(
            request, child, TestContext.Current.CancellationToken));

        Assert.Single(fixture.Prompt.Requests);
        Assert.Single(fixture.Fetcher.Requests);
    }

    [Theory]
    [InlineData(DirectFetchApprovalOutcome.Denied, ToolErrorClassification.ApprovalDenied)]
    [InlineData(DirectFetchApprovalOutcome.Unavailable, ToolErrorClassification.DirectAuthorizationRequired)]
    public async Task Pipeline_RejectedApprovalReportsNotStartedAsync(
        DirectFetchApprovalOutcome outcome, ToolErrorClassification classification)
    {
        // Arrange
        var fixture = new ApprovalFixture(outcome);
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "POST" };

        // Act
        var result = await InvokePipelineAsync(fixture, request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(classification, result.Result?.ErrorClassification);
        AssertNotStarted(result);
        Assert.Single(fixture.Prompt.Requests);
        Assert.Empty(fixture.Fetcher.Requests);
    }

    [Fact]
    public async Task Pipeline_CancellationDuringApprovalReportsNotStartedAsync()
    {
        // Arrange
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.Approved);
        fixture.Prompt.BeforeReturn = cancellation.Cancel;

        // Act
        var result = await InvokePipelineAsync(
            fixture, new WebFetchRequest { Reference = "https://example.com/api", Method = "DELETE" }, cancellation.Token);

        // Assert
        Assert.Null(result.Result);
        Assert.Contains("cancelled", result.Terminal.Error, StringComparison.Ordinal);
        AssertNotStarted(result);
        Assert.Single(fixture.Prompt.Requests);
        Assert.Empty(fixture.Fetcher.Requests);
    }

    [Fact]
    public async Task Pipeline_DestinationAdmissionFailureReportsNotStartedAsync()
    {
        // Arrange: reject the endpoint after approval, before the HTTP handoff.
        var transport = new PublicHttpsWebContentTransport((_, _) => Task.FromException<HttpClient>(
            new WebFetchException(WebFetchFailureKind.UnsafeDestination, "The endpoint is not public.")));
        var fetcher = new WebContentFetcher(transport, new WebFetchOptions(), TestPromptLoader.Instance, new FakeTimeProvider());
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.Approved, fetcher);

        // Act
        var result = await InvokePipelineAsync(
            fixture, new WebFetchRequest { Reference = "https://example.com/api", Method = "POST" }, TestContext.Current.CancellationToken);

        // Assert
        AssertNotStarted(result);
        Assert.Single(fixture.Prompt.Requests);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Pipeline_CancellationAfterSendOnlyMarksNonGetUncertainAsync(string method)
    {
        // Arrange: cancel inside the HTTP handoff, not during approval or endpoint admission.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new RecordingHandler { BeforeResponse = cancellation.Cancel };
        var fetcher = new WebContentFetcher(CreateTransport(handler), new WebFetchOptions(), TestPromptLoader.Instance, new FakeTimeProvider());
        var fixture = new ApprovalFixture(DirectFetchApprovalOutcome.Approved, fetcher);

        // Act
        var result = await InvokePipelineAsync(
            fixture, new WebFetchRequest { Reference = "https://example.com/api", Method = method }, cancellation.Token);

        // Assert
        Assert.Null(result.Result);
        Assert.Contains("cancelled", result.Terminal.Error, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
        if (method == "GET")
        {
            AssertNotStarted(result);
            Assert.Empty(fixture.Prompt.Requests);
        }
        else
        {
            Assert.False(result.Terminal.Succeeded);
            using var details = JsonDocument.Parse(Assert.IsType<string>(result.Terminal.ResultJson));
            Assert.Equal("unknown", details.RootElement.GetProperty("outcome").GetString());
            Assert.Contains("Verify external state before retrying", result.Terminal.Error, StringComparison.Ordinal);
            Assert.Single(fixture.Prompt.Requests);
        }
    }

    [Fact]
    public async Task Transport_ClosedDispatchGatePreventsHttpHandoffAsync()
    {
        // Arrange
        using var handler = new RecordingHandler();
        var fetcher = new WebContentFetcher(CreateTransport(handler), new WebFetchOptions(), TestPromptLoader.Instance, new FakeTimeProvider());
        var request = new WebFetchRequest { Reference = "https://example.com/api", Method = "POST" };
        var markers = 0;

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => fetcher.FetchAsync(
            new Uri(request.Reference),
            WebFetchSourceKind.SearchResult,
            new HashSet<string>(),
            request: request,
            markDispatched: () =>
            {
                markers++;
                throw new InvalidOperationException("The dispatch gate is closed.");
            },
            cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(1, markers);
        Assert.Empty(handler.Requests);
    }

    private static void AssertNotStarted(PipelineRun run)
    {
        var result = run.Terminal;
        Assert.False(result.Succeeded);
        using var details = JsonDocument.Parse(Assert.IsType<string>(result.ResultJson));
        Assert.Equal("notStarted", details.RootElement.GetProperty("outcome").GetString());
        Assert.DoesNotContain("Verify external state before retrying", result.Error, StringComparison.Ordinal);
    }

    private static async Task<PipelineRun> InvokePipelineAsync(
        ApprovalFixture fixture, WebFetchRequest request, CancellationToken cancellationToken)
    {
        // Observe the terminal publication before starting the shared invocation path.
        await using var events = new DomainEventStream();
        var observed = new ConcurrentQueue<ToolInvocationCompleted>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe((item, _) =>
        {
            if (item is ToolInvocationCompleted terminal)
            {
                observed.Enqueue(terminal);
                completed.TrySetResult();
            }

            return Task.CompletedTask;
        });
        var pipeline = new ToolInvocationPipeline(
            new ToolRegistry([fixture.Tool]),
            new DefaultPolicyEngine(),
            new DenyApprovalPolicy(),
            events,
            new SecretOutputSanitizer(),
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new FakeTimeProvider());

        // Join completion using the runner token even when the operation itself is cancelled.
        ToolInvocationResult? result = null;
        try
        {
            result = await pipeline.InvokeAsync(
                new ToolInvocationRequest
                {
                    SessionId = fixture.Context.SessionId,
                    RunId = fixture.Context.RunId,
                    ToolId = fixture.Tool.Definition.Id,
                    ArgumentsJson = JsonSerializer.Serialize(request),
                    Context = fixture.Context.Invocation,
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is rethrown only after terminal publication; inspect that authoritative event.
        }

        await completed.Task.WaitAsync(TestContext.Current.CancellationToken);
        var terminal = Assert.Single(observed);
        if (result is not null)
        {
            Assert.Equal(result.ResultJson, terminal.ResultJson);
            Assert.Equal(result.Error, terminal.Error);
        }

        return new PipelineRun(result, terminal);
    }

    private static PublicHttpsWebContentTransport CreateTransport(RecordingHandler handler)
    {
        return new PublicHttpsWebContentTransport((_, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
        });
    }

    private sealed record PipelineRun(ToolInvocationResult? Result, ToolInvocationCompleted Terminal);

    private sealed record SentRequest(string Method, byte[] Body, string? ContentType);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        public Action? BeforeResponse { get; init; }

        public bool RedirectFirst { get; init; }

        public bool OmitContentType { get; init; }

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new SentRequest(request.Method.Method, bytes, request.Content?.Headers.ContentType?.ToString()));
            BeforeResponse?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (RedirectFirst && Requests.Count == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("/final", UriKind.Relative);
                return redirect;
            }

            var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("content")) };
            if (!OmitContentType)
            {
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            }

            return response;
        }
    }

    private sealed class ApprovalFixture
    {
        public ApprovalFixture(DirectFetchApprovalOutcome outcome, IWebContentFetcher? fetcher = null)
        {
            var options = new WebFetchOptions();
            Authority = new WebFetchAuthorizationAuthority(new WebFetchOptionsState(options), new FakeTimeProvider());
            Context = new ToolExecutionContext(
                ToolInvocationId.New(),
                SessionId.New(),
                RunId.New(),
                new ToolInvocationContext
                {
                    RepositoryPath = Path.Combine(Path.GetTempPath(), "threadsmith-web-request-synthetic"),
                    RequestedBy = "test",
                    AllowedNetworkHosts = ["example.com"],
                });
            Prompt = new ApprovalPrompt(outcome);
            Fetcher = new RecordingFetcher();
            Tool = new WebFetchTool(fetcher ?? Fetcher, Authority, options, TestPromptLoader.Instance, Prompt);
            Activate();
        }

        public WebFetchAuthorizationAuthority Authority { get; }

        public ToolExecutionContext Context { get; }

        public ApprovalPrompt Prompt { get; }

        public RecordingFetcher Fetcher { get; }

        public WebFetchTool Tool { get; }

        public void Activate()
        {
            _ = Authority.IssueSearchResult(
                Context.Invocation.RepositoryPath,
                new Uri("https://example.com/result"),
                Context.SessionId,
                Context.RunId,
                Context.ToolInvocationId,
                "test",
                "query",
                1);
        }
    }

    private sealed class ApprovalPrompt : IDirectFetchApprovalPrompt
    {
        private readonly DirectFetchApprovalOutcome _outcome;

        public ApprovalPrompt(DirectFetchApprovalOutcome outcome)
        {
            _outcome = outcome;
        }

        public List<DirectFetchApprovalRequest> Requests { get; } = [];

        public Action? BeforeReturn { get; set; }

        public Task<DirectFetchApprovalOutcome> RequestApprovalAsync(DirectFetchApprovalRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            BeforeReturn?.Invoke();
            return Task.FromResult(_outcome);
        }
    }

    private sealed class RecordingFetcher : IWebContentFetcher
    {
        public List<WebFetchRequest> Requests { get; } = [];

        public Task<WebFetchResponse> FetchAsync(
            Uri uri,
            WebFetchSourceKind sourceKind,
            IReadOnlySet<string> authorizedDirectUrlDigests,
            ToolInvocationContext? invocation = null,
            TimeSpan? executionTimeout = null,
            WebFetchRequest? request = null,
            Action? markDispatched = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var suppliedRequest = Assert.IsType<WebFetchRequest>(request);
            markDispatched?.Invoke();
            Requests.Add(suppliedRequest);
            return Task.FromResult(new WebFetchResponse
            {
                Method = suppliedRequest.Method,
                Provenance = new WebFetchProvenance
                {
                    SourceKind = sourceKind,
                    RequestedUrl = WebFetchUrlPolicy.Sanitize(uri),
                    FinalUrl = WebFetchUrlPolicy.Sanitize(uri),
                    RequestedUrlDigest = WebFetchUrlPolicy.Digest(uri),
                    FinalUrlDigest = WebFetchUrlPolicy.Digest(uri),
                    RetrievedAt = DateTimeOffset.UnixEpoch,
                },
                MediaType = "text/plain",
                CharacterEncoding = "utf-8",
                Text = "content",
                SourceDigest = new string('a', 64),
                TextDigest = new string('a', 64),
                TrustBoundary = "Untrusted external evidence",
            });
        }
    }
}
