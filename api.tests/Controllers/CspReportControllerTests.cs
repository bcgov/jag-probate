using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Probate.Api.Controllers;
using Xunit;

namespace Probate.Api.Tests.Controllers;

public class CspReportControllerTests
{
    private const char LineSeparator = (char)0x2028;
    private const char RightToLeftOverride = (char)0x202E;
    private const char ZeroWidthSpace = (char)0x200B;

    private readonly CapturingLogger _logger = new();
    private readonly CspReportController _controller;

    public CspReportControllerTests()
    {
        _controller = new CspReportController(_logger);
    }

    [Fact]
    public async Task Post_WithValidReport_LogsViolationAndReturnsNoContent()
    {
        var result = await PostAsync(
            """
            {
              "csp-report": {
                "document-uri": "https://test.justice.gov.bc.ca/probate/wizard/12",
                "effective-directive": "script-src-elem",
                "violated-directive": "script-src",
                "blocked-uri": "https://cdn.example.com/lib.js",
                "source-file": "https://chefs.example.com/app/embed/viewer.js",
                "line-number": 42,
                "disposition": "report"
              }
            }
            """
        );

        Assert.IsType<NoContentResult>(result);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(
            "CSP violation (report): script-src-elem blocked https://cdn.example.com/lib.js"
                + " on https://test.justice.gov.bc.ca/probate/wizard/12"
                + " (source: https://chefs.example.com/app/embed/viewer.js, line: 42)",
            entry.Message
        );
    }

    [Fact]
    public async Task Post_WithoutEffectiveDirective_FallsBackToViolatedDirective()
    {
        var result = await PostAsync(
            """{"csp-report": {"violated-directive": "img-src", "blocked-uri": "data"}}"""
        );

        Assert.IsType<NoContentResult>(result);
        Assert.Contains(
            "CSP violation (-): img-src blocked data on -",
            Assert.Single(_logger.Entries).Message
        );
    }

    [Fact]
    public async Task Post_RemovesQueryStringsAndLineBreaksFromLoggedValues()
    {
        var result = await PostAsync(
            $$"""
            {
              "csp-report": {
                "document-uri": "https://host/probate/callback?code=secret#state",
                "effective-directive": "connect-src\r\nforged log line",
                "blocked-uri": "https://evil.example/{{LineSeparator}}x?token=abc"
              }
            }
            """
        );

        Assert.IsType<NoContentResult>(result);
        var message = Assert.Single(_logger.Entries).Message;
        Assert.Contains("connect-srcforged log line blocked https://evil.example/x on ", message);
        Assert.Contains(" on https://host/probate/callback (", message);
        Assert.DoesNotContain("secret", message);
        Assert.DoesNotContain("token", message);
        Assert.DoesNotContain('\n', message);
        Assert.DoesNotContain(LineSeparator, message);
    }

    [Fact]
    public async Task Post_RemovesInvisibleFormatCharactersFromLoggedValues()
    {
        var blockedUri = $"https://evil.example/{RightToLeftOverride}gpj.exe{ZeroWidthSpace}";

        var result = await PostAsync(ReportBlocking(blockedUri));

        Assert.IsType<NoContentResult>(result);
        Assert.Contains(
            "blocked https://evil.example/gpj.exe on ",
            Assert.Single(_logger.Entries).Message
        );
    }

    [Theory]
    [InlineData("{0} {Evil} {{x}}")]
    [InlineData("'; DROP TABLE users; --")]
    [InlineData("<script>alert(1)</script>")]
    public async Task Post_LogsInjectionAttemptsAsPlainText(string blockedUri)
    {
        var result = await PostAsync(ReportBlocking(blockedUri));

        Assert.IsType<NoContentResult>(result);
        Assert.Contains($"blocked {blockedUri} on ", Assert.Single(_logger.Entries).Message);
    }

    [Fact]
    public async Task Post_WithDeeplyNestedBody_ReturnsBadRequestWithoutLogging()
    {
        var result = await PostAsync(new string('[', 8000));

        Assert.IsType<BadRequestResult>(result);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Post_TruncatesLongValues()
    {
        var blockedUri = "https://example.com/" + new string('a', 1000);

        var result = await PostAsync(ReportBlocking(blockedUri));

        Assert.IsType<NoContentResult>(result);
        var message = Assert.Single(_logger.Entries).Message;
        Assert.Contains(blockedUri[..256] + " on ", message);
        Assert.DoesNotContain(blockedUri[..257], message);
    }

    [Fact]
    public async Task Post_IgnoresFieldsThatAreNotSimpleValues()
    {
        var result = await PostAsync(
            """{"csp-report": {"blocked-uri": {"nested": "value"}, "document-uri": ["a"]}}"""
        );

        Assert.IsType<NoContentResult>(result);
        Assert.Contains("blocked - on - (", Assert.Single(_logger.Entries).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"csp-report": "text"}""")]
    public async Task Post_WithUnusableBody_ReturnsBadRequestWithoutLogging(string body)
    {
        var result = await PostAsync(body);

        Assert.IsType<BadRequestResult>(result);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Post_WithOversizedBody_ReturnsPayloadTooLargeWithoutLogging()
    {
        var padding = new string('a', CspReportController.MaxBodyBytes);

        var result = await PostAsync(ReportBlocking(padding));

        var status = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Post_WhenServerRejectsBodyAsTooLarge_ReturnsPayloadTooLargeWithoutLogging()
    {
        // Kestrel enforces [RequestSizeLimit] by throwing from the body read
        var result = await PostAsync(
            new ThrowingStream(
                new BadHttpRequestException(
                    "Request body too large.",
                    StatusCodes.Status413PayloadTooLarge
                )
            )
        );

        var status = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Post_WhenReadFailsForAnotherReason_DoesNotHideTheException()
    {
        var failure = new BadHttpRequestException(
            "Malformed request.",
            StatusCodes.Status400BadRequest
        );

        var thrown = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            PostAsync(new ThrowingStream(failure))
        );

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Post_WhenAnonymous_ReturnsUnauthorizedWithoutLogging()
    {
        var result = await PostAsync(
            """{"csp-report": {"blocked-uri": "inline"}}""",
            authenticated: false
        );

        Assert.IsType<UnauthorizedResult>(result);
        Assert.Empty(_logger.Entries);
    }

    private static string ReportBlocking(string blockedUri) =>
        $$"""
            {"csp-report": {"blocked-uri": "{{blockedUri}}"} }
            """;

    private Task<IActionResult> PostAsync(string body, bool authenticated = true) =>
        PostAsync(new MemoryStream(Encoding.UTF8.GetBytes(body)), authenticated);

    private Task<IActionResult> PostAsync(Stream body, bool authenticated = true)
    {
        var identity = authenticated
            ? new ClaimsIdentity(new[] { new Claim("sub", "jdoe-id") }, "TestAuth")
            : new ClaimsIdentity();
        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        httpContext.Request.Body = body;
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return _controller.Post(CancellationToken.None);
    }

    private sealed class ThrowingStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => throw exception;

        public override int Read(byte[] buffer, int offset, int count) => throw exception;

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class CapturingLogger : ILogger<CspReportController>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
