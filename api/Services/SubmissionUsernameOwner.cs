using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Options;
using Probate.Db.Models;

namespace Probate.Api.Services;

/// <summary>
/// DEPRECATED: non-production fallback for test submissions owned only by the legacy
/// username (<see cref="Submission.CreatedBy"/>). Callers use it only after the user-ID
/// lookup finds nothing. Every method is a no-op unless
/// <see cref="SubmissionOwnershipOptions.TransferFromUsername"/> is true.
/// Remove this service, its option and <c>CreatedBy</c> once test data is migrated.
/// </summary>
public interface ISubmissionUsernameOwner
{
    /// <summary>True if a live, unclaimed row matches the caller's username.</summary>
    Task<bool> ExistsAsync(
        SubmissionOwner owner,
        Guid publicId,
        CancellationToken cancellationToken = default
    );

    /// <summary>READ/DELETE fallback. Returns a matching unclaimed row without claiming it.</summary>
    Task<Submission?> FindAsync(
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        CancellationToken cancellationToken = default
    );

    /// <summary>LIST fallback. Returns matching unclaimed rows without claiming them.</summary>
    Task<IReadOnlyList<Submission>> ListAsync(
        SubmissionOwner owner,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// CREATE/UPDATE fallback. Sets <c>CreatedByUserId</c> on a matching unclaimed row so it
    /// moves to the user-ID path. Returns null if no row matches or another user claimed it first.
    /// </summary>
    Task<Submission?> ClaimAsync(
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        CancellationToken cancellationToken = default
    );
}

public sealed class SubmissionUsernameOwner : ISubmissionUsernameOwner
{
    private const int MaxClaimAttempts = 5;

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

    public async Task<bool> ExistsAsync(
        SubmissionOwner owner,
        Guid publicId,
        CancellationToken cancellationToken = default
    ) =>
        LegacyRows(owner) is { } rows
        && await rows.AnyAsync(s => s.PublicId == publicId, cancellationToken);

    public async Task<Submission?> FindAsync(
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        CancellationToken cancellationToken = default
    ) =>
        LegacyRows(owner) is { } rows
            ? await rows.Where(selector).OrderBy(s => s.Id).FirstOrDefaultAsync(cancellationToken)
            : null;

    public async Task<IReadOnlyList<Submission>> ListAsync(
        SubmissionOwner owner,
        CancellationToken cancellationToken = default
    ) =>
        LegacyRows(owner) is { } rows
            ? await rows.ToListAsync(cancellationToken)
            : Array.Empty<Submission>();

    public async Task<Submission?> ClaimAsync(
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        CancellationToken cancellationToken = default
    )
    {
        var submission = await FindAsync(owner, selector, cancellationToken);
        for (var attempt = 0; submission != null && attempt < MaxClaimAttempts; attempt++)
        {
            var candidateId = submission.Id;
            // CreatedBy and CreatedByUserId are concurrency tokens, so the UPDATE only
            // applies while the row is still unclaimed and owned by this username.
            submission.CreatedByUserId = owner.UserId;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return submission;
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(submission).State = EntityState.Detached;

                var alreadyClaimed = await _db.FindOwnedAsync(owner, selector, cancellationToken);
                if (alreadyClaimed != null)
                    return alreadyClaimed;

                submission = await FindLegacyAfterAsync(
                    owner,
                    selector,
                    candidateId,
                    cancellationToken
                );
            }
        }

        return null;
    }

    // Never matches a row that already has a user ID, so it cannot bypass user-ID ownership.
    private IQueryable<Submission>? LegacyRows(SubmissionOwner owner)
    {
        if (!_enabled || owner.LegacyUsername is not { } username)
            return null;

        return _db.Submissions.Where(s =>
            s.CreatedByUserId == null && s.CreatedBy == username && s.DeletedAt == null
        );
    }

    private Task<Submission?> FindLegacyAfterAsync(
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        int lastCandidateId,
        CancellationToken cancellationToken
    )
    {
        var rows = LegacyRows(owner);
        if (rows == null)
            return Task.FromResult<Submission?>(null);

        var parameter = selector.Parameters[0];
        var afterLastCandidate = Expression.GreaterThan(
            Expression.Property(parameter, nameof(Submission.Id)),
            Expression.Constant(lastCandidateId)
        );
        var combinedSelector = Expression.Lambda<Func<Submission, bool>>(
            Expression.AndAlso(selector.Body, afterLastCandidate),
            parameter
        );

        return rows.Where(combinedSelector)
            .OrderBy(s => s.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
