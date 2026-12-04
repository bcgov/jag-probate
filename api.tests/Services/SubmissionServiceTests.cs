using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Options;
using Probate.Api.Models;
using Probate.Api.Options;
using Probate.Api.Services;
using Probate.Db.Models;

namespace Probate.Api.Tests.Services;

public class SubmissionServiceTests
{
    private static readonly SubmissionOwner Owner = new("test-user-id", "test-user");

    [Fact]
    public async Task FinalizeSubmissionAsync_StoresCompiledData_AndMarksReadyToPrint()
    {
        await using var db = CreateDbContext();
        var submission = CreateSubmission();
        db.Submissions.Add(submission);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var result = await service.FinalizeSubmissionAsync(submission.Id, Owner, "{\"a\":1}");

        var stored = await db.Submissions.SingleAsync();
        Assert.Equal("{\"a\":1}", stored.SubmissionData);
        Assert.Equal(SubmissionStatus.ReadyToPrint, stored.Status);
        // Not eFiled yet – the application must stay editable/deletable.
        Assert.Null(stored.LastFiledAt);
        Assert.Equal(SubmissionStatus.ReadyToPrint, result.Status);
    }

    [Fact]
    public async Task FinalizeSubmissionAsync_UnknownId_Throws()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(-1, Owner, "{}")
        );
    }

    [Fact]
    public async Task FinalizeSubmissionAsync_SoftDeletedSubmission_Throws()
    {
        await using var db = CreateDbContext();
        var submission = CreateSubmission();
        submission.DeletedAt = DateTime.UtcNow;
        db.Submissions.Add(submission);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(submission.Id, Owner, "{}")
        );
    }

    [Fact]
    public async Task DeleteSubmissionAsync_SetsDeletedAt_ThenNotFound()
    {
        await using var db = CreateDbContext();
        var submission = CreateSubmission();
        db.Submissions.Add(submission);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        await service.DeleteSubmissionAsync(submission.PublicId, Owner);

        Assert.NotNull((await db.Submissions.SingleAsync()).DeletedAt);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.DeleteSubmissionAsync(submission.PublicId, Owner)
        );
    }

    [Fact]
    public async Task DeleteSubmissionAsync_UnknownId_Throws()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.DeleteSubmissionAsync(Guid.NewGuid(), Owner)
        );
    }

    [Fact]
    public async Task UserId_IsOnlyOwnerKey_UsernameNeverMatchesClaimedRow()
    {
        await using var db = CreateDbContext();
        var foreign = CreateSubmission();
        foreign.CreatedByUserId = "other-id";
        foreign.CreatedBy = Owner.LegacyUsername;
        db.Submissions.Add(foreign);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        Assert.Empty(await service.GetSubmissionsByUserAsync(Owner));
        Assert.Null(await service.GetSubmissionByIdAsync(foreign.PublicId, Owner));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(foreign.Id, Owner, "{}")
        );
        Assert.Equal("other-id", foreign.CreatedByUserId);
    }

    [Fact]
    public async Task LegacyUsername_FlagOff_RowIsInvisible()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: false);

        Assert.Empty(await service.GetSubmissionsByUserAsync(Owner));
        Assert.Null(await service.GetSubmissionByIdAsync(legacy.PublicId, Owner));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(legacy.Id, Owner, "{}")
        );
        Assert.Null(legacy.CreatedByUserId);
    }

    [Fact]
    public async Task LegacyUsername_FlagOn_IndividualOperationsDoNotReadOrClaim()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        Assert.Null(await service.GetSubmissionByIdAsync(legacy.PublicId, Owner));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.GetSubmissionByIdAsync(legacy.Id, Owner)
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.DeleteSubmissionAsync(legacy.PublicId, Owner)
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.FinalizeSubmissionAsync(legacy.Id, Owner, "{}")
        );

        var stored = await db.Submissions.SingleAsync();
        Assert.Null(stored.DeletedAt);
        Assert.Null(stored.CreatedByUserId);
    }

    [Fact]
    public async Task LegacyUsername_StepOperationsRequireUserIdOwnership()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = new StepDataService(
            db,
            Microsoft.Extensions.Options.Options.Create(new ChefsOptions()),
            NullLogger<StepDataService>.Instance
        );

        Assert.Null(await service.GetStepDataAsync(legacy.PublicId, Owner, "form"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.GetAllStepDataAsync(legacy.PublicId, Owner)
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.GetCompiledDataAsync(legacy.PublicId, Owner)
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.UpsertStepDataAsync(
                legacy.PublicId,
                Owner,
                new UpsertStepDataDto { FormId = "form", Data = "{}" }
            )
        );
        Assert.Null(legacy.CreatedByUserId);
        Assert.Empty(await db.StepData.ToListAsync());
    }

    [Fact]
    public async Task List_ClaimsAllMatchingLiveLegacyRows_AndPreservesUserIdOwnership()
    {
        await using var db = CreateDbContext();
        var owned = CreateSubmission();
        var first = CreateLegacySubmission();
        var second = CreateLegacySubmission();
        second.PublicId = first.PublicId;
        var deleted = CreateLegacySubmission();
        deleted.DeletedAt = DateTime.UtcNow;
        var foreign = CreateLegacySubmission();
        foreign.CreatedByUserId = "other-id";
        var wrongUsername = CreateLegacySubmission();
        wrongUsername.CreatedBy = "another-user";
        db.Submissions.AddRange(owned, first, second, deleted, foreign, wrongUsername);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        var submissions = await service.GetSubmissionsByUserAsync(Owner);

        Assert.Equal(3, submissions.Count);
        Assert.Equal(Owner.UserId, first.CreatedByUserId);
        Assert.Equal(Owner.UserId, second.CreatedByUserId);
        Assert.Equal(Owner.LegacyUsername, first.CreatedBy);
        Assert.Null(deleted.CreatedByUserId);
        Assert.Null(wrongUsername.CreatedByUserId);
        Assert.Equal("other-id", foreign.CreatedByUserId);
        Assert.Equal(3, (await service.GetSubmissionsByUserAsync(Owner)).Count);
    }

    [Fact]
    public async Task List_WithoutUsername_ReturnsUserIdRowsWithoutClaiming()
    {
        await using var db = CreateDbContext();
        var owned = CreateSubmission();
        var legacy = CreateLegacySubmission();
        db.Submissions.AddRange(owned, legacy);
        await db.SaveChangesAsync();

        var submissions = await CreateService(db, transferFromUsername: true)
            .GetSubmissionsByUserAsync(new SubmissionOwner(Owner.UserId));

        Assert.Equal(owned.PublicId, Assert.Single(submissions).PublicId);
        Assert.Null(legacy.CreatedByUserId);
    }

    [Fact]
    public async Task LegacyUsername_AfterListing_SaveUsesUserIdOnly()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        await service.GetSubmissionsByUserAsync(Owner);
        await service.FinalizeSubmissionAsync(legacy.Id, new SubmissionOwner(Owner.UserId), "{}");

        var stored = await db.Submissions.SingleAsync();
        Assert.Equal(Owner.UserId, stored.CreatedByUserId);
        Assert.Equal(Owner.LegacyUsername, stored.CreatedBy);
        Assert.Null(
            await service.GetSubmissionByIdAsync(
                legacy.PublicId,
                new SubmissionOwner("other-id", Owner.LegacyUsername)
            )
        );
    }

    private static ProbateDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ProbateDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ProbateDbContext(options);
    }

    private static SubmissionService CreateService(
        ProbateDbContext db,
        bool transferFromUsername = false
    ) => new(db, CreateUsernameOwner(db, transferFromUsername));

    internal static SubmissionUsernameOwner CreateUsernameOwner(
        ProbateDbContext db,
        bool transferFromUsername
    ) =>
        new(
            db,
            Microsoft.Extensions.Options.Options.Create(
                new SubmissionOwnershipOptions { TransferFromUsername = transferFromUsername }
            )
        );

    private static Submission CreateSubmission() =>
        new()
        {
            PublicId = Guid.NewGuid(),
            ApplicantName = string.Empty,
            CreatedByUserId = Owner.UserId,
            Status = "draft",
        };

    private static Submission CreateLegacySubmission() =>
        new()
        {
            PublicId = Guid.NewGuid(),
            ApplicantName = string.Empty,
            CreatedBy = Owner.LegacyUsername,
            Status = "draft",
        };
}
