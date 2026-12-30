using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ValuePulse.Backend.API.Services;
using ValuePulse.Backend.API.Services.WorkIq;
using ValuePulse.Backend.Models.DB;
using ValuePulse.Backend.Repository;
using Xunit;

namespace ValuePulse.Backend.IntegrationTests
{
    /// <summary>
    /// S12301: the Work file search and the people picker match what was typed literally (%, _ and \ are not wildcards).
    /// Runs the real service against a scratch database on the local Postgres (FACTORY_TEST_PG_* env vars,
    /// default 127.0.0.1:5433 postgres/postgres); the database is dropped at the end.
    /// </summary>
    public sealed class WorkIqSearchLikeEscapeTests : IAsyncLifetime
    {
        private const long Company = 10, Me = 1;

        private static string Part(string name, string fallback) => Environment.GetEnvironmentVariable($"FACTORY_TEST_PG_{name}") ?? fallback;
        private static string Conn(string db) =>
            $"Host={Part("HOST", "127.0.0.1")};Port={Part("PORT", "5433")};Username={Part("USER", "postgres")};Password={Part("PASSWORD", "postgres")};Database={db};Timeout=5";

        private readonly string _database = "factory_test_workiqlike_" + Guid.NewGuid().ToString("N");

        private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Conn(_database)).Options);

        private static WorkIqService Svc(AppDbContext db) =>
            new(db, null!, null!, new WorkIqIndexer(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkIqIndexer>.Instance));

        public async Task InitializeAsync()
        {
            await using (var admin = new NpgsqlConnection(Conn("postgres")))
            {
                await admin.OpenAsync();
                await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{_database}\"", admin);
                await cmd.ExecuteNonQueryAsync();
            }
            await using var db = NewDb();
            await db.Database.EnsureCreatedAsync();
            // referential checks are not what is tested here; keep the rows minimal
            await db.Database.ExecuteSqlRawAsync(
                "DO $$ DECLARE r record; BEGIN FOR r IN SELECT conname, conrelid::regclass AS t FROM pg_constraint WHERE contype = 'f' AND conrelid IN ('\"Users\"'::regclass, '\"WorkIqFiles\"'::regclass) LOOP EXECUTE 'ALTER TABLE ' || r.t || ' DROP CONSTRAINT \"' || r.conname || '\"'; END LOOP; END $$;");

            void File(string name) => db.WorkIqFiles.Add(new WorkIqFileDb
            {
                Id = Guid.NewGuid(), CompanyId = Company, OwnerUserId = Me, Name = name, Kind = "document", ContentType = "text/plain",
                StorageKey = "k", StorageProvider = "local", Version = 1,
            });
            File("factory-test a_b");
            File("factory-test axb");
            File("factory-test 50% off");
            File("factory-test 50x off");
            File(@"factory-test a\b");
            File("factory-test plain Report");

            void User(long id, string name, string email) => db.Users.Add(new UserDB { Id = id, CompanyId = Company, Name = name, Email = email, Status = "active", RoleId = 1, CreatedDate = DateTime.UtcNow });
            User(Me, "factory-test me", "me@example.com");
            User(2, "factory-test a_b", "ab1@example.com");
            User(3, "factory-test axb", "ab2@example.com");
            User(4, "factory-test plain", "first_last@example.com");
            User(5, "factory-test other", "firstxlast@example.com");
            User(6, "factory-test pct 50%", "pct@example.com");
            User(7, "factory-test pct 50x", "pctx@example.com");
            User(8, @"factory-test back\slash", "bs@example.com");
            await db.SaveChangesAsync();
        }

        public async Task DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(Conn("postgres"));
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task<List<string>> Files(string q)
        {
            await using var db = NewDb();
            return (await Svc(db).ListAsync(Company, Me, "files", null, q, CancellationToken.None)).Select(f => f.Name).OrderBy(x => x).ToList();
        }

        private async Task<List<string>> People(string? q)
        {
            await using var db = NewDb();
            return (await Svc(db).PeopleAsync(Company, Me, q, CancellationToken.None)).Select(p => p.Name).OrderBy(x => x).ToList();
        }

        [Fact] // A9
        public void Shared_helper_escapes_backslash_percent_and_underscore_and_trims()
        {
            LikePattern.Escape(@"a\b_c%d").Should().Be(@"a\\b\_c\%d");
            LikePattern.Contains("  a_b ").Should().Be(@"%a\_b%");
            LikePattern.EscapeChar.Should().Be("\\");
        }

        [Fact] // A1, A2
        public async Task File_search_underscore_matches_only_a_literal_underscore()
        {
            (await Files("_")).Should().Equal("factory-test a_b");
            (await Files("a_b")).Should().Equal("factory-test a_b");
        }

        [Fact] // A3
        public async Task File_search_percent_and_backslash_match_literally()
        {
            (await Files("%")).Should().Equal("factory-test 50% off");
            (await Files("50%")).Should().Equal("factory-test 50% off");
            (await Files(@"a\b")).Should().Equal(@"factory-test a\b");
        }

        [Fact] // A8
        public async Task File_search_ordinary_terms_and_odd_characters_still_work()
        {
            (await Files("  report ")).Should().Equal("factory-test plain Report");
            (await Files("it's")).Should().BeEmpty();
        }

        [Fact] // A4, A5
        public async Task People_underscore_matches_literally_in_name_and_email()
        {
            (await People("_")).Should().Equal("factory-test a_b", "factory-test plain");
            (await People("a_b")).Should().Equal("factory-test a_b");
            (await People("first_last")).Should().Equal("factory-test plain");
        }

        [Fact]
        public async Task People_percent_and_backslash_match_literally()
        {
            (await People("%")).Should().Equal("factory-test pct 50%");
            (await People(@"back\s")).Should().Equal(@"factory-test back\slash");
        }

        [Fact] // A8
        public async Task People_ordinary_terms_email_fragments_and_empty_search_behave_as_before()
        {
            (await People("PLAIN")).Should().Equal("factory-test plain");
            (await People("@example")).Should().HaveCount(7);
            (await People(null)).Should().HaveCount(7);
            (await People("o'brien")).Should().BeEmpty();
        }
    }
}
