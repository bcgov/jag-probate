using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

#nullable enable annotations

namespace Probate.Db.Models
{
    public class Submission : EntityBase
    {
        /// <summary>
        /// Public-facing opaque identifier used in URLs and API responses.
        /// </summary>
        public Guid PublicId { get; set; } = Guid.NewGuid();

        [Required]
        [MaxLength(255)]
        public string ApplicantName { get; set; }

        /// <summary>
        /// DEPRECATED legacy username owner. Read only by <c>SubmissionUsernameOwner</c>
        /// when listing previous activity with <c>SubmissionOwnership:TransferFromUsername</c>
        /// enabled (non-production).
        /// New writes leave this null. Planned for removal.
        /// </summary>
        [MaxLength(100)]
        public string? CreatedBy { get; set; }

        /// <summary>
        /// Keycloak sub owner ID. The only owner key. Null only on legacy test rows.
        /// </summary>
        [Column("created_by_user_id")]
        [MaxLength(255)]
        public string? CreatedByUserId { get; set; }

        [MaxLength(50)]
        public string? Status { get; set; }

        public DateTime? LastUpdatedAt { get; set; }

        public DateTime? LastFiledAt { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string? SubmissionData { get; set; }

        public ICollection<StepData> StepDataEntries { get; set; } = new List<StepData>();
    }
}
