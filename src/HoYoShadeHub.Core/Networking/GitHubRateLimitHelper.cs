using System;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace HoYoShadeHub.Helpers;

/// <summary>
/// Helper for detecting GitHub API rate limit errors.
/// <para>
/// A 403/429 alone does not mean "GitHub rate limit": download proxies, firewalls and Cloudflare itself answer
/// with 403/429 too. GitHub's rate-limit responses carry their own headers (<c>x-ratelimit-remaining: 0</c>, or
/// <c>Retry-After</c> on a GitHub response for secondary limits), which proxies pass through.
/// <see cref="HoYoShadeHub.Core.Networking.GitHubRateLimitMarkerHandler"/> recognises those responses and sets their
/// reason phrase to <see cref="RateLimitReasonPhrase"/>, so the exception message ("... 403 (GitHub API rate limit
/// exceeded).") identifies them, also after the message crossed the RPC boundary as plain text.
/// </para>
/// </summary>
public static class GitHubRateLimitHelper
{
    /// <summary>
    /// Reason phrase set on responses recognised as a GitHub rate limit.
    /// </summary>
    public const string RateLimitReasonPhrase = "GitHub API rate limit exceeded";


    /// <summary>
    /// True if the response is GitHub telling the client it hit a (primary or secondary) rate limit.
    /// </summary>
    public static bool IsGitHubRateLimitResponse(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            return false;
        }

        // Primary limit: quota for this IP / token used up.
        if (response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
            && remaining.Any(v => v.Trim() == "0"))
        {
            return true;
        }

        // Secondary limit: GitHub asks to retry later. Only for responses that come from GitHub,
        // so a proxy's or Cloudflare's own 429 with Retry-After does not count.
        bool fromGitHub = response.Headers.Contains("x-github-request-id") || response.Headers.Contains("x-ratelimit-limit");
        return fromGitHub && response.Headers.RetryAfter != null;
    }


    /// <summary>
    /// Checks if the given exception is caused by a GitHub rate limit.
    /// </summary>
    /// <param name="ex">The exception to check.</param>
    /// <returns>True if the exception indicates rate limit was exceeded; otherwise, false.</returns>
    public static bool IsRateLimitExceeded(Exception? ex)
    {
        if (ex == null)
        {
            return false;
        }

        if (ex is AggregateException aggEx && aggEx.InnerExceptions.Count > 0)
        {
            return aggEx.InnerExceptions.Any(IsRateLimitExceeded);
        }

        if (ex.InnerException != null && IsRateLimitExceeded(ex.InnerException))
        {
            return true;
        }

        // The status code alone is not used: see the class remarks. A GitHub rate limit is recognised by the
        // reason phrase set by GitHubRateLimitMarkerHandler, or GitHub's own text ("API rate limit exceeded",
        // "secondary rate limit"). Both contain "rate limit". Digits such as "403"/"429" are not matched:
        // byte counts, ports, URLs and Windows error codes contain them too.
        return ex.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }
}
