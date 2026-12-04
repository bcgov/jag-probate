using System;

namespace Probate.Api.Models
{
    public class UpsertStepDataDto
    {
        public const int MaxFormIdLength = 100;
        public const int MaxFormVersionLength = 50;
        public const int MaxDataBytes = 3_000_000;

        // A JSON string can encode one data byte as six bytes (\uXXXX), plus the DTO envelope.
        public const long MaxRequestBodyBytes = MaxDataBytes * 6L + 4096;

        public required string FormId { get; set; }
        public string? Data { get; set; }
        public string? FormVersion { get; set; }
    }

    public class StepDataResponseDto
    {
        public Guid PublicId { get; set; }
        public required string FormId { get; set; }
        public string? Data { get; set; }
        public string? FormVersion { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }
}
