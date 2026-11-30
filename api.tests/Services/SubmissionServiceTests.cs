using Microsoft.EntityFrameworkCore;
using Probate.Api.Infrastructure.Authentication;
using Probate.Api.Infrastructure.Options;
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
    public async Task LegacyUsername_FlagOn_ReadAndDeleteDoNotClaim()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        Assert.Single(await service.GetSubmissionsByUserAsync(Owner));
        Assert.NotNull(await service.GetSubmissionByIdAsync(legacy.PublicId, Owner));
        await service.DeleteSubmissionAsync(legacy.PublicId, Owner);

        var stored = await db.Submissions.SingleAsync();
        Assert.NotNull(stored.DeletedAt);
        Assert.Null(stored.CreatedByUserId);
    }

    [Fact]
    public async Task List_IncludesLegacyRowClaimedBetweenLegacyAndUserIdQueries()
    {
        var options = new DbContextOptionsBuilder<ProbateDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new ProbateDbContext(options);
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();

        var usernameOwner = CreateUsernameOwner(db, transferFromUsername: true);
        var service = new SubmissionService(
            db,
            new ClaimDuringListUsernameOwner(usernameOwner, options, legacy.Id)
        );

        var submissions = await service.GetSubmissionsByUserAsync(Owner);

        Assert.Single(submissions);
        Assert.Equal(legacy.PublicId, submissions[0].PublicId);
        db.ChangeTracker.Clear();
        Assert.Equal(Owner.UserId, (await db.Submissions.SingleAsync()).CreatedByUserId);
    }

    [Fact]
    public async Task LegacyUsername_FlagOn_SaveClaimsRowForUserId()
    {
        await using var db = CreateDbContext();
        var legacy = CreateLegacySubmission();
        db.Submissions.Add(legacy);
        await db.SaveChangesAsync();
        var service = CreateService(db, transferFromUsername: true);

        await service.FinalizeSubmissionAsync(legacy.Id, Owner, "{}");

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

    private sealed class ClaimDuringListUsernameOwner(
        ISubmissionUsernameOwner inner,
        DbContextOptions<ProbateDbContext> options,
        int submissionId
    ) : ISubmissionUsernameOwner
    {
        public Task<bool> ExistsAsync(
            SubmissionOwner owner,
            Guid publicId,
            CancellationToken cancellationToken = default
        ) => inner.ExistsAsync(owner, publicId, cancellationToken);

        public Task<Submission?> FindAsync(
            SubmissionOwner owner,
            System.Linq.Expressions.Expression<Func<Submission, bool>> selector,
            CancellationToken cancellationToken = default
        ) => inner.FindAsync(owner, selector, cancellationToken);

        public async Task<IReadOnlyList<Submission>> ListAsync(
            SubmissionOwner owner,
            CancellationToken cancellationToken = default
        )
        {
            var submissions = await inner.ListAsync(owner, cancellationToken);
            await using var competingDb = new ProbateDbContext(options);
            var submission = await competingDb.Submissions.SingleAsync(
                s => s.Id == submissionId,
                cancellationToken
            );
            submission.CreatedByUserId = owner.UserId;
            await competingDb.SaveChangesAsync(cancellationToken);
            return submissions;
        }

        public Task<Submission?> ClaimAsync(
            SubmissionOwner owner,
            System.Linq.Expressions.Expression<Func<Submission, bool>> selector,
            CancellationToken cancellationToken = default
        ) => inner.ClaimAsync(owner, selector, cancellationToken);
    }
}
