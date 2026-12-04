using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mapster;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Models;
using Probate.Api.Options;
using Probate.Db.Models;

namespace Probate.Api.Services
{
    /// <summary>
    /// Compiled step data bound to the exact owned submission row it came from.
    /// </summary>
    public sealed record CompiledSubmissionData(int SubmissionId, string Data);

    public interface IStepDataService
    {
        /// <summary>
        /// Upserts one step on a live submission owned by the caller's user ID.
        /// </summary>
        Task<StepDataResponseDto> UpsertStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            UpsertStepDataDto dto,
            CancellationToken cancellationToken = default
        );

        /// <summary>Reads one step from an owned live submission (read path, no claim).</summary>
        Task<StepDataResponseDto?> GetStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            string formId,
            CancellationToken cancellationToken = default
        );

        /// <summary>Reads all steps from an owned live submission (read path, no claim).</summary>
        Task<IReadOnlyList<StepDataResponseDto>> GetAllStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>Compiles steps from an owned live submission (read path, no claim).</summary>
        Task<string> GetCompiledDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Compiles steps and returns the internal ID of the exact owned submission row.
        /// Use that ID for subsequent writes instead of resolving a potentially duplicate public ID again.
        /// </summary>
        Task<CompiledSubmissionData> GetCompiledSubmissionDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        );
    }

    /// <remarks>
    /// All parent lookups authorize by user ID only.
    /// </remarks>
    public class StepDataService : IStepDataService
    {
        private readonly ProbateDbContext _db;
        private readonly ChefsOptions _options;
        private readonly ILogger<StepDataService> _logger;

        public StepDataService(
            ProbateDbContext db,
            IOptions<ChefsOptions> options,
            ILogger<StepDataService> logger
        )
        {
            _db = db;
            _options = options.Value;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<StepDataResponseDto> UpsertStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            UpsertStepDataDto dto,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.PublicId == submissionPublicId,
                cancellationToken
            ) ?? throw new KeyNotFoundException($"Submission {submissionPublicId} not found.");

            if (
                string.IsNullOrWhiteSpace(dto.FormId)
                || dto.FormId.EnumerateRunes().Count() > UpsertStepDataDto.MaxFormIdLength
            )
                throw new InvalidOperationException(
                    $"Form ID must contain between 1 and {UpsertStepDataDto.MaxFormIdLength} characters."
                );

            var formId = _options.Forms.Keys.FirstOrDefault(key =>
                string.Equals(key, dto.FormId, StringComparison.OrdinalIgnoreCase)
            )
                ?? throw new InvalidOperationException(
                    "Form ID is not a configured logical form key."
                );

            if (
                dto.FormVersion != null
                && dto.FormVersion.EnumerateRunes().Count() > UpsertStepDataDto.MaxFormVersionLength
            )
                throw new InvalidOperationException(
                    $"Form version must not exceed {UpsertStepDataDto.MaxFormVersionLength} characters."
                );

            if (
                dto.Data != null
                && Encoding.UTF8.GetByteCount(dto.Data) > UpsertStepDataDto.MaxDataBytes
            )
                throw new BadHttpRequestException(
                    "Step data must not exceed 3,000,000 UTF-8 bytes.",
                    StatusCodes.Status413PayloadTooLarge
                );

            var existing = await _db.StepData.FirstOrDefaultAsync(
                sd => sd.SubmissionId == submission.Id && sd.FormId == formId,
                cancellationToken
            );

            if (existing != null)
            {
                existing.Data = dto.Data;
                existing.FormVersion = dto.FormVersion;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                existing = new StepData
                {
                    PublicId = Guid.NewGuid(),
                    FormId = formId,
                    Data = dto.Data,
                    SubmissionId = submission.Id,
                    FormVersion = dto.FormVersion,
                };
                _db.StepData.Add(existing);
            }

            submission.LastUpdatedAt = DateTime.UtcNow;

            // Extract deceased name from step data to keep the submission row searchable.
            if (!string.IsNullOrWhiteSpace(dto.Data))
            {
                try
                {
                    var parsed = JObject.Parse(dto.Data);
                    var name = parsed.Value<string>("deceasedName");
                    if (!string.IsNullOrWhiteSpace(name))
                        submission.ApplicantName = name;
                }
                catch (JsonReaderException)
                {
                    // Non-critical — skip name extraction if JSON is malformed.
                }
            }

            await _db.SaveChangesAsync(cancellationToken);

            return existing.Adapt<StepDataResponseDto>();
        }

        /// <inheritdoc />
        public async Task<StepDataResponseDto?> GetStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            string formId,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.PublicId == submissionPublicId,
                cancellationToken
            );

            if (submission == null)
                return null;

            var stepData = await _db.StepData.FirstOrDefaultAsync(
                sd => sd.SubmissionId == submission.Id && sd.FormId == formId,
                cancellationToken
            );

            return stepData?.Adapt<StepDataResponseDto>();
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<StepDataResponseDto>> GetAllStepDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.PublicId == submissionPublicId,
                cancellationToken
            ) ?? throw new KeyNotFoundException($"Submission {submissionPublicId} not found.");

            return await _db
                .StepData.Where(sd => sd.SubmissionId == submission.Id)
                .OrderBy(sd => sd.FormId)
                .Select(sd => sd.Adapt<StepDataResponseDto>())
                .ToListAsync(cancellationToken);
        }

        /// <summary>
        /// Merges all step data rows into a single JSON object.
        /// Each step's data is merged at the top level (flat merge, last-write-wins by step order).
        /// Read path, no claim.
        /// </summary>
        public async Task<string> GetCompiledDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        ) =>
            (
                await GetCompiledSubmissionDataAsync(submissionPublicId, owner, cancellationToken)
            ).Data;

        /// <inheritdoc />
        public async Task<CompiledSubmissionData> GetCompiledSubmissionDataAsync(
            Guid submissionPublicId,
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submission = await _db.FindOwnedAsync(
                owner,
                s => s.PublicId == submissionPublicId,
                cancellationToken
            ) ?? throw new KeyNotFoundException($"Submission {submissionPublicId} not found.");

            var stepDataRows = await _db
                .StepData.Where(sd => sd.SubmissionId == submission.Id)
                .OrderBy(sd => sd.FormId)
                .ToListAsync(cancellationToken);

            var compiled = new JObject();

            foreach (var row in stepDataRows.Where(r => !string.IsNullOrWhiteSpace(r.Data)))
            {
                try
                {
                    var stepJson = JObject.Parse(row.Data);
                    compiled.Merge(
                        stepJson,
                        new JsonMergeSettings
                        {
                            MergeArrayHandling = MergeArrayHandling.Replace,
                            MergeNullValueHandling = MergeNullValueHandling.Merge,
                        }
                    );
                }
                catch (JsonReaderException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to parse step data JSON for step {FormId} on submission {PublicId}",
                        row.FormId,
                        submissionPublicId
                    );
                }
            }

            return new CompiledSubmissionData(
                submission.Id,
                compiled.ToString(Newtonsoft.Json.Formatting.None)
            );
        }
    }
}
