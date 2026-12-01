using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Options;
using Probate.Db.Models;

namespace Probate.Api.Services;

/// <summary>
/// DEPRECATED: migrates username-owned test data only when listing previous activity.
/// Remove this service and use the user-ID query directly once test data is migrated.
/// </summary>
public interface ISubmissionUsernameOwner
{
    /// <summary>
    /// Lists live user-ID-owned submissions. When TransferFromUsername is enabled,
    /// includes and claims exact username matches with no user ID before returning them.
    /// </summary>
    Task<IReadOnlyList<Submission>> ListAndClaimAsync(
        SubmissionOwner owner,
        CancellationToken cancellationToken = default
    );
}

public sealed class SubmissionUsernameOwner : ISubmissionUsernameOwner
{
    private readonly ProbateDbContext _db;
    private readonly bool _enabled;

    public SubmissionUsernameOwner(
        ProbateDbContext db,
        IOptions<SubmissionOwnershipOptions> options
    )
    {
        _db = db;
        _enabled = options.Value.TransferFromUsername;
    }

    public async Task<IReadOnlyList<Submission>> ListAndClaimAsync(
        SubmissionOwner owner,
        CancellationToken cancellationToken = default
    )
    {
        if (!_enabled || owner.LegacyUsername is not { } username)
            return await _db.Submissions.OwnedBy(owner).ToListAsync(cancellationToken);

        for (var attempt = 0; ; attempt++)
        {
            var submissions = await _db
                .Submissions.Where(s =>
                    s.DeletedAt == null
                    && (
                        s.CreatedByUserId == owner.UserId
                        || (s.CreatedByUserId == null && s.CreatedBy == username)
                    )
                )
                .OrderBy(s => s.Id)
                .ToListAsync(cancellationToken);
            var legacySubmissions = submissions.Where(s => s.CreatedByUserId == null).ToList();
            if (legacySubmissions.Count == 0)
                return submissions;

            foreach (var submission in legacySubmissions)
                submission.CreatedByUserId = owner.UserId;

            try
            {
                // Ownership concurrency tokens guard the entire claim batch.
                await _db.SaveChangesAsync(cancellationToken);
                return submissions;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                // The batch rolls back. Reload ownership before returning any data.
                foreach (var submission in submissions)
                    _db.Entry(submission).State = EntityState.Detached;
            }
        }
    }
}
