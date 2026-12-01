using System;
using System.Security.Claims;

namespace Probate.Api.Infrastructure.Authentication;

/// <summary>
/// The caller's Keycloak user ID (owner key) and deprecated username.
/// <see cref="LegacyUsername"/> is used only by <c>SubmissionUsernameOwner</c>.
/// </summary>
public sealed record SubmissionOwner
{
    public string UserId { get; }

    /// <summary>
    /// DEPRECATED: used only to claim test data when listing previous activity.
    /// Never overrides a row's existing user ID.
    /// Remove with <c>SubmissionUsernameOwner</c>.
    /// </summary>
    public string? LegacyUsername { get; }

    /// <summary>
    /// Requires a user ID; preserves exact claim values without case folding or trimming.
    /// </summary>
    public SubmissionOwner(string ownerUserId, string? legacyUsername = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        UserId = ownerUserId;
        LegacyUsername = string.IsNullOrWhiteSpace(legacyUsername) ? null : legacyUsername;
    }

    /// <summary>
    /// Reads sub, falling back to ASP.NET's mapped NameIdentifier claim.
    /// A username alone never identifies an owner.
    /// </summary>
    public static SubmissionOwner? FromPrincipal(ClaimsPrincipal principal)
    {
        var ownerUserId = principal.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(ownerUserId))
            ownerUserId = principal.FindFirstValue(ClaimTypes.NameIdentifier);

        return string.IsNullOrWhiteSpace(ownerUserId)
            ? null
            : new SubmissionOwner(ownerUserId, principal.FindFirstValue("preferred_username"));
    }
}
