using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Probate.Api.Infrastructure.Authentication;
using Probate.Db.Models;

namespace Probate.Api.Services;

/// <summary>
/// User-ID ownership rules. <see cref="Submission.CreatedByUserId"/> is the only owner key.
/// Legacy username access lives in <see cref="ISubmissionUsernameOwner"/>.
/// </summary>
public static class SubmissionOwnership
{
    /// <summary>Live submissions owned by the caller's user ID.</summary>
    public static IQueryable<Submission> OwnedBy(
        this IQueryable<Submission> submissions,
        SubmissionOwner owner
    )
    {
        var userId = owner.UserId;
        return submissions.Where(s => s.CreatedByUserId == userId && s.DeletedAt == null);
    }

    /// <summary>Finds one live submission owned by the caller's user ID.</summary>
    public static Task<Submission?> FindOwnedAsync(
        this ProbateDbContext db,
        SubmissionOwner owner,
        Expression<Func<Submission, bool>> selector,
        CancellationToken cancellationToken = default
    ) =>
        db
            .Submissions.OwnedBy(owner)
            .Where(selector)
            .OrderBy(s => s.Id)
            .FirstOrDefaultAsync(cancellationToken);
}
