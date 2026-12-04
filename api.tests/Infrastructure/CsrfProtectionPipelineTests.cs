using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Probate.Api.Controllers;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Csrf;
using Probate.Api.Infrastructure.Options;

namespace Probate.Api.Tests.Infrastructure;

/// <summary>
/// Runs the real CSRF filters, middleware, AuthController, and CspReportController in
/// an in-memory pipeline so the global filter and its exemptions are tested together.
/// </summary>
public class CsrfProtectionPipelineTests : IAsyncLifetime
{
    private const string AllowedOrigin = "https://allowed.example";
    private const string ProbePath = "api/csrf-probe";
    private const string CspReportPath = "api/csp-report";

    private IHost _host = default!;
    private HttpClient _client = default!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureAppConfiguration(config =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["Keycloak:Authority"] = "https://kc.example/realms/test",
                            ["Keycloak:Client"] = "probate",
                            ["Cors:AllowedOrigins"] = AllowedOrigin,
                        }
                    )
                );
                web.ConfigureServices(services =>
                {
                    services.AddOptions<CorsOptions>().BindConfiguration(CorsOptions.SectionName);
                    services
                        .AddAuthentication(TestAuthHandler.Scheme)
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                            TestAuthHandler.Scheme,
                            null
                        )
                        .AddCookie();
                    services.AddAuthorization();
                    services.AddSingleton<
                        IAuthorizationMiddlewareResultHandler,
                        SubmissionApiAuthorizationMiddlewareResultHandler
                    >();
                    services.AddProbateCsrfProtection();
                    services
                        .AddControllers(options => options.AddProbateCsrfFilters())
                        .ConfigureApplicationPartManager(manager =>
                        {
                            manager.ApplicationParts.Clear();
                            foreach (
                                var provider in manager
                                    .FeatureProviders.OfType<ControllerFeatureProvider>()
                                    .ToList()
                            )
                                manager.FeatureProviders.Remove(provider);
                            manager.FeatureProviders.Add(new OnlyCsrfTestControllers());
                            manager.ApplicationParts.Add(
                                new AssemblyPart(typeof(AuthController).Assembly)
                            );
                            manager.ApplicationParts.Add(
                                new AssemblyPart(typeof(CsrfProtectionPipelineTests).Assembly)
                            );
                        });
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseProbateSameOriginCheck();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                });
            })
            .StartAsync();

        _client = _host.GetTestClient();
        // Antiforgery cookie uses SecurePolicy=Always, so requests must be HTTPS.
        _client.BaseAddress = new Uri("https://localhost/");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task UnsafeRequest_WithoutToken_IsRejectedByGlobalFilter()
    {
        var response = await SendAsync(HttpMethod.Post, ProbePath, authenticated: true);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.Contains(ValidateAntiforgeryTokenFilter.FailureHeaderName));
    }

    [Fact]
    public async Task UnsafeRequest_WithValidToken_Succeeds()
    {
        var token = await GetTokenAsync();

        var response = await SendAsync(HttpMethod.Post, ProbePath, authenticated: true, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task UnsafeRequest_WithTokenFromAnotherUser_IsRejected()
    {
        var token = await GetTokenAsync(user: "attacker");

        var response = await SendAsync(HttpMethod.Post, ProbePath, authenticated: true, token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("same-site")]
    [InlineData("cross-site")]
    public async Task UnsafeRequest_FromAnotherSite_IsBlockedEvenWithToken(string fetchSite)
    {
        var token = await GetTokenAsync();

        var response = await SendAsync(
            HttpMethod.Post,
            ProbePath,
            authenticated: true,
            token,
            fetchSite: fetchSite
        );

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("https://other.gov.bc.ca", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    [InlineData(AllowedOrigin, HttpStatusCode.OK)]
    [InlineData("https://localhost", HttpStatusCode.OK)]
    public async Task UnsafeRequest_WithoutFetchMetadata_ChecksOrigin(
        string origin,
        HttpStatusCode expected
    )
    {
        var token = await GetTokenAsync();

        var response = await SendAsync(
            HttpMethod.Post,
            ProbePath,
            authenticated: true,
            token,
            fetchSite: null,
            origin: origin
        );

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task OidcCallback_CrossSitePost_IsNotBlockedByOriginCheck()
    {
        var response = await SendAsync(
            HttpMethod.Post,
            AuthenticationServiceCollectionExtension.OidcCallbackPath.TrimStart('/'),
            authenticated: false,
            fetchSite: "cross-site"
        );

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CsrfToken_WhenAnonymous_Returns401()
    {
        var response = await SendAsync(HttpMethod.Get, "api/auth/csrf", authenticated: false);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Logout_ViaGet_IsNotAllowed()
    {
        var response = await SendAsync(HttpMethod.Get, "api/auth/logout", authenticated: true);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Logout_WhenAuthenticatedWithoutToken_IsRejected()
    {
        var response = await SendAsync(HttpMethod.Post, "api/auth/logout", authenticated: true);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.Contains(ValidateAntiforgeryTokenFilter.FailureHeaderName));
    }

    [Fact]
    public async Task Logout_WhenAuthenticatedWithToken_ReturnsLogoutUrl()
    {
        var token = await GetTokenAsync();

        var response = await SendAsync(
            HttpMethod.Post,
            "api/auth/logout",
            authenticated: true,
            token
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<LogoutResponse>();
        Assert.StartsWith(
            "https://kc.example/realms/test/protocol/openid-connect/logout?client_id=probate",
            body!.LogoutUrl
        );
    }

    [Fact]
    public async Task Logout_WhenAnonymous_IsExemptFromToken()
    {
        var response = await SendAsync(HttpMethod.Post, "api/auth/logout", authenticated: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Logout_WhenAnonymousFromAnotherSite_IsStillBlocked()
    {
        var response = await SendAsync(
            HttpMethod.Post,
            "api/auth/logout",
            authenticated: false,
            fetchSite: "same-site"
        );

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CspReport_SameOriginWithoutToken_IsAccepted()
    {
        var response = await SendAsync(
            HttpMethod.Post,
            CspReportPath,
            authenticated: true,
            content: CspReportContent()
        );

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task CspReport_FromAnotherSite_IsBlocked()
    {
        var response = await SendAsync(
            HttpMethod.Post,
            CspReportPath,
            authenticated: true,
            fetchSite: "cross-site",
            content: CspReportContent()
        );

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CspReport_WhenAnonymous_Returns401()
    {
        var response = await SendAsync(
            HttpMethod.Post,
            CspReportPath,
            authenticated: false,
            content: CspReportContent()
        );

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void OnlyLogoutAndCspReport_AreExemptFromAntiforgery()
    {
        var controllers = typeof(AuthController)
            .Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        Assert.DoesNotContain(controllers, t =>
            t.IsDefined(typeof(IgnoreAntiforgeryTokenAttribute), inherit: true)
        );

        var exempt = controllers
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            .Where(m => m.IsDefined(typeof(IgnoreAntiforgeryTokenAttribute), inherit: true))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .Order();

        Assert.Equal(new[] { "AuthController.Logout", "CspReportController.Post" }, exempt);
    }

    // Browsers post reports as application/csp-report, which MVC has no formatter for.
    private static StringContent CspReportContent() =>
        new(
            """{"csp-report": {"effective-directive": "img-src", "blocked-uri": "data"}}""",
            Encoding.UTF8,
            "application/csp-report"
        );

    private async Task<CsrfToken> GetTokenAsync(string user = TestAuthHandler.DefaultUser)
    {
        var response = await SendAsync(
            HttpMethod.Get,
            "api/auth/csrf",
            authenticated: true,
            user: user
        );
        response.EnsureSuccessStatusCode();

        var cookie = response
            .Headers.GetValues("Set-Cookie")
            .Single(c => c.StartsWith(CsrfProtectionExtensions.CookieName + "="));
        var body = await response.Content.ReadFromJsonAsync<CsrfTokenResponse>();

        return new CsrfToken(cookie.Split(';')[0], body!.RequestToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        bool authenticated,
        CsrfToken? token = null,
        string? fetchSite = "same-origin",
        string? origin = null,
        string user = TestAuthHandler.DefaultUser,
        HttpContent? content = null
    )
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (authenticated)
            request.Headers.Add(TestAuthHandler.UserHeader, user);
        if (fetchSite != null)
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        if (origin != null)
            request.Headers.Add("Origin", origin);
        if (token != null)
        {
            request.Headers.Add("Cookie", token.Cookie);
            request.Headers.Add(
                CsrfProtectionExtensions.RequestTokenHeaderName,
                token.RequestToken
            );
        }

        return await _client.SendAsync(request);
    }

    private sealed record CsrfToken(string Cookie, string RequestToken);

    private sealed record CsrfTokenResponse(string RequestToken);

    private sealed record LogoutResponse(string LogoutUrl);

    private sealed class OnlyCsrfTestControllers : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) =>
            base.IsController(typeInfo)
            && (
                typeInfo.AsType() == typeof(AuthController)
                || typeInfo.AsType() == typeof(CspReportController)
                || typeInfo.AsType() == typeof(CsrfProbeController)
            );
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Scheme = "Test";
        public const string UserHeader = "X-Test-User";
        public const string DefaultUser = "victim";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers[UserHeader].ToString();
            if (string.IsNullOrEmpty(user))
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity(
                new[] { new Claim("sub", user), new Claim(ClaimTypes.Name, user) },
                Scheme
            );
            return Task.FromResult(
                AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme)
                )
            );
        }
    }
}

[ApiController]
[Route("api/csrf-probe")]
[Authorize]
public class CsrfProbeController : ControllerBase
{
    [HttpPost]
    public IActionResult Post() => Ok();
}
