using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Probate.Api.Infrastructure.DataProtection;
using Probate.Db.Models;
using DataProtectionOptions = Probate.Api.Infrastructure.Options.DataProtectionOptions;

namespace Probate.Api.Tests.Infrastructure;

public class DataProtectionTests
{
    private static readonly string KeyA = Convert.ToBase64String(
        RandomNumberGenerator.GetBytes(32)
    );
    private static readonly string KeyB = Convert.ToBase64String(
        RandomNumberGenerator.GetBytes(32)
    );

    [Fact]
    public void Replicas_SharingStoreAndKey_ReadEachOthersPayloads_AndStoreOnlyEncryptedKeys()
    {
        using var db = new SharedSqliteDatabase();
        using var replica1 = BuildProvider(KeyA, db);
        using var replica2 = BuildProvider(KeyA, db);

        var payload = replica1.GetDataProtector("test").Protect("ticket");

        Assert.Equal("ticket", replica2.GetDataProtector("test").Unprotect(payload));
        ProbateDataProtectionExtensions.ValidatePersistedKeys(replica2);

        var stored = db.ReadStoredKeyXml();
        Assert.NotEmpty(stored);
        Assert.All(stored, xml =>
        {
            Assert.Contains(nameof(AesGcmXmlDecryptor), xml);
            Assert.DoesNotContain("<masterKey", xml);
        });
    }

