using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Probate.Api.Infrastructure.Csrf
{
    /// <summary>
    /// Registers CSRF defences. SameSite=Lax on the auth cookie does not stop
    /// requests from sibling *.gov.bc.ca sites (gov.bc.ca is not on the public
    /// suffix list), so unsafe requests also need an anti-forgery token and a
    /// same-origin Fetch Metadata / Origin check.
    /// </summary>
    public static class CsrfProtectionExtensions
    {
        public const string RequestTokenHeaderName = "X-XSRF-TOKEN";
        public const string CookieName = "Probate.Antiforgery";

        /// <param name="isDevelopment">
        /// Local dev runs over HTTP (Vite proxy), where a Secure-always cookie makes
        /// antiforgery throw; Development uses SameAsRequest, all other envs Always.
        /// </param>
        public static IServiceCollection AddProbateCsrfProtection(
            this IServiceCollection services,
            bool isDevelopment = false
        )
        {
            services.AddAntiforgery(options =>
            {
                options.HeaderName = RequestTokenHeaderName;
                options.Cookie.Name = CookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = isDevelopment
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
            });

            return services;
        }

        /// <summary>
        /// Validates the anti-forgery token on every POST/PUT/PATCH/DELETE action.
        /// Actions opt out only with an explicit [IgnoreAntiforgeryToken].
        /// </summary>
        public static MvcOptions AddProbateCsrfFilters(this MvcOptions options)
        {
            options.Filters.Add(new ValidateAntiforgeryTokenFilter());
            return options;
        }

        public static IApplicationBuilder UseProbateSameOriginCheck(this IApplicationBuilder app) =>
            app.UseMiddleware<SameOriginRequestMiddleware>();
    }
}
