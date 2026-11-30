namespace Probate.Api.Infrastructure.Options;

public class SubmissionOwnershipOptions
{
    public const string SectionName = "SubmissionOwnership";

    /// <summary>
    /// Deprecated non-production bridge for test data owned only by username.
    /// When true, submissions not found by user ID fall back to the legacy username.
    /// Keep false in production. Remove with <c>SubmissionUsernameOwner</c>.
    /// </summary>
    public bool TransferFromUsername { get; set; }
}
