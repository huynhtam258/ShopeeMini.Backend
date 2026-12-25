using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ShopeeMini.Domain.Entities;

namespace ShopeeMini.Infrastructure.Persistence.Configurations;

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("Users");
        builder.HasKey(u => u.Id);
        // citext keeps email lookups and the unique index case-insensitive, matching the old
        // MySQL *_ci collation behaviour (PostgreSQL text comparison is case-sensitive).
        // Length (256) is enforced by the validator since citext has no length modifier.
        builder.Property(u => u.Email).IsRequired().HasColumnType("citext");
        builder.HasIndex(u => u.Email).IsUnique();
        // Null với user tạo qua Cognito (Cognito giữ mật khẩu, backend không có).
        builder.Property(u => u.PasswordHash);
        builder.Property(u => u.CognitoSub).HasMaxLength(64);
        builder.HasIndex(u => u.CognitoSub).IsUnique().HasFilter("\"CognitoSub\" IS NOT NULL");
        builder.Property(u => u.FullName).IsRequired().HasMaxLength(200);
        builder.Property(u => u.Phone).HasMaxLength(20);
        builder.Property(u => u.Role).HasConversion<string>().HasMaxLength(20);
    }
}

public class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");
        builder.HasKey(rt => rt.Id);
        builder.Property(rt => rt.Token).IsRequired().HasMaxLength(512);
        builder.HasIndex(rt => rt.Token).IsUnique();
        builder.Property(rt => rt.CreatedByIp).HasMaxLength(64);

        builder.HasOne(rt => rt.User)
            .WithMany(u => u.RefreshTokens)
            .HasForeignKey(rt => rt.UserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
