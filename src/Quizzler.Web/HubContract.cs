using System.Security.Cryptography;
using System.Text;

namespace Quizzler.Web;

/// <summary>
/// MyHub's backend contract (v1), the same rules TheInformantGUI follows:
/// <list type="bullet">
/// <item>listen on 127.0.0.1 only, on the port the hub gives (<c>--port</c>);</item>
/// <item>GET /health answers <c>{"status":"ok","app":id,"version":v}</c> without the token;</item>
/// <item>every other request needs the session token (env HUB_TOKEN, at least 16 characters) in the
///   <c>X-Hub-Token</c> header, never in a URL. The page shell (HTML/JS/CSS, no data) is open, because it has to load
///   before it can send the token, which it reads from the URL fragment;</item>
/// <item>requests whose Host isn't loopback are refused (blocks DNS rebinding);</item>
/// <item>cross-origin calls only from origins in HUB_ORIGIN (comma-separated, loopback only);</item>
/// <item>security headers on everything (CSP self-only, nosniff, no referrer), no caching of API answers.</item>
/// </list>
/// </summary>
public static class HubContract
{
    public const string AppId = "quizzler";
    public const string TokenEnv = "HUB_TOKEN";
    public const string OriginEnv = "HUB_ORIGIN";
    public const string TokenHeader = "X-Hub-Token";
    public const int MinTokenLength = 16;

    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase) { "127.0.0.1", "localhost", "[::1]" };

    /// <summary>Paths served without the token: the health check and the page shell.</summary>
    public static readonly IReadOnlySet<string> OpenPaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "/health", "/", "/index.html", "/app.js", "/hub-kit.css", "/app.css", "/favicon.svg",
    };

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>True for a Host header naming this machine's loopback (with or without a port).</summary>
    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var name = host.StartsWith('[') ? host[..(host.IndexOf(']') + 1)] : host.Split(':')[0];
        return LoopbackHosts.Contains(name);
    }

    public static bool TokenMatches(string? given, string expected) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    /// <summary>Allowed origins from a comma-separated list; only http(s) loopback origins are kept.</summary>
    public static IReadOnlyList<string> ParseOrigins(string? value)
    {
        var result = new List<string>();
        foreach (var raw in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var origin = raw.TrimEnd('/');
            if (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https"
                && uri.AbsolutePath == "/" && uri.Query == "" && uri.Fragment == ""
                && IsLoopbackHost(uri.Authority))
            {
                result.Add(origin);
            }
        }
        return result;
    }

    public static string ContentSecurityPolicy(IReadOnlyList<string> origins)
    {
        var extra = string.Join(' ', origins);
        return "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; " +
               $"connect-src 'self' {extra}".TrimEnd() + "; object-src 'none'; base-uri 'none'; form-action 'none'; " +
               $"frame-ancestors 'self' {extra}".TrimEnd();
    }

    /// <summary>Adds the contract's checks to the pipeline. Call before mapping endpoints.</summary>
    public static void UseHubContract(this WebApplication app, string token, IReadOnlyList<string> origins)
    {
        if (token.Length < MinTokenLength)
            throw new ArgumentException($"A session token of at least {MinTokenLength} characters is required.", nameof(token));

        var csp = ContentSecurityPolicy(origins);
        var allowed = origins.ToHashSet(StringComparer.OrdinalIgnoreCase);

        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var response = context.Response;
            response.OnStarting(() =>
            {
                var h = response.Headers;
                h.ContentSecurityPolicy = csp;
                h.XContentTypeOptions = "nosniff";
                h["Referrer-Policy"] = "no-referrer";
                h["Cross-Origin-Opener-Policy"] = "same-origin";
                h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                if (request.Path.StartsWithSegments("/api") && !h.ContainsKey("Cache-Control")) h.CacheControl = "no-store";
                return Task.CompletedTask;
            });

            if (!IsLoopbackHost(request.Host.Value))
            {
                await Deny(context, StatusCodes.Status421MisdirectedRequest, "host_not_allowed");
                return;
            }

            // CORS only for the origins the hub named (none from MyHub today: the page is same-origin).
            var origin = request.Headers.Origin.ToString();
            if (origin.Length > 0 && allowed.Contains(origin))
            {
                response.Headers.AccessControlAllowOrigin = origin;
                response.Headers.Vary = "Origin";
                if (HttpMethods.IsOptions(request.Method))
                {
                    response.Headers.AccessControlAllowMethods = "GET, POST";
                    response.Headers.AccessControlAllowHeaders = $"{TokenHeader}, Content-Type";
                    response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
            }

            if (!OpenPaths.Contains(request.Path.Value ?? "") && !TokenMatches(request.Headers[TokenHeader].FirstOrDefault(), token))
            {
                await Deny(context, StatusCodes.Status401Unauthorized, "bad_token");
                return;
            }

            await next(context);
        });
    }

    private static Task Deny(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { ok = false, error = new { code } });
    }
}
