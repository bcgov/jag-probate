using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Probate.Api.Helpers;
using Probate.Api.Infrastructure.Csrf;
using Probate.Api.Infrastructure.Options;

namespace Probate.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly IConfiguration _configuration;
        private readonly IAntiforgery _antiforgery;

        public AuthController(IConfiguration configuration, IAntiforgery antiforgery)
        {
            _configuration = configuration;
            _antiforgery = antiforgery;
        }

        /// <summary>
        /// Initiates the BCeID login flow
        /// </summary>
        /// <param name="returnUrl">Optional URL to redirect to after login</param>
        [HttpGet("login")]
        public IActionResult Login(string returnUrl = "/")
        {
            var safeReturnUrl = SanitizeReturnUrl(returnUrl);

            // Nginx strips the path base (e.g. /probate) before forwarding, so
            // Request.PathBase is empty at the API. Re-attach the base via
            // X-Base-Href so the post-login redirect lands under the correct
            // proxy subpath
            var basePath = XForwardedForHelper.ResolveBaseHref(HttpContext.Request).TrimEnd('/');
            if (
                basePath.Length > 0
                && !safeReturnUrl.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(safeReturnUrl, basePath, StringComparison.OrdinalIgnoreCase)
            )
            {
                safeReturnUrl = basePath + safeReturnUrl;
            }

            if (User.Identity?.IsAuthenticated == true)
                return Redirect(safeReturnUrl);

            var properties = new AuthenticationProperties { RedirectUri = safeReturnUrl };

            return Challenge(properties, OpenIdConnectDefaults.AuthenticationScheme);
        }

        /// <summary>
        /// Issues an anti-forgery request token bound to the signed-in user. The web
        /// client sends it in the X-XSRF-TOKEN header on unsafe requests. The paired
        /// cookie is HttpOnly and SameSite=Strict.
        /// </summary>
        [HttpGet("csrf")]
        [Authorize]
        public IActionResult GetCsrfToken()
        {
            var tokens = _antiforgery.GetAndStoreTokens(HttpContext);
            return Ok(new { RequestToken = tokens.RequestToken });
        }

        /// <summary>
        /// Logs out the current user and clears the session. Returns the Keycloak
        /// logout URL for the client to navigate to.
        /// </summary>
        /// <remarks>
        /// Apart from the CSP report endpoint (which browsers call without a token),
        /// this is the only action exempt from the global anti-forgery filter. A token
        /// is bound to the user, so a token minted during the session cannot validate
        /// once the auth cookie has expired (idle-timeout logout). Signed-in callers
        /// are validated here instead; anonymous callers have no session to forge
        /// against and are still subject to the same-origin middleware.
        /// </remarks>
        [HttpPost("logout")]
        [IgnoreAntiforgeryToken]
        public async Task<IActionResult> Logout()
        {
            if (User.Identity?.IsAuthenticated == true)
            {
                try
                {
                    await _antiforgery.ValidateRequestAsync(HttpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return ValidateAntiforgeryTokenFilter.CreateFailureResult(HttpContext);
                }
            }

            // Retrieve id_token BEFORE signing out (sign-out clears the cookie)
            var idToken = await HttpContext.GetTokenAsync("id_token");

            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

            var logoutUrl =
                $"{_configuration.GetNonEmptyValue("Keycloak:Authority")}/protocol/openid-connect/logout";

            // Use the host from forwarded headers (or fall back to Request.Host
            // which already reflects forwarded headers thanks to UseForwardedHeaders).
            // X-Forwarded-Port is intentionally NOT read because on OpenShift the
            // nginx proxy leaks the internal container port (8080).
            var forwardedHost = HttpContext.Request.Headers.TryGetValue(
                "X-Forwarded-Host",
                out StringValues forwardedHostValue
            )
                ? forwardedHostValue.ToString()
                : Request.Host.ToString();

            var baseUri = XForwardedForHelper.ResolveBaseHref(HttpContext.Request);

            var forwardedProto = HttpContext.Request.Headers["X-Forwarded-Proto"].FirstOrDefault()
                ?? Request.Scheme;

            var applicationUrl =
                $"{XForwardedForHelper.BuildUrlString(forwardedHost, "", baseUri, scheme: forwardedProto)}";
            var clientId = _configuration.GetNonEmptyValue("Keycloak:Client");
            var encodedRedirectUri = Uri.EscapeDataString(applicationUrl);
            var keycloakLogoutUrl =
                $"{logoutUrl}?client_id={clientId}&post_logout_redirect_uri={encodedRedirectUri}";

            if (!string.IsNullOrEmpty(idToken))
            {
                keycloakLogoutUrl += $"&id_token_hint={idToken}";
            }

            return Ok(new { LogoutUrl = keycloakLogoutUrl });
        }

        /// <summary>
        /// Gets the current authenticated user's information
        /// </summary>
        [HttpGet("user")]
        [Authorize]
        public IActionResult GetUserInfo()
        {
            var user = new
            {
                IsAuthenticated = User.Identity?.IsAuthenticated ?? false,
                Name = User.Identity?.Name,
                AuthenticationType = User.Identity?.AuthenticationType,
                Claims = User.Claims.Select(c => new { Type = c.Type, Value = c.Value }),
            };

            return Ok(user);
        }

        /// <summary>
        /// Checks if the user is authenticated
        /// </summary>
        [HttpGet("status")]
        [AllowAnonymous]
        public IActionResult GetAuthStatus()
        {
            var idleTimeout = KeycloakOptions.DefaultIdleTimeout;
            var idleTimeoutSetting = _configuration.GetValue<string>("Keycloak:IdleTimeout");
            if (!string.IsNullOrWhiteSpace(idleTimeoutSetting))
            {
                TimeSpan.TryParse(idleTimeoutSetting, out idleTimeout);
            }

            return Ok(
                new
                {
                    IsAuthenticated = User.Identity?.IsAuthenticated ?? false,
                    Name = User.Identity?.Name,
                    IdleTimeoutSeconds = (int)idleTimeout.TotalSeconds,
                }
            );
        }

        /// <summary>
        /// Validates and sanitizes a return URL to prevent open redirect attacks.
        /// </summary>
        private string SanitizeReturnUrl(string returnUrl)
        {
            if (string.IsNullOrWhiteSpace(returnUrl))
                return "/";

            if (Url.IsLocalUrl(returnUrl))
                return returnUrl;

            return "/";
        }
    }
}
