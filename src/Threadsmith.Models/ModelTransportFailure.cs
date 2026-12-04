namespace Threadsmith.Models;

using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

/// <summary>Inspects transport causes without retaining exception messages or provider-owned objects.</summary>
public static class ModelTransportFailure
{
    private const int _maximumDepth = 16;

    /// <summary>Captures bounded error codes and classifies known transient causes conservatively.</summary>
    public static ModelTransportFailureDetails Inspect(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Reuse host-owned classification already captured at a provider boundary.
        var retained = exception switch
        {
            TransientModelException transientFailure => transientFailure.FailureDetails,
            ModelProviderException providerFailure => providerFailure.FailureDetails,
            _ => null,
        };
        if (retained is not null)
        {
            return retained;
        }

        // Inspect a bounded cause chain, retaining only scalar diagnostics and known categories.
        var causes = new List<ModelTransportExceptionDetails>();
        var transient = exception.GetType() == typeof(IOException) || exception is EndOfStreamException or TransientModelException;
        var prohibited = false;
        var category = exception is IOException ? "I/O failure" : "Unclassified failure";
        string? permanentCategory = null;
        var current = exception;
        while (current is not null && causes.Count < _maximumDepth)
        {
            var httpError = current switch
            {
                HttpRequestException http => (HttpRequestError?)http.HttpRequestError,
                HttpIOException http => http.HttpRequestError,
                _ => null,
            };
            var socket = current as SocketException;
            var typeName = current.GetType().Name;
            causes.Add(new ModelTransportExceptionDetails
            {
                ExceptionType = typeName.Length > 128 ? typeName[..128] : typeName,
                HResult = current.HResult,
                HttpRequestError = httpError?.ToString(),
                HttpStatusCode = current is HttpRequestException { StatusCode: { } status } ? (int)status : null,
                SocketErrorCode = socket?.SocketErrorCode.ToString(),
                NativeErrorCode = socket?.NativeErrorCode,
            });

            // A permanent or unrecognized cause prevents retry even when another cause is transient.
            if (httpError is { } error)
            {
                if (error != HttpRequestError.Unknown)
                {
                    category = $"HTTP {error}";
                    if (error is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                        or HttpRequestError.HttpProtocolError or HttpRequestError.ResponseEnded)
                    {
                        transient = true;
                    }
                    else
                    {
                        prohibited = true;
                        permanentCategory = category;
                    }
                }
                else if (category is "I/O failure" or "Unclassified failure")
                {
                    category = "HTTP Unknown";
                }

                // HTTP status responses have their own provider policy; do not reinterpret them as socket failures.
                if (current is HttpRequestException { StatusCode: { } responseStatus })
                {
                    prohibited = true;
                    permanentCategory = $"HTTP status {(int)responseStatus}";
                }
            }
            else if (socket is not null)
            {
                category = $"Socket {socket.SocketErrorCode}";
                if (socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted
                    or SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.TryAgain
                    or SocketError.HostNotFound or SocketError.NetworkDown or SocketError.NetworkUnreachable
                    or SocketError.NetworkReset or SocketError.HostDown or SocketError.HostUnreachable)
                {
                    transient = true;
                }
                else
                {
                    prohibited = true;
                    permanentCategory = category;
                }
            }
            else if (current is AuthenticationException or OperationCanceledException)
            {
                prohibited = true;
                permanentCategory = current is AuthenticationException ? "TLS authentication failure" : "Cancellation";
            }
            else if (current is not IOException and not TransientModelException)
            {
                // Unknown application failures must not become retryable just because they wrap a socket error.
                prohibited = true;
            }

            current = current.InnerException;
        }

        // Withhold transient classification when any deeper cause remains uninspected.
        return new ModelTransportFailureDetails
        {
            Category = permanentCategory ?? category,
            IsTransient = transient && !prohibited && current is null,
            ExceptionChain = causes.AsReadOnly(),
            ChainTruncated = current is not null,
        };
    }
}

/// <summary>Safe transport classification and bounded outer-to-inner cause metadata.</summary>
public sealed record ModelTransportFailureDetails
{
    /// <summary>Gets a host-generated description containing only known error categories.</summary>
    public required string Category { get; init; }

    /// <summary>Gets whether a known transient cause was found without a permanent or uninspected cause.</summary>
    public bool IsTransient { get; init; }

    /// <summary>Gets up to sixteen causes, without messages, stack traces, or exception data.</summary>
    public required IReadOnlyList<ModelTransportExceptionDetails> ExceptionChain { get; init; }

    /// <summary>Gets whether deeper causes were omitted and retry classification was withheld.</summary>
    public bool ChainTruncated { get; init; }
}

/// <summary>Provider-neutral scalar diagnostics for one exception in a transport cause chain.</summary>
public sealed record ModelTransportExceptionDetails
{
    /// <summary>Gets the bounded exception type name.</summary>
    public required string ExceptionType { get; init; }

    /// <summary>Gets the numeric runtime error code.</summary>
    public int HResult { get; init; }

    /// <summary>Gets the HTTP transport category when present.</summary>
    public string? HttpRequestError { get; init; }

    /// <summary>Gets the HTTP response status when present.</summary>
    public int? HttpStatusCode { get; init; }

    /// <summary>Gets the portable socket error category when present.</summary>
    public string? SocketErrorCode { get; init; }

    /// <summary>Gets the platform-native socket code when present.</summary>
    public int? NativeErrorCode { get; init; }
}
