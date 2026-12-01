namespace Probate.Api.Infrastructure.Options;

public class SubmissionOwnershipOptions
{
    public const string SectionName = "SubmissionOwnership";

    /// <summary>
    /// Deprecated non-production bridge for test data owned only by username.
    /// When true, listing previous activity claims matching username-only submissions.
    /// Individual CRUD operations always use user-ID ownership.
    /// Keep false in production. Remove with <c>SubmissionUsernameOwner</c>.
    /// </summary>
    public bool TransferFromUsername { get; set; }
}
