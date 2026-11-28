using System.Net;

namespace FileFerry.Client.WebDav;

/// <summary>
/// <see cref="HttpClient"/> factory for WebDAV: always the managed <see cref="SocketsHttpHandler"/>.
/// Android platform fact: the native handler (Java <c>HttpURLConnection</c>) rejects verbs outside
/// its own list — PROPFIND/MKCOL/MOVE die with a <c>WebException</c> "Expected one of [OPTIONS, GET, …]"
/// before any network I/O. The managed stack sends arbitrary method tokens.
/// </summary>
public static class DavHttpClient
{
    /// <summary>
    /// A route that cannot open this long (a host that drops packets rather than refusing) is
    /// dead, not slow.
    /// </summary>
    private static readonly TimeSpan ConnectBound = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Client with a base address. DAV runs keep no total deadline: the same fixed total that
    /// would cut an honest slow upload on a weak link also never catches the stall it is meant
    /// to chase - a streamed download reads its body after the call's own task completed, past
    /// any such deadline. The run's cancellation stays the bound that knows when work is still
    /// wanted. What the stack can measure per phase is bounded here: the connection that never
    /// opens; the metadata answer that stops mid-body is released by the transport's own read
    /// bound. A quick probe passes its short total - that call genuinely has to answer soon.
    /// </summary>
    public static HttpClient Create(Uri baseAddress, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false, // authentication is stateless Basic; DAV needs no cookie jar
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = ConnectBound,
        };
        return new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            Timeout = timeout ?? Timeout.InfiniteTimeSpan,
        };
    }
}
