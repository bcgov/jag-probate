using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Moq;
using Newtonsoft.Json.Linq;
using Probate.Api.Controllers;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Csrf;
using Probate.Api.Infrastructure.Options;
using Probate.Api.Services;
using Probate.Db.Models;

namespace Probate.Api.Tests.Integration;

public class SubmissionOwnershipIntegrationTests : IDisposable
{
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly DbContextOptions<ProbateDbContext> _dbOptions;
    private readonly Guid _aliceId = Guid.NewGuid();
    private readonly Guid _legacyId = Guid.NewGuid();
    private readonly Guid _bobId = Guid.NewGuid();
    private readonly Guid _deletedId = Guid.NewGuid();
    private bool _transferFromUsername = true;
    private IHost? _host;
    private HttpClient? _client;

    public SubmissionOwnershipIntegrationTests()
    {
        _dbOptions = new DbContextOptionsBuilder<ProbateDbContext>()
            .UseInMemoryDatabase(_databaseName)
            .Options;
        using var db = new ProbateDbContext(_dbOptions);
        // Bob's row carries Alice's username to prove the username never overrides a user ID.
        foreach (
            var (id, userId, username, data, deleted) in new[]
            {
                (_aliceId, "alice-id", (string?)null, "alice-private", false),
                (_legacyId, null, "alice", "alice-legacy-private", false),
                (_bobId, "bob-id", "alice", "bob-private", false),
                (_deletedId, "alice-id", null, "alice-deleted", true),
            }
        )
        {
            var submission = new Submission
            {
                PublicId = id,
                CreatedByUserId = userId,
                CreatedBy = username,
                ApplicantName = data,
                Status = SubmissionStatus.Draft,
                SubmissionData = "{}",
                DeletedAt = deleted ? DateTime.UtcNow : null,
            };
            submission.StepDataEntries.Add(
                new StepData
                {
                    FormId = "step1",
                    FormVersion = "1",
                    Data = $"{{\"privateValue\":\"{data}\"}}",
                }
            );
            db.Submissions.Add(submission);
        }
        db.SaveChanges();
    }

