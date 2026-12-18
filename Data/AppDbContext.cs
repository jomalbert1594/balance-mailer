using BalanceEmailer.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace BalanceEmailer.Data;

/// <summary>
/// EF Core database context for SOA statements and partner resend tracking.
/// </summary>
public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<SoaHeader> SoaHeaders => Set<SoaHeader>();
    public DbSet<SoaItem> SoaItems => Set<SoaItem>();
    public DbSet<BusinessPartnerIndex> BusinessPartnerIndices => Set<BusinessPartnerIndex>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<SoaHeader>(entity =>
        {
            entity.ToTable("SOAHeaders");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.DatabaseName).HasMaxLength(128).IsRequired();
            entity.Property(x => x.CompanyName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.CompanyAddress).HasMaxLength(512).IsRequired();
            entity.Property(x => x.BankAccountName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.BankAccountNumber).HasMaxLength(128).IsRequired();
            entity.Property(x => x.BankAddress).HasMaxLength(512).IsRequired();
            entity.Property(x => x.BankName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.SoaType).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CardCode).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CustomerName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.CustomerAddress).HasMaxLength(512).IsRequired();
            entity.Property(x => x.CustomerContactNo).HasMaxLength(128).IsRequired();
            entity.Property(x => x.CustomerEmail).HasMaxLength(256).IsRequired();
            entity.Property(x => x.TotalDue).HasPrecision(18, 2);
            entity.Property(x => x.TotalBalance).HasPrecision(18, 2);
            entity.Property(x => x.Status).HasMaxLength(32).IsRequired();
            entity.Property(x => x.LastError).HasMaxLength(2000);

            entity.HasIndex(x => new { x.Status, x.DatabaseName, x.Id });
            entity.HasIndex(x => new { x.Status, x.Id });
            entity.HasIndex(x => new { x.DatabaseName, x.CardCode })
                .IsUnique()
                .HasFilter("\"Status\" IN ('Compiled', 'Rendered')");

            entity.HasMany(x => x.Items)
                .WithOne(x => x.Header)
                .HasForeignKey(x => x.SoaHeaderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SoaItem>(entity =>
        {
            entity.ToTable("SOAItems");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.OrderNo).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(64).IsRequired();
            entity.Property(x => x.TotalAmount).HasPrecision(18, 2);
            entity.Property(x => x.Balance).HasPrecision(18, 2);

            entity.HasIndex(x => x.SoaHeaderId);
        });

        modelBuilder.Entity<BusinessPartnerIndex>(entity =>
        {
            entity.ToTable("BusinessPartnerIndices");
            entity.HasKey(x => new { x.CardCode, x.DatabaseName });

            entity.Property(x => x.CardCode).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DatabaseName).HasMaxLength(128).IsRequired();
        });
    }
}
