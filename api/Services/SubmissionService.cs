using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Mapster;
using Microsoft.EntityFrameworkCore;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Models;
using Probate.Db.Models;

namespace Probate.Api.Services
{
    public interface ISubmissionService
    {
        /// <summary>
        /// Reads an owned live submission by user ID. Falls back to the deprecated
        /// username (read only, no claim) when <c>TransferFromUsername</c> is enabled.
        /// </summary>
        Task<SubmissionResponseDto?> GetSubmissionByIdAsync(
            Guid id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Lists live submissions owned by user ID, plus deprecated username-only rows
        /// (read only, no claim) when <c>TransferFromUsername</c> is enabled.
        /// </summary>
        Task<IReadOnlyList<SubmissionResponseDto>> GetSubmissionsByUserAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Soft deletes an owned live submission. Falls back to the deprecated username
        /// (no claim) when <c>TransferFromUsername</c> is enabled.
        /// </summary>
        Task DeleteSubmissionAsync(
            Guid id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Creates a draft owned by user ID. Never writes the deprecated username.
        /// </summary>
        Task<SubmissionResponseDto> CreateDraftSubmissionAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Compiles all step data into the submission record and marks it as
        /// <see cref="SubmissionStatus.ReadyToPrint"/>. The submission stays
        /// editable; <c>LastFiledAt</c> is only set once the package is eFiled.
        /// Save path: a deprecated username-only row is claimed (user ID set) when
        /// <c>TransferFromUsername</c> is enabled.
        /// </summary>
        Task<SubmissionResponseDto> FinalizeSubmissionAsync(
            int submissionId,
            SubmissionOwner owner,
            string compiledData,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Returns a single submission including its raw stored form data.
        /// Throws <see cref="KeyNotFoundException"/> if not found or soft-deleted.
        /// Same read rules as the public-ID overload.
        /// </summary>
        Task<Submission> GetSubmissionByIdAsync(
            int id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );
    }

    /// <summary>
    /// Status codes stored in <see cref="Submission.Status"/>.
    /// </summary>
    public static class SubmissionStatus
    {
        public const string Draft = "draft";

        /// <summary>
        /// All steps completed and data compiled; forms can be printed. The
        /// application remains open for editing until it is eFiled.
        /// </summary>
        public const string ReadyToPrint = "ready_to_print";
    }

    /// <remarks>
    /// Every lookup uses the user ID first. The deprecated username fallback runs only
    /// when that lookup finds nothing: reads and deletes use
    /// <see cref="ISubmissionUsernameOwner.FindAsync"/>; saves use
    /// <see cref="ISubmissionUsernameOwner.ClaimAsync"/>.
    /// </remarks>
    public class SubmissionService : ISubmissionService
    {
        private readonly ProbateDbContext _db;
        private readonly ISubmissionUsernameOwner _usernameOwner;

        public SubmissionService(ProbateDbContext db, ISubmissionUsernameOwner usernameOwner)
        {
            _db = db;
            _usernameOwner = usernameOwner;
        }

        /// <inheritdoc />
        public async Task<SubmissionResponseDto?> GetSubmissionByIdAsync(
            Guid id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await FindForReadAsync(
                owner,
                s => s.PublicId == id,
                cancellationToken
            );
            return submission?.Adapt<SubmissionResponseDto>();
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<SubmissionResponseDto>> GetSubmissionsByUserAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var legacySubmissions = await _usernameOwner.ListAsync(owner, cancellationToken);
            var userIdSubmissions = await _db
                .Submissions.OwnedBy(owner)
                .ToListAsync(cancellationToken);

            return legacySubmissions
                .Concat(userIdSubmissions)
                .DistinctBy(s => s.Id)
                .OrderByDescending(s => s.CreatedAt)
                .ThenBy(s => s.Id)
                .Adapt<List<SubmissionResponseDto>>();
        }

        /// <inheritdoc />
        public async Task<Submission> GetSubmissionByIdAsync(
            int id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        ) =>
            await FindForReadAsync(owner, s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Submission {id} not found.");

        /// <inheritdoc />
        public async Task<SubmissionResponseDto> CreateDraftSubmissionAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submission = new Submission
            {
                PublicId = Guid.NewGuid(),
                ApplicantName = string.Empty,
                CreatedByUserId = owner.UserId,
                Status = SubmissionStatus.Draft,
                LastUpdatedAt = DateTime.UtcNow,
            };

            _db.Submissions.Add(submission);
            await _db.SaveChangesAsync(cancellationToken);

            return submission.Adapt<SubmissionResponseDto>();
        }

        /// <inheritdoc />
        public async Task<SubmissionResponseDto> FinalizeSubmissionAsync(
            int submissionId,
            SubmissionOwner owner,
            string compiledData,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.Id == submissionId,
                cancellationToken
            )
                ?? await _usernameOwner.ClaimAsync(
                    owner,
                    s => s.Id == submissionId,
                    cancellationToken
                )
                ?? throw new KeyNotFoundException($"Submission {submissionId} not found.");

            submission.SubmissionData = compiledData;
            submission.Status = SubmissionStatus.ReadyToPrint;
            submission.LastUpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync(cancellationToken);

            return submission.Adapt<SubmissionResponseDto>();
        }

        /// <inheritdoc />
        public async Task DeleteSubmissionAsync(
            Guid id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await FindForReadAsync(owner, s => s.PublicId == id, cancellationToken)
                ?? throw new KeyNotFoundException($"Submission {id} not found.");

            submission.DeletedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

        private async Task<Submission?> FindForReadAsync(
            SubmissionOwner owner,
            Expression<Func<Submission, bool>> selector,
            CancellationToken cancellationToken
        ) =>
            await _db.FindOwnedAsync(owner, selector, cancellationToken)
            ?? await _usernameOwner.FindAsync(owner, selector, cancellationToken);
    }
}
