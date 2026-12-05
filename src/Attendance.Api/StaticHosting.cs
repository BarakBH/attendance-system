using Microsoft.AspNetCore.StaticFiles;

namespace Attendance.Api;

/// <summary>Response policies for the compiled SPA served from wwwroot (DECISIONS D17).</summary>
internal static class StaticHosting
{
    /// <summary>
    /// Applied to every non-API response. The SPA consists of same-origin module scripts and stylesheets and calls only
    /// its own origin, so no inline script or style and no third-party origin is allowed.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; " +
        "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>
    /// <c>index.html</c> must be revalidated so a new deployment is picked up; Vite's <c>/assets</c> files carry a
    /// content hash in their name and never change, so they may be cached indefinitely.
    /// </summary>
    public static void ApplyCacheHeaders(StaticFileResponseContext context)
    {
        var headers = context.Context.Response.Headers;
        headers.CacheControl = context.Context.Request.Path.StartsWithSegments("/assets")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
    }
}
