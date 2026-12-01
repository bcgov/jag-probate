using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mapster;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Models;
using Probate.Db.Models;

namespace Probate.Api.Services
{
    public interface ISubmissionService
    {
        /// <summary>
        /// Reads a live submission owned by the caller's user ID.
        /// </summary>
        Task<SubmissionResponseDto?> GetSubmissionByIdAsync(
            Guid id,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Lists live submissions owned by user ID. When <c>TransferFromUsername</c>
        /// is enabled, claims deprecated username-only rows here before returning them.
        /// This is the only username migration workflow; remove it once test data is migrated.
        /// </summary>
        Task<IReadOnlyList<SubmissionResponseDto>> GetSubmissionsByUserAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Soft deletes a live submission owned by the caller's user ID.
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
        /// Only the caller's user ID authorizes this write.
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
    /// All individual operations use user-ID ownership. Deprecated username migration
    /// is confined to <see cref="GetSubmissionsByUserAsync"/>.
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
            var submission = await _db.FindOwnedAsync(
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
            var submissions = await _usernameOwner.ListAndClaimAsync(owner, cancellationToken);
            return submissions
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
            await _db.FindOwnedAsync(owner, s => s.Id == id, cancellationToken)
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
            ) ?? throw new KeyNotFoundException($"Submission {submissionId} not found.");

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
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.PublicId == id,
                cancellationToken
            ) ?? throw new KeyNotFoundException($"Submission {id} not found.");

            submission.DeletedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }
}
