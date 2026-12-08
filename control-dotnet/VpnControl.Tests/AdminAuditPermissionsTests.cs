using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using VpnControl.Data;
using Xunit;

namespace VpnControl.Tests;

public sealed class AdminAuditPermissionsTests
{
    [Fact]
    public async Task RuntimeCanAppendAndReviewerCanReadWhileAuditRowsRemainImmutable()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ControlDbContext>().UseNpgsql(connection).Options;
        await using var db = new ControlDbContext(options);
        await db.Database.MigrateAsync();

        await ExecuteAsync("""
            CREATE ROLE audit_fixture_runtime;
            CREATE ROLE audit_fixture_reviewer;
            GRANT INSERT ON public.admin_audit TO audit_fixture_runtime;
            GRANT SELECT ON public.admin_audit TO audit_fixture_reviewer;
            SET ROLE audit_fixture_runtime;
            """);

        db.AdminAudit.Add(new AdminAuditRow
        {
            Id = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Operation = "session_revoke",
            Outcome = "committed",
            Reason = "revocation_pending"
        });
        await db.SaveChangesAsync();
        await AssertDeniedAsync("SELECT id FROM public.admin_audit");

        await ExecuteAsync("SET ROLE audit_fixture_reviewer");
        Assert.Equal(1, await db.AdminAudit.CountAsync());
        await AssertDeniedAsync("INSERT INTO public.admin_audit DEFAULT VALUES");

        await ExecuteAsync("""
            RESET ROLE;
            GRANT UPDATE, DELETE, TRUNCATE ON public.admin_audit TO audit_fixture_reviewer;
            SET ROLE audit_fixture_reviewer;
            """);
        await AssertDeniedAsync("UPDATE public.admin_audit SET outcome = 'denied'");
        await AssertDeniedAsync("DELETE FROM public.admin_audit");
        await AssertDeniedAsync("TRUNCATE public.admin_audit");
        Assert.Equal("committed", (await db.AdminAudit.AsNoTracking().SingleAsync()).Outcome);

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        async Task AssertDeniedAsync(string sql)
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }
}
