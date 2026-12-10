using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HoYoShadeHub.Helpers;

namespace HoYoShadeHub.Core.Networking;

/// <summary>
/// Marks GitHub rate-limit responses by setting their reason phrase to
/// <see cref="GitHubRateLimitHelper.RateLimitReasonPhrase"/>.
/// <para>
/// EnsureSuccessStatusCode / GetStringAsync / GetFromJsonAsync put the reason phrase into the exception message
/// ("Response status code does not indicate success: 403 (GitHub API rate limit exceeded)."), which is all
/// GitHubRateLimitHelper and the RPC error text have to go on. Nothing else about the response changes:
/// the status code, headers and body stay as they are, so callers that check IsSuccessStatusCode behave as before.
/// </para>
/// It is the outermost handler of DohService.CreateSocketsHttpHandler, so it also sees responses produced by curl (ECH).
/// </summary>
public sealed class GitHubRateLimitMarkerHandler : DelegatingHandler
{
    public GitHubRateLimitMarkerHandler(HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (GitHubRateLimitHelper.IsGitHubRateLimitResponse(response))
        {
            response.ReasonPhrase = GitHubRateLimitHelper.RateLimitReasonPhrase;
        }
        return response;
    }
}
