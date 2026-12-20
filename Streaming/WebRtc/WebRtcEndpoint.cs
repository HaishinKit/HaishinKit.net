using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace HaishinKit.Streaming.WebRtc;

internal sealed class WebRtcEndpoint
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
    private readonly Uri url;
    private readonly string? token;
    private Uri? resource;

    public WebRtcEndpoint(Uri url, string? token)
    {
        if (!string.IsNullOrEmpty(token) && url.Scheme != "https" && !url.IsLoopback)
            throw new IOException("Bearer authentication requires HTTPS for remote WebRTC endpoints.");
        this.url = url;
        this.token = token;
    }

    public bool HasSession => Volatile.Read(ref resource) is not null;

    internal static bool IsHttp(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "http" or "https" } &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal async Task<string> OfferAsync(string sdp, CancellationToken cancellation)
    {
        Uri target = url;
        for (int redirects = 0; ; redirects++)
        {
            using var request = Request(HttpMethod.Post, target);
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(sdp));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                redirects < 5 && response.Headers.Location is { } redirect &&
                Uri.TryCreate(target, redirect, out var next) && IsHttp(next) &&
                (target.Scheme == "http" || next.Scheme == "https"))
            {
                target = next;
                continue;
            }

            if (response.StatusCode != HttpStatusCode.Created)
                throw new IOException($"WebRTC SDP offer failed (HTTP {(int)response.StatusCode}).");
            if (response.Headers.Location is not { } location ||
                !Uri.TryCreate(target, location, out var session) || !IsHttp(session) ||
                (target.Scheme == "https" && session.Scheme != "https"))
                throw new IOException("The WebRTC endpoint returned an invalid session Location.");
            resource = session;
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/sdp",
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("The WebRTC endpoint did not return application/sdp.");
            await response.Content.LoadIntoBufferAsync(256 * 1024, cancellation).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(CancellationToken cancellation)
    {
        Uri? session = Volatile.Read(ref resource);
        if (session is null)
            return;
        using var request = Request(HttpMethod.Delete, session);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            throw new IOException($"WebRTC session deletion failed (HTTP {(int)response.StatusCode}).");
        Interlocked.CompareExchange(ref resource, null, session);
    }

    private HttpRequestMessage Request(HttpMethod method, Uri target)
    {
        var request = new HttpRequestMessage(method, target);
        if (!string.IsNullOrEmpty(token) && target.Scheme == url.Scheme &&
            target.IdnHost == url.IdnHost && target.Port == url.Port)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}