    [Fact]
    public void ValidatePersistedKeys_WithWrongEncryptionKey_Throws()
    {
        using var db = new SharedSqliteDatabase();
        using (var writer = BuildProvider(KeyA, db))
            writer.GetDataProtector("test").Protect("ticket");

        using var reader = BuildProvider(KeyB, db);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ProbateDataProtectionExtensions.ValidatePersistedKeys(reader)
        );
        Assert.Contains("DataProtection__EncryptionKey", ex.Message);
    }

    [Fact]
    public void LegacyUnencryptedKeys_LoadWithNewProvider_ThenRetirementRemovesPlaintextAndRejectsTheirPayloads()
    {
        using var db = new SharedSqliteDatabase();
        string legacyPayload;
        using (var legacy = BuildLegacyProvider(db))
            legacyPayload = legacy.GetDataProtector("test").Protect("ticket");
        Assert.All(db.ReadStoredKeyXml(), xml => Assert.Contains("<masterKey", xml));

        // Same application name and key ring: the upgrade can read existing keys and payloads.
        using (var upgraded = BuildProvider(KeyA, db))
        {
            ProbateDataProtectionExtensions.ValidatePersistedKeys(upgraded);
            Assert.Equal("ticket", upgraded.GetDataProtector("test").Unprotect(legacyPayload));
            Assert.Equal(1, ProbateDataProtectionExtensions.RevokeUnencryptedKeys(upgraded));
            Assert.Equal(0, ProbateDataProtectionExtensions.RevokeUnencryptedKeys(upgraded));
            Assert.Equal(
                1,
                ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(upgraded)
            );
            Assert.Equal(
                0,
                ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(upgraded)
            );
        }

        var remaining = db.ReadStoredKeyXml();
        Assert.All(remaining, xml => Assert.DoesNotContain("<masterKey", xml));
        Assert.Contains(remaining, xml => xml.StartsWith("<revocation"));

        using var restarted = BuildProvider(KeyA, db);
        Assert.ThrowsAny<CryptographicException>(() =>
            restarted.GetDataProtector("test").Unprotect(legacyPayload)
        );
        var payload = restarted.GetDataProtector("test").Protect("ticket");
        Assert.Equal("ticket", restarted.GetDataProtector("test").Unprotect(payload));
    }

    [Fact]
    public void DeleteUnencryptedKeys_OverlappingReplicas_BothSucceedAndPlaintextIsRemoved()
    {
        using var db = new SharedSqliteDatabase();
        using (var legacy = BuildLegacyProvider(db))
            legacy.GetDataProtector("test").Protect("ticket");

        using var replicaA = BuildProvider(KeyA, db);
        var replicaADeleted = -1;
        // Replica B has already selected the plaintext rows; replica A deletes them just before
        // B's DELETE runs.
        var overlap = new BeforeDeleteInterceptor(() =>
            replicaADeleted =
                ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(replicaA)
        );
        using var replicaB = BuildProvider(KeyA, db, overlap);
        Assert.Equal(1, ProbateDataProtectionExtensions.RevokeUnencryptedKeys(replicaB));

        var replicaBDeleted =
            ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(replicaB);

        Assert.True(overlap.Ran);
        Assert.Equal(1, replicaADeleted);
        Assert.Equal(0, replicaBDeleted);
        var remaining = db.ReadStoredKeyXml();
        Assert.All(remaining, xml => Assert.DoesNotContain("<masterKey", xml));
        Assert.Contains(remaining, xml => xml.StartsWith("<revocation"));
    }

    [Fact]
    public void RevokeUnencryptedKeys_LeavesEncryptedKeysActive()
    {
        using var db = new SharedSqliteDatabase();
        using var provider = BuildProvider(KeyA, db);
        var payload = provider.GetDataProtector("test").Protect("ticket");

        Assert.Equal(0, ProbateDataProtectionExtensions.RevokeUnencryptedKeys(provider));
        Assert.Equal(
            0,
            ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(provider)
        );
        Assert.Equal("ticket", provider.GetDataProtector("test").Unprotect(payload));
    }

    [Fact]
    public void InvalidEncryptionKey_WithLegacyKeys_FailsBeforeRevoking()
    {
        using var db = new SharedSqliteDatabase();
        string legacyPayload;
        using (var legacy = BuildLegacyProvider(db))
            legacyPayload = legacy.GetDataProtector("test").Protect("ticket");

        using (var misconfigured = BuildProvider("", db))
        {
            Assert.Throws<OptionsValidationException>(() =>
                ProbateDataProtectionExtensions.ValidatePersistedKeys(misconfigured)
            );
            Assert.Throws<OptionsValidationException>(() =>
                ProbateDataProtectionExtensions.RevokeUnencryptedKeys(misconfigured)
            );
            Assert.Throws<OptionsValidationException>(() =>
                ProbateDataProtectionExtensions.DeleteUnencryptedKeys<ProbateDbContext>(
                    misconfigured
                )
            );
        }

        using var legacyAgain = BuildLegacyProvider(db);
        Assert.Equal("ticket", legacyAgain.GetDataProtector("test").Unprotect(legacyPayload));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA==")] // 16 bytes
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 36 bytes
    public void AddProbateDataProtection_RejectsInvalidEncryptionKey(string encryptionKey)
    {
        using var db = new SharedSqliteDatabase();
        using var provider = BuildProvider(encryptionKey, db);

        Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value
        );
    }

    [Fact]
    public void AesGcmService_RejectsTamperedCiphertext()
    {
        using var aes = new AesGcmService(Convert.FromBase64String(KeyA));
        var encrypted = Convert.FromBase64String(aes.Encrypt("secret"));
        encrypted[^1] ^= 0x01;

        Assert.ThrowsAny<CryptographicException>(() =>
            aes.Decrypt(Convert.ToBase64String(encrypted))
        );
    }

    private static ServiceProvider BuildProvider(
        string encryptionKey,
        SharedSqliteDatabase db,
        IInterceptor? interceptor = null
    )
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["DataProtection:EncryptionKey"] = encryptionKey }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ProbateDbContext>(options =>
        {
            options.UseSqlite(db.ConnectionString);
            if (interceptor is not null)
                options.AddInterceptors(interceptor);
        });
        services.AddProbateDataProtection(configuration).PersistKeysToDbContext<ProbateDbContext>();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildLegacyProvider(SharedSqliteDatabase db)
    {
        // The configuration used before key encryption was enabled.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ProbateDbContext>(options => options.UseSqlite(db.ConnectionString));
        services
            .AddDataProtection()
            .SetApplicationName("probate")
            .PersistKeysToDbContext<ProbateDbContext>();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// A named in-memory SQLite database shared by every context that opens its connection string,
    /// so each replica uses its own connection against one relational store.
    /// </summary>
    private sealed class SharedSqliteDatabase : IDisposable
    {
        private readonly SqliteConnection _keepAlive;

        public SharedSqliteDatabase()
        {
            ConnectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            _keepAlive = new SqliteConnection(ConnectionString);
            _keepAlive.Open();
            using var context = CreateContext();
            context.Database.EnsureCreated();
        }

        public string ConnectionString { get; }

        public List<string> ReadStoredKeyXml()
        {
            using var context = CreateContext();
            return context.DataProtectionKeys.Select(key => key.Xml!).ToList();
        }

        private ProbateDbContext CreateContext() =>
            new(
                new DbContextOptionsBuilder<ProbateDbContext>().UseSqlite(ConnectionString).Options
            );

        public void Dispose() => _keepAlive.Dispose();
    }

    private sealed class BeforeDeleteInterceptor(Action beforeDelete) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            RunOnceBeforeDelete(command);
            return result;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            RunOnceBeforeDelete(command);
            return result;
        }

        private void RunOnceBeforeDelete(DbCommand command)
        {
            if (Ran || !command.CommandText.TrimStart().StartsWith("DELETE"))
                return;

            Ran = true;
            beforeDelete();
        }
    }
}
