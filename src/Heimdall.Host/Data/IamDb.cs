using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Host.Data;

public sealed class IamUser : IdentityUser<Guid>
{
    public bool Disabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuditRecord
{
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public Guid? Actor { get; set; }
    public string Operation { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string CorrelationId { get; set; } = "";
}

public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
}

public sealed class Membership
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = "member";
}

public sealed class IamDb(DbContextOptions<IamDb> options)
    : IdentityDbContext<IamUser, IdentityRole<Guid>, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;
    public DbSet<AuditRecord> Audit => Set<AuditRecord>();
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Membership> Memberships => Set<Membership>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<IamUser>().HasIndex(x => x.NormalizedEmail).IsUnique();
        builder.Entity<Tenant>().Property(x => x.Name).HasMaxLength(120).IsRequired();
        builder.Entity<Membership>().HasKey(x => new { x.TenantId, x.UserId });
        builder.Entity<Membership>().HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId);
        builder.Entity<Membership>().HasOne<IamUser>().WithMany().HasForeignKey(x => x.UserId);
        builder.Entity<Membership>().Property(x => x.Role).HasMaxLength(64);
        builder.Entity<AuditRecord>().HasIndex(x => x.Timestamp);
        builder.Entity<AuditRecord>().Property(x => x.Operation).HasMaxLength(96);
        builder.Entity<AuditRecord>().Property(x => x.Resource).HasMaxLength(128);
        builder.Entity<AuditRecord>().Property(x => x.Outcome).HasMaxLength(32);
        builder.Entity<AuditRecord>().Property(x => x.CorrelationId).HasMaxLength(128);
    }
    private void ProtectAudit()
    {
        if (ChangeTracker.Entries<AuditRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit records are append-only.");
    }
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ProtectAudit();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ProtectAudit();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}
