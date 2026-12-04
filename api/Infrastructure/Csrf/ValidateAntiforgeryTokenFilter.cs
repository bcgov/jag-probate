using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;

namespace Probate.Api.Infrastructure.Csrf
{
    /// <summary>
    /// Global filter that validates the anti-forgery token on POST/PUT/PATCH/DELETE.
    /// MVC's AutoValidateAntiforgeryTokenAttribute needs view services that
    /// AddControllers() does not register, so this filter calls IAntiforgery directly.
    /// It implements IAntiforgeryPolicy, so an action-level [IgnoreAntiforgeryToken]
    /// (the closer policy) turns it off for that action only.
    /// </summary>
    public sealed class ValidateAntiforgeryTokenFilter
        : IAsyncAuthorizationFilter,
            IAntiforgeryPolicy
    {
        public const string FailureHeaderName = "X-Antiforgery-Failed";

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            if (!context.IsEffectivePolicy<IAntiforgeryPolicy>(this))
                return;

            var method = context.HttpContext.Request.Method;
            if (
                HttpMethods.IsGet(method)
                || HttpMethods.IsHead(method)
                || HttpMethods.IsOptions(method)
                || HttpMethods.IsTrace(method)
            )
                return;

            var antiforgery =
                context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
            try
            {
                await antiforgery.ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException)
            {
                context.Result = CreateFailureResult(context.HttpContext);
            }
        }

        /// <summary>
        /// 400 marked with X-Antiforgery-Failed so the web client can tell it apart
        /// from validation errors and refresh its token once.
        /// </summary>
        public static IActionResult CreateFailureResult(HttpContext httpContext)
        {
            httpContext.Response.Headers[FailureHeaderName] = "true";
            return new ObjectResult(
                new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Invalid or missing anti-forgery token.",
                }
            )
            {
                StatusCode = StatusCodes.Status400BadRequest,
            };
        }
    }
}