    public static TheoryData<string, string> Endpoints =>
        new()
        {
            { "GET", "" },
            { "POST", "/submit" },
            { "DELETE", "" },
            { "PUT", "/steps/step1" },
            { "GET", "/steps/step1" },
            { "GET", "/steps" },
            { "GET", "/steps/compiled" },
        };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task ForeignMissingOrDeleted_Return404WithoutChanges(string method, string suffix)
    {
        string? notFoundBody = null;
        foreach (var id in new[] { _bobId, Guid.NewGuid(), _deletedId })
        {
            using var response = await SendAsync(method, id, suffix);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            notFoundBody ??= body;
            Assert.Equal(notFoundBody, body);
        }

        var bob = await LoadAsync(_bobId);
        Assert.Equal("bob-id", bob.CreatedByUserId);
        Assert.Null(bob.DeletedAt);
        Assert.Equal(SubmissionStatus.Draft, bob.Status);
        Assert.Contains("bob-private", Assert.Single(bob.StepDataEntries).Data);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task DuplicatePublicId_UsesOnlyUserIdOwnedRow(string method, string suffix)
    {
        var publicId = Guid.NewGuid();
        await using (var db = new ProbateDbContext(_dbOptions))
        {
            foreach (var userId in new[] { "bob-id", "alice-id" })
            {
                var submission = new Submission
                {
                    PublicId = publicId,
                    CreatedByUserId = userId,
                    CreatedBy = "alice",
                    ApplicantName = userId,
                    Status = SubmissionStatus.Draft,
                    SubmissionData = "{}",
                };
                submission.StepDataEntries.Add(
                    new StepData { FormId = "step1", Data = $"{{\"privateValue\":\"{userId}\"}}" }
                );
                db.Submissions.Add(submission);
                await db.SaveChangesAsync();
            }
        }

        using var response = await SendAsync(method, publicId, suffix);

        Assert.Equal(ExpectedSuccess(method), response.StatusCode);
        if (method == "GET")
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("alice-id", body);
            Assert.DoesNotContain("bob-id", body);
        }

        await using var verify = new ProbateDbContext(_dbOptions);
        var rows = await verify
            .Submissions.Include(s => s.StepDataEntries)
            .Where(s => s.PublicId == publicId)
            .ToListAsync();
        var bob = rows.Single(s => s.CreatedByUserId == "bob-id");
        Assert.Null(bob.DeletedAt);
        Assert.Equal(SubmissionStatus.Draft, bob.Status);
        Assert.Equal("{}", bob.SubmissionData);
        Assert.Contains("bob-id", Assert.Single(bob.StepDataEntries).Data);
        var alice = rows.Single(s => s.CreatedByUserId == "alice-id");
        if (method == "DELETE")
            Assert.NotNull(alice.DeletedAt);
        if (method == "PUT")
            Assert.Contains("updated", Assert.Single(alice.StepDataEntries).Data);
        if (method == "POST")
        {
            Assert.Equal(SubmissionStatus.ReadyToPrint, alice.Status);
            Assert.Contains("alice-id", alice.SubmissionData);
        }
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task MissingUserId_Returns401(string method, string suffix)
    {
        SetIdentity(subject: null, username: "alice");
        using var response = await SendAsync(method, _legacyId, suffix);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task UserIdOwner_IsAllowed(string method, string suffix)
    {
        using var response = await SendAsync(method, _aliceId, suffix);
        Assert.Equal(ExpectedSuccess(method), response.StatusCode);
        if (method == "GET" && suffix.StartsWith("/steps"))
            Assert.Contains("alice-private", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task LegacyRow_BeforeListing_Returns404WithoutClaiming(
        string method,
        string suffix
    )
    {
        using var response = await SendAsync(method, _legacyId, suffix);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null((await LoadAsync(_legacyId)).CreatedByUserId);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task LegacyRow_AfterListing_UsesUserIdOnly(string method, string suffix)
    {
        using var listResponse = await Client.GetAsync("/api/submissions");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.Equal("alice-id", (await LoadAsync(_legacyId)).CreatedByUserId);
        SetIdentity("alice-id", "renamed-alice");
        using var response = await SendAsync(method, _legacyId, suffix);
        Assert.Equal(ExpectedSuccess(method), response.StatusCode);

        var stored = await LoadAsync(_legacyId);
        Assert.Equal("alice-id", stored.CreatedByUserId);
        Assert.Equal("alice", stored.CreatedBy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_ReturnsUserIdRows_AndLegacyRowsOnlyWhenFlagOn(bool transfer)
    {
        _transferFromUsername = transfer;
        using var response = await Client.GetAsync("/api/submissions?username=bob");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = JArray
            .Parse(await response.Content.ReadAsStringAsync())
            .Select(i => i["publicId"]!.ToObject<Guid>())
            .Order();
        Assert.Equal((transfer ? new[] { _aliceId, _legacyId } : new[] { _aliceId }).Order(), ids);
        Assert.Equal(transfer ? "alice-id" : null, (await LoadAsync(_legacyId)).CreatedByUserId);
        Assert.Equal("bob-id", (await LoadAsync(_bobId)).CreatedByUserId);
        using var legacyResponse = await SendAsync("GET", _legacyId, "");
        Assert.Equal(
            transfer ? HttpStatusCode.OK : HttpStatusCode.NotFound,
            legacyResponse.StatusCode
        );
    }

    [Theory]
    [InlineData("sub")]
    [InlineData("mapped")]
    public async Task Draft_StoresUserIdOnly(string claim)
    {
        SetIdentity(claim == "sub" ? "subject-id" : null, "alice");
        Client.DefaultRequestHeaders.Add("Test-NameIdentifier", "mapped-id");
        using var response = await Client.PostAsJsonAsync(
            "/api/submissions/draft",
            new { createdBy = "bob", createdByUserId = "injected-id" }
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Null(json["createdByUserId"]);
        Assert.Null(json.Value<string>("createdBy"));

        var row = await LoadAsync(json["publicId"]!.ToObject<Guid>());
        Assert.Equal(claim == "sub" ? "subject-id" : "mapped-id", row.CreatedByUserId);
        Assert.Null(row.CreatedBy);
    }

    [Fact]
    public async Task AnonymousSubmissionApiRequestReturns401InsteadOfAuthenticationRedirect()
    {
        Client.DefaultRequestHeaders.Remove("Test-User");
        using var response = await Client.GetAsync("/api/submissions");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task ExplicitLoginStillUsesConfiguredOpenIdConnectChallenge()
    {
        Client.DefaultRequestHeaders.Remove("Test-User");
        using var response = await Client.GetAsync("/api/auth/login");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(
            "https://keycloak.example/authorize",
            response.Headers.Location?.ToString()
        );
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("other-id", HttpStatusCode.NotFound)]
    [InlineData("alice-id", HttpStatusCode.BadRequest)]
    public async Task InvalidBody_DoesNotBypassIdentityOrOwnershipChecks(
        string? subject,
        HttpStatusCode expected
    )
    {
        SetIdentity(subject, "other-name");
        using var response = await Client.PutAsJsonAsync(
            $"/api/submissions/{_aliceId}/steps/step1",
            new { }
        );
        Assert.Equal(expected, response.StatusCode);
    }

    private static HttpStatusCode ExpectedSuccess(string method) =>
        method == "DELETE" ? HttpStatusCode.NoContent : HttpStatusCode.OK;

    private async Task<Submission> LoadAsync(Guid publicId)
    {
        using var db = new ProbateDbContext(_dbOptions);
        return await db
            .Submissions.Include(s => s.StepDataEntries)
            .SingleAsync(s => s.PublicId == publicId);
    }

    private HttpClient Client => _client ??= StartClient();

    private HttpClient StartClient()
    {
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(env => env.EnvironmentName).Returns(Environments.Development);
        _host = new HostBuilder()
            .ConfigureWebHost(web =>
                web.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddDbContext<ProbateDbContext>(options =>
                            options.UseInMemoryDatabase(_databaseName)
                        );
                        services.Configure<SubmissionOwnershipOptions>(options =>
                            options.TransferFromUsername = _transferFromUsername
                        );
                        services.AddScoped<ISubmissionService, SubmissionService>();
                        services.AddScoped<ISubmissionUsernameOwner, SubmissionUsernameOwner>();
                        services.AddScoped<IStepDataService, StepDataService>();
                        services.Configure<KeycloakOptions>(options =>
                        {
                            options.Authority = "https://keycloak.example";
                            options.Client = "probate";
                            options.Secret = "test-secret";
                        });
                        services.AddProbateAuthentication(
                            environment.Object,
                            new ConfigurationBuilder().Build()
                        );
                        services.PostConfigure<OpenIdConnectOptions>(
                            OpenIdConnectDefaults.AuthenticationScheme,
                            options =>
                            {
                                var oidcConfiguration = new OpenIdConnectConfiguration
                                {
                                    AuthorizationEndpoint = "https://keycloak.example/authorize",
                                };
                                options.Configuration = oidcConfiguration;
                                options.ConfigurationManager =
                                    new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                        oidcConfiguration
                                    );
                            }
                        );
                        services
                            .AddAuthentication(options =>
                            {
                                options.DefaultAuthenticateScheme = "Test";
                            })
                            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                                "Test",
                                _ => { }
                            );
                        services.AddAuthorization();
                        // AuthController needs IAntiforgery; CSRF filters are covered by CsrfProtectionPipelineTests.
                        services.AddProbateCsrfProtection();
                        services
                            .AddControllers()
                            .AddApplicationPart(typeof(SubmissionsController).Assembly)
                            .AddNewtonsoftJson();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseAuthentication();
                        app.UseAuthorization();
                        app.UseEndpoints(endpoints => endpoints.MapControllers());
                    })
            )
            .Build();
        _host.Start();
        var client = _host.GetTestClient();
        client.DefaultRequestHeaders.Add("Test-User", "alice");
        return client;
    }

    private void SetIdentity(string? subject, string username)
    {
        Client.DefaultRequestHeaders.Remove("Test-User");
        Client.DefaultRequestHeaders.Remove("Test-Subject");
        Client.DefaultRequestHeaders.Add("Test-User", username);
        Client.DefaultRequestHeaders.Add("Test-Subject", subject ?? "missing-sub");
    }

    private async Task<HttpResponseMessage> SendAsync(string method, Guid id, string suffix)
    {
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            $"/api/submissions/{id}{suffix}"
        );
        if (method == "PUT")
            request.Content = JsonContent.Create(
                new
                {
                    formId = "step1",
                    data = "{\"privateValue\":\"updated\"}",
                    formVersion = "1",
                }
            );
        return await Client.SendAsync(request);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _host?.Dispose();
    }

    // Test-User sets preferred_username; sub defaults to "<username>-id" unless Test-Subject is set.
    private sealed class TestAuthenticationHandler
        : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder
        )
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Test-User", out var username))
                return Task.FromResult(AuthenticateResult.NoResult());

            var claims = new List<Claim> { new("preferred_username", username.ToString()) };
            if (Request.Headers.TryGetValue("Test-Subject", out var subject))
            {
                if (subject != "missing-sub")
                    claims.Add(new Claim("sub", subject.ToString()));
            }
            else
                claims.Add(new Claim("sub", username + "-id"));

            if (Request.Headers.TryGetValue("Test-NameIdentifier", out var mapped))
                claims.Add(new Claim(ClaimTypes.NameIdentifier, mapped.ToString()));
            return Task.FromResult(
                AuthenticateResult.Success(
                    new AuthenticationTicket(
                        new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)),
                        Scheme.Name
                    )
                )
            );
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Redirect("https://keycloak.example/authorize");
            return Task.CompletedTask;
        }
    }
}
