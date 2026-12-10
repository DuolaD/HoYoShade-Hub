using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Core.Networking;

/// <summary>
/// While DoH is on, keeps requests on HTTP/2 or lower.
/// <para>
/// HTTP/3 runs over QUIC, and SocketsHttpHandler does not call <c>ConnectCallback</c> for QUIC connections:
/// it resolves the host through the system DNS itself. A request with <see cref="HttpVersionPolicy.RequestVersionOrHigher"/>
/// (used across the app) is upgraded to HTTP/3 as soon as the server advertises <c>Alt-Svc: h3</c>, which would
/// silently bypass DoH for every request after the first one.
/// </para>
/// <para>
/// HTTP/1.1 and HTTP/2 negotiation is unchanged. When DoH is off, requests are left alone and HTTP/3 stays available.
/// </para>
/// </summary>
internal sealed class DohHttpVersionLimitHandler : DelegatingHandler
{
    private readonly bool? _dohEnabledOverride;

    public DohHttpVersionLimitHandler(HttpMessageHandler innerHandler, bool? dohEnabledOverride)
        : base(innerHandler)
    {
        _dohEnabledOverride = dohEnabledOverride;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_dohEnabledOverride ?? DohService.Enabled)
        {
            LimitToHttp2(request);
        }

        return base.SendAsync(request, cancellationToken);
    }

    internal static void LimitToHttp2(HttpRequestMessage request)
    {
        // "1.1 or higher" / "2.0 or higher" / "3.0 ..." all become "2.0 or lower":
        // HTTP/2 is still negotiated through ALPN when the server offers it, HTTP/1.1 otherwise, never HTTP/3.
        // Requests already limited to HTTP/2 or lower (the default for a new HttpRequestMessage) are untouched.
        if (request.Version.Major >= 3 || request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher)
        {
            request.Version = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
    }
}
