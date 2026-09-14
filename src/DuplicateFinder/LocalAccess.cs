using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DuplicateFinder;

public sealed class LocalAccess(int port, bool development)
{
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public bool AllowedHost(HostString host) =>
        host.Host is "localhost" or "127.0.0.1" && host.Port == port;

    public bool AllowedOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == "http" && uri.Host is "127.0.0.1" or "localhost" &&
            (uri.Port == port || development && uri.Port == 5173);
    }

    public bool HasToken(string token) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(Token));

    public async Task Invoke(HttpContext context, RequestDelegate next)
    {
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            !AllowedHost(context.Request.Host))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { error = "Only the local application origin is allowed." });
            return;
        }
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.Headers.CacheControl = "no-store";
            var origin = context.Request.Headers.Origin.ToString();
            var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
            if (site == "cross-site" || origin.Length > 0 && !AllowedOrigin(origin))
                throw new AppException("Cross-origin file access is blocked.", 403);
            if (context.Request.Path != "/api/session" &&
                !HasToken(context.Request.Headers["X-App-Token"].ToString()))
                throw new AppException("Local session token is missing or expired. Reload the app.", 403);
        }
        await next(context);
    }
}
