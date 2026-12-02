using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Tf2MvmTracker.Services;

internal sealed class ProxyFallbackClient(HttpClient? client, HttpClient? directClient, IWebProxy? proxy)
{
    private static readonly HttpClient DefaultClient = CreateClient(useProxy: true);
    private static readonly HttpClient DirectClient = CreateClient(useProxy: false);

    private readonly HttpClient _client = client ?? DefaultClient;
    private readonly HttpClient? _directClient = directClient ?? (client is null ? DirectClient : null);

    private static HttpClient CreateClient(bool useProxy) => new(new HttpClientHandler
    {
        UseProxy = useProxy,
        AllowAutoRedirect = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken ct)
    {
        using var request = createRequest();
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (_directClient is not null && !ct.IsCancellationRequested &&
            IsConnectionFailure(ex, request.Method) && UsesProxy(request.RequestUri!))
        {
            ct.ThrowIfCancellationRequested();
            using var retry = createRequest();
            return await _directClient.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
    }

    private bool UsesProxy(Uri uri)
    {
        var configuredProxy = proxy ?? HttpClient.DefaultProxy;
        return !configuredProxy.IsBypassed(uri) && configuredProxy.GetProxy(uri) is { } target && target != uri;
    }

    private static bool IsConnectionFailure(HttpRequestException error, HttpMethod method)
    {
        if (error.HttpRequestError == HttpRequestError.ProxyTunnelError)
            return error.StatusCode is null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;
        if (error.StatusCode is not null)
            return false;
        if (error.HttpRequestError == HttpRequestError.ConnectionError)
            return true;
        if (error.HttpRequestError != HttpRequestError.Unknown || error.GetBaseException() is not SocketException socket)
            return false;

        // A broken connection after sending a vote may already have changed server state.
        return method == HttpMethod.Get || socket.SocketErrorCode is SocketError.ConnectionRefused
            or SocketError.HostUnreachable or SocketError.NetworkUnreachable;
    }
}
