using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Options;

namespace Probate.Api.Infrastructure.Csrf
{
    /// <summary>
    /// Rejects unsafe requests sent by another site, including same-site
    /// *.gov.bc.ca hosts that SameSite=Lax lets through. Uses Sec-Fetch-Site when
    /// the browser sends it and falls back to Origin. Requests with neither
    /// header (non-browser clients) still need a valid anti-forgery token.
    /// </summary>
    public sealed class SameOriginRequestMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<SameOriginRequestMiddleware> _logger;
        private readonly string[] _allowedOrigins;

        public SameOriginRequestMiddleware(
            RequestDelegate next,
            IOptions<CorsOptions> corsOptions,
            ILogger<SameOriginRequestMiddleware> logger
        )
        {
            _next = next;
            _logger = logger;
            _allowedOrigins = (corsOptions.Value.AllowedOrigins ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(NormalizeOrigin)
                .ToArray();
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (IsAllowed(context.Request))
            {
                await _next(context);
                return;
            }

            _logger.LogWarning(
                "Blocked cross-site {Method} {Path} (Sec-Fetch-Site: {SecFetchSite}, Origin: {Origin})",
                SanitizeForLog(context.Request.Method),
                SanitizeForLog(context.Request.Path.ToString()),
                SanitizeForLog(context.Request.Headers["Sec-Fetch-Site"].ToString()),
                SanitizeForLog(context.Request.Headers.Origin.ToString())
            );

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Status = StatusCodes.Status403Forbidden,
                    Title = "Cross-site request blocked.",
                },
                options: null,
                contentType: "application/problem+json"
            );
        }

        private bool IsAllowed(HttpRequest request)
        {
            if (
                HttpMethods.IsGet(request.Method)
                || HttpMethods.IsHead(request.Method)
                || HttpMethods.IsOptions(request.Method)
                || HttpMethods.IsTrace(request.Method)
            )
                return true;

            // Keycloak returns to the OIDC callback with a cross-site form_post.
            if (
                request.Path.Equals(
                    AuthenticationServiceCollectionExtension.OidcCallbackPath,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return true;

            var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
            if (!string.IsNullOrEmpty(fetchSite))
            {
                return string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase);
            }

            var origin = request.Headers.Origin.ToString();
            if (string.IsNullOrEmpty(origin))
                return true;

            var normalized = NormalizeOrigin(origin);
            var ownOrigin = NormalizeOrigin($"{request.Scheme}://{request.Host}");
            return string.Equals(normalized, ownOrigin, StringComparison.OrdinalIgnoreCase)
                || _allowedOrigins.Contains(normalized, StringComparer.OrdinalIgnoreCase);
        }

        private static string NormalizeOrigin(string origin) => origin.Trim().TrimEnd('/');

        // Header values are attacker-controlled; strip line breaks to prevent log forging.
        private static string SanitizeForLog(string value)
        {
            var clean = value.Replace("\r", string.Empty).Replace("\n", string.Empty);
            return clean.Length > 256 ? clean[..256] : clean;
        }
    }
}
