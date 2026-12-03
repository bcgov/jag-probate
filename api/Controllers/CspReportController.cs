using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Probate.Api.Controllers;

/// <summary>
/// Receives the Content-Security-Policy violation reports that browsers send to the
/// policy's report-uri and writes them to the application log, so violations can be
/// reviewed in one place instead of in each user's browser console.
/// </summary>
[Route("api/csp-report")]
[ApiController]
public class CspReportController : ControllerBase
{
    public const int MaxBodyBytes = 16 * 1024;
    private const int MaxFieldLength = 256;

    private readonly ILogger<CspReportController> _logger;

    public CspReportController(ILogger<CspReportController> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Logs one violation report. Browsers send the report themselves and cannot attach
    /// the anti-forgery header, so the token check is skipped; the same-origin check
    /// still applies. Reports from anonymous sessions are dropped so that only signed-in
    /// users can write to the log.
    /// </summary>
    [HttpPost]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Post(CancellationToken cancellationToken)
    {
        // Not [Authorize]: that would answer an anonymous report with an OIDC challenge.
        if (User.Identity?.IsAuthenticated != true)
            return Unauthorized();

        var body = await ReadBodyAsync(cancellationToken);
        if (body == null)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        JObject? report;
        try
        {
            report = JObject.Parse(body)["csp-report"] as JObject;
        }
        catch (JsonException)
        {
            report = null;
        }

        if (report == null)
            return BadRequest();

        _logger.LogWarning(
            "CSP violation ({Disposition}): {Directive} blocked {BlockedUri} on {DocumentUri} (source: {SourceFile}, line: {LineNumber})",
            Field(report, "disposition"),
            Field(report, "effective-directive", "violated-directive"),
            Field(report, "blocked-uri"),
            Field(report, "document-uri"),
            Field(report, "source-file"),
            Field(report, "line-number")
        );

        return NoContent();
    }

    /// <summary>
    /// Reads the request body, or returns null when it is larger than MaxBodyBytes.
    /// </summary>
    private async Task<string?> ReadBodyAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var total = 0;
        try
        {
            int read;
            while (
                total < buffer.Length
                && (read = await Request.Body.ReadAsync(buffer.AsMemory(total), cancellationToken))
                    > 0
            )
                total += read;
        }
        catch (BadHttpRequestException ex)
            when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // Kestrel enforces [RequestSizeLimit] by throwing from the read, which would
            // otherwise reach GlobalExceptionHandler as a 500 and an error log entry.
            return null;
        }

        return total > MaxBodyBytes ? null : Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>
    /// Returns the first of the named report fields that has a value, made safe to log.
    /// Report content is controlled by the caller: query strings and fragments are
    /// dropped because they can carry identifiers, line breaks and other control or
    /// invisible formatting characters are removed to prevent log forging, and the
    /// value is truncated. Values are only ever passed to the logger as arguments,
    /// never as part of the message template.
    /// </summary>
    private static string Field(JObject report, params string[] names)
    {
        var value = names
            .Select(name => report[name])
            .OfType<JValue>()
            .Select(token => token.ToString(CultureInfo.InvariantCulture))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (value == null)
            return "-";

        var end = value.IndexOfAny(['?', '#']);
        if (end >= 0)
            value = value[..end];

        var clean = new string(value.Where(c => !IsUnsafeToLog(c)).ToArray());
        return clean.Length > MaxFieldLength ? clean[..MaxFieldLength] : clean;
    }

    // Control characters, Unicode line and paragraph separators, and format characters
    // (bidirectional overrides, zero-width characters) can forge or disguise a log entry.
    private static bool IsUnsafeToLog(char c) =>
        char.GetUnicodeCategory(c)
            is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator;
}
