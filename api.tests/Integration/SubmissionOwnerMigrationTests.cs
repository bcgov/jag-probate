using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Models;
using Probate.Api.Services;
using Probate.Api.Tests.Services;
using Probate.Db.Models;

namespace Probate.Api.Tests.Integration;

public class SubmissionOwnerMigrationTests
{
    private const string PreviousMigration = "20261029220356_DropChefsSubmissionIdFromSubmissions";

    [OwnershipPostgresFact]
    public async Task Upgrade_PreservesLegacyData_StoresIdOnlyDraft_AndBlocksUnsafeRollback()
    {
        await using var schema = await TestSchema.CreateAsync();
        await using var db = schema.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);
        var publicId = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync(
            $$"""
            INSERT INTO submissions (public_id, applicant_name, created_by, status, submission_data, created_at)
            VALUES ({{publicId}}, 'Legacy', 'alice', 'draft', '{}', now())
            """
        );
        await migrator.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var row = await db.Submissions.SingleAsync();
        Assert.Equal("alice", row.CreatedBy);
        Assert.Null(row.CreatedByUserId);
        Assert.Equal("{}", row.SubmissionData);

        var service = new SubmissionService(
            db,
            SubmissionServiceTests.CreateUsernameOwner(db, transferFromUsername: false)
        );
        var draft = await service.CreateDraftSubmissionAsync(
            new SubmissionOwner("alice-id", "alice")
        );
        var stored = await db.Submissions.SingleAsync(s => s.PublicId == draft.PublicId);
        Assert.Null(stored.CreatedBy);
        Assert.Equal("alice-id", stored.CreatedByUserId);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            migrator.MigrateAsync(PreviousMigration)
        );
        db.ChangeTracker.Clear();
        Assert.Equal(
            "alice-id",
            (await db.Submissions.SingleAsync(s => s.PublicId == draft.PublicId)).CreatedByUserId
        );
        Assert.Equal(
            "alice",
            (await db.Submissions.SingleAsync(s => s.PublicId == publicId)).CreatedBy
        );

        var script = migrator.GenerateScript(PreviousMigration);
        Assert.Contains("ALTER TABLE submissions ALTER COLUMN created_by DROP NOT NULL", script);
        Assert.Contains("ADD created_by_user_id character varying(255)", script);
        Assert.Contains("CREATE INDEX ix_submissions_created_by_user_id", script);
        Assert.DoesNotContain("UPDATE submissions", script);
        Assert.DoesNotContain("users", script);
        Assert.DoesNotContain("CREATE UNIQUE INDEX", script);
    }

    [OwnershipPostgresFact]
    public async Task StepUpsert_WhenFirstDuplicateIsClaimed_ClaimsNextLegacyRow()
    {
        await using var schema = await TestSchema.CreateAsync();
        int firstId;
        int secondId;
        var publicId = Guid.NewGuid();
        await using (var setup = schema.CreateContext())
        {
            await setup.Database.MigrateAsync();
            var first = CreateLegacySubmission(publicId);
            var second = CreateLegacySubmission(publicId);
            setup.Submissions.AddRange(first, second);
            await setup.SaveChangesAsync();
            firstId = first.Id;
            secondId = second.Id;
        }

        var interceptor = new CompetingClaimInterceptor(async cancellationToken =>
        {
            await using var competingDb = schema.CreateContext();
            var first = await competingDb.Submissions.SingleAsync(
                s => s.Id == firstId,
                cancellationToken
            );
            first.CreatedByUserId = "bob-id";
            await competingDb.SaveChangesAsync(cancellationToken);
        });
        await using var db = schema.CreateContext(interceptor);
        var service = new StepDataService(
            db,
            SubmissionServiceTests.CreateUsernameOwner(db, transferFromUsername: true),
            NullLogger<StepDataService>.Instance
        );

        var result = await service.UpsertStepDataAsync(
            publicId,
            new SubmissionOwner("alice-id", "alice"),
            new UpsertStepDataDto { FormId = "form", Data = "{\"saved\":true}" }
        );

        Assert.Equal("form", result.FormId);
        await using var verify = schema.CreateContext();
        Assert.Equal(
            "bob-id",
            (await verify.Submissions.SingleAsync(s => s.Id == firstId)).CreatedByUserId
        );
        Assert.Equal(
            "alice-id",
            (await verify.Submissions.SingleAsync(s => s.Id == secondId)).CreatedByUserId
        );
        Assert.Equal(secondId, (await verify.StepData.SingleAsync()).SubmissionId);
    }

    [OwnershipPostgresFact]
    public async Task Finalize_WhenExactRowIsClaimed_DoesNotClaimDuplicatePublicId()
    {
        await using var schema = await TestSchema.CreateAsync();
        int firstId;
        int secondId;
        var publicId = Guid.NewGuid();
        await using (var setup = schema.CreateContext())
        {
            await setup.Database.MigrateAsync();
            var first = CreateLegacySubmission(publicId);
            var second = CreateLegacySubmission(publicId);
            setup.Submissions.AddRange(first, second);
            await setup.SaveChangesAsync();
            firstId = first.Id;
            secondId = second.Id;
        }

        var interceptor = new CompetingClaimInterceptor(async cancellationToken =>
        {
            await using var competingDb = schema.CreateContext();
            var first = await competingDb.Submissions.SingleAsync(
                s => s.Id == firstId,
                cancellationToken
            );
            first.CreatedByUserId = "bob-id";
            await competingDb.SaveChangesAsync(cancellationToken);
        });
        await using var db = schema.CreateContext(interceptor);
        var service = new SubmissionService(
            db,
            SubmissionServiceTests.CreateUsernameOwner(db, transferFromUsername: true)
        );

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(firstId, new SubmissionOwner("alice-id", "alice"), "{}")
        );

        await using var verify = schema.CreateContext();
        Assert.Equal(
            "bob-id",
            (await verify.Submissions.SingleAsync(s => s.Id == firstId)).CreatedByUserId
        );
        Assert.Null((await verify.Submissions.SingleAsync(s => s.Id == secondId)).CreatedByUserId);
    }

    private static Submission CreateLegacySubmission(Guid publicId) =>
        new()
        {
            PublicId = publicId,
            ApplicantName = string.Empty,
            CreatedBy = "alice",
            Status = SubmissionStatus.Draft,
            SubmissionData = "{}",
        };

    private sealed class CompetingClaimInterceptor(Func<CancellationToken, Task> claim)
        : SaveChangesInterceptor
    {
        private bool _hasClaimed;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!_hasClaimed)
            {
                _hasClaimed = true;
                await claim(cancellationToken);
            }

            return result;
        }
    }

    private sealed class TestSchema : IAsyncDisposable
    {
        private readonly string _name = $"owner_test_{Guid.NewGuid():N}";
        private readonly string _adminConnectionString;
        private readonly string _connectionString;

        private TestSchema(string connectionString)
        {
            _adminConnectionString = connectionString;
            _connectionString = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = _name,
            }.ConnectionString;
        }

        public static async Task<TestSchema> CreateAsync()
        {
            var schema = new TestSchema(
                Environment.GetEnvironmentVariable("PROBATE_OWNERSHIP_TEST_CONNECTION_STRING")!
            );
            await using var connection = new NpgsqlConnection(schema._adminConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"CREATE SCHEMA \"{schema._name}\"",
                connection
            );
            await command.ExecuteNonQueryAsync();
            return schema;
        }

        public ProbateDbContext CreateContext(params IInterceptor[] interceptors) =>
            new(
                new DbContextOptionsBuilder<ProbateDbContext>()
                    .UseNpgsql(_connectionString)
                    .UseSnakeCaseNamingConvention()
                    .AddInterceptors(interceptors)
                    .Options
            );

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA \"{_name}\" CASCADE",
                connection
            );
            await command.ExecuteNonQueryAsync();
        }
    }
}

public sealed class OwnershipPostgresFactAttribute : FactAttribute
{
    public OwnershipPostgresFactAttribute()
    {
        if (
            string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("PROBATE_OWNERSHIP_TEST_CONNECTION_STRING")
            )
        )
            Skip =
                "Set PROBATE_OWNERSHIP_TEST_CONNECTION_STRING to an isolated PostgreSQL test database.";
    }
}
