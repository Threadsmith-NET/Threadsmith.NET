namespace Threadsmith.Models.Anthropic;

using System.Net;
using Threadsmith.Models;

/// <summary>Safe status metadata without provider bodies, headers, or credentials.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "RCS1194:Implement exception constructors", Justification = "Internal transport status carrier requires a status and deliberately excludes raw exception bodies.")]
internal sealed class AnthropicHttpFailureException(HttpStatusCode statusCode, TimeSpan? retryAfter, ProviderErrorDetails.Detail details)
    : Exception(ProviderErrorDetails.PreferMessage(details, $"Anthropic request failed with HTTP {(int)statusCode}."))
{
    /// <summary>Provides the bounded native protocol operation or metadata for this adapter.</summary>
    internal HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>Provides the bounded native protocol operation or metadata for this adapter.</summary>
    internal TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>Retains safe details for adapter classification and fallback selection.</summary>
    internal ProviderErrorDetails.Detail Details { get; } = details;
}

/// <summary>Forwards direct API traffic without owning the host HTTP pool.</summary>
internal sealed class AnthropicBorrowedHttpHandler : HttpMessageHandler
{
    private readonly HttpClient _sharedHttpClient;
    private readonly long _maximumResponseBytes;
    private readonly long _maximumSseFrameBytes;
    private readonly Action<long>? _responseBytesObserved;
    private readonly Action? _submissionObserver;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="AnthropicBorrowedHttpHandler"/> class.</summary>
    internal AnthropicBorrowedHttpHandler(HttpClient sharedHttpClient, long maximumResponseBytes = 1048576, Action<long>? responseBytesObserved = null, Action? submissionObserver = null, long maximumSseFrameBytes = 1024 * 1024, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(sharedHttpClient);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumResponseBytes);
        _sharedHttpClient = sharedHttpClient;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSseFrameBytes);
        _maximumSseFrameBytes = maximumSseFrameBytes;
        _maximumResponseBytes = maximumResponseBytes;
        _responseBytesObserved = responseBytesObserved;
        _submissionObserver = submissionObserver;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Constrain SDK traffic to the compiled direct API authority and supported routes.
        var uri = request.RequestUri;
        if (uri?.IsAbsoluteUri != true || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, AnthropicSdkClientFactory.ApiBaseUri.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != 443 || uri.UserInfo.Length != 0
            || (request.Method == HttpMethod.Post
                ? uri.AbsolutePath is not ("/v1/messages" or "/v1/messages/count_tokens")
                : request.Method != HttpMethod.Get || uri.AbsolutePath != "/v1/models"))
        {
            throw new ModelProviderException("The Anthropic SDK attempted a request outside its compiled API surfaces.");
        }

        // HttpClient marks a message as sent before dispatching handlers. A second client needs its own
        // message and content ownership, while every authority/header value still comes from the SDK request.
        using var forwarded = new HttpRequestMessage(request.Method, uri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };
        foreach (var header in request.Headers)
        {
            forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (request.Content is { } requestContent)
        {
            forwarded.Content = new ByteArrayContent(await requestContent.ReadAsByteArrayAsync(cancellationToken));
            foreach (var header in requestContent.Headers)
            {
                forwarded.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        // Observe submission before the shared transport sends the independently owned request.
        cancellationToken.ThrowIfCancellationRequested();
        _submissionObserver?.Invoke();
        var response = await _sharedHttpClient.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        // Transfer only an admitted, bounded response; dispose it on any preparation failure.
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                var credential = request.Headers.TryGetValues("x-api-key", out var keys) ? keys.FirstOrDefault() : null;
                var details = await ProviderErrorDetails.ReadAsync(response, credential, cancellationToken, _timeProvider);
                throw new AnthropicHttpFailureException(response.StatusCode, ModelStreamRetry.ReadRetryAfter(response.Headers, DateTimeOffset.UtcNow), details);
            }

            // Reject declared oversize bodies before installing the streaming byte ceiling.
            var original = response.Content;
            if (_maximumResponseBytes > 0 && original.Headers.ContentLength > _maximumResponseBytes)
            {
                throw new ModelProviderException("Anthropic response exceeded its byte ceiling.");
            }

            var stream = await original.ReadAsStreamAsync(cancellationToken);

            // The host invokes streaming Messages on this surface. Untrusted response media headers
            // cannot disable the frame ceiling that must run before the SDK's SSE parser.
            var expectsSse = request.Method == HttpMethod.Post && uri.AbsolutePath == "/v1/messages";
            var bounded = new StreamContent(new AnthropicBoundedReadStream(stream, original, _maximumResponseBytes, _responseBytesObserved, expectsSse, _maximumSseFrameBytes));
            foreach (var header in original.Headers)
            {
                bounded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = bounded;
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}


