using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace RepoVouch.Infrastructure.Data;

public class RepoVouchDbContext(DbContextOptions<RepoVouchDbContext> options) : DbContext(options)
{
    public DbSet<RepositoryRecord> Repositories => Set<RepositoryRecord>();
    public DbSet<RefPointerRecord> RefPointers => Set<RefPointerRecord>();
    public DbSet<ReportRecord> Reports => Set<ReportRecord>();
    public DbSet<ModelReviewRecord> ModelReviews => Set<ModelReviewRecord>();
    public DbSet<CheckRequestRecord> CheckRequests => Set<CheckRequestRecord>();
    public DbSet<ApiTokenRecord> ApiTokens => Set<ApiTokenRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<RepositoryRecord>(e =>
        {
            e.ToTable("repositories");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.HostKey, x.OwnerKey, x.NameKey }).IsUnique();
            e.Ignore(x => x.Identity);
        });

        b.Entity<RefPointerRecord>(e =>
        {
            e.ToTable("ref_pointers");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>();
            e.HasIndex(x => new { x.RepositoryId, x.Type, x.Name }).IsUnique();
            e.HasIndex(x => new { x.RepositoryId, x.CommitSha });
        });

        b.Entity<ReportRecord>(e =>
        {
            e.ToTable("reports");
            e.HasKey(x => x.Id);
            e.Property(x => x.Verdict).HasConversion<string>();
            e.Property(x => x.Coverage).HasConversion<string>();
            e.HasIndex(x => new { x.RepositoryId, x.CommitSha, x.CompletedAt });
            e.HasIndex(x => new { x.CompletedAt, x.Id });
            e.HasIndex(x => new { x.RepositoryId, x.CompletedAt });
        });

        b.Entity<ModelReviewRecord>(e =>
        {
            e.ToTable("model_reviews");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.Verdict).HasConversion<string>();
            e.Property(x => x.Coverage).HasConversion<string>();
            e.HasIndex(x => new { x.RepositoryId, x.CommitSha, x.ModelId });
            e.HasIndex(x => new { x.RepositoryId, x.FinishedAt, x.Id });
            e.HasIndex(x => x.CheckRequestId);
        });

        b.Entity<CheckRequestRecord>(e =>
        {
            e.ToTable("check_requests");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.RefType).HasConversion<string>();
            e.Property(x => x.RequesterKind).HasConversion<string>();
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.RepositoryId, x.RefType, x.RefName, x.Status });
        });

        b.Entity<ApiTokenRecord>(e =>
        {
            e.ToTable("api_tokens");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SecretHash).IsUnique();
            e.HasIndex(x => new { x.CreatedAt, x.Id });
            e.Ignore(x => x.ScopeList);
        });

        if (Database.IsSqlite())
        {
            // SQLite returns DateTime with Kind=Unspecified; all stored times are UTC.
            var utc = new ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            var utcNullable = new ValueConverter<DateTime?, DateTime?>(v => v, v => v == null ? null : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
            foreach (var entity in b.Model.GetEntityTypes())
            {
                foreach (var p in entity.GetProperties())
                {
                    if (p.ClrType == typeof(DateTime)) p.SetValueConverter(utc);
                    else if (p.ClrType == typeof(DateTime?)) p.SetValueConverter(utcNullable);
                }
            }
        }
    }
}

/// <summary>Design-time factory used by <c>dotnet ef migrations</c> (PostgreSQL is the reference provider).</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<RepoVouchDbContext>
{
    public RepoVouchDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<RepoVouchDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("REPOVOUCH_DB_CONNECTION") ?? "Host=localhost;Database=repovouch;Username=repovouch;Password=repovouch")
            .Options;
        return new RepoVouchDbContext(options);
    }
}
