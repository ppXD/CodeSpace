using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentPoolConfiguration : IEntityTypeConfiguration<AgentPool>
{
    public void Configure(EntityTypeBuilder<AgentPool> builder)
    {
        builder.ToTable("agent_pool");
        builder.HasKey(p => p.Id);
        builder.HasAlternateKey(p => new { p.TeamId, p.Id }).HasName("ak_agent_pool_team_id");
        builder.Property(p => p.Name).HasMaxLength(128);
        builder.Property(p => p.Slug).HasMaxLength(128);
        builder.Property(p => p.Description).HasMaxLength(500);
        builder.Property(p => p.RoutingStrategy).HasMaxLength(32);
        builder.Property(p => p.DefaultSelectorJson).HasColumnName("default_selector_jsonb").HasColumnType("jsonb");
        builder.Property(p => p.Version).IsConcurrencyToken();
        builder.HasOne<Team>().WithMany().HasForeignKey(p => p.TeamId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(p => new { p.TeamId, p.Slug })
            .IsUnique()
            .HasFilter("deleted_date IS NULL")
            .HasDatabaseName("ux_agent_pool_team_slug");
        builder.HasIndex(p => p.TeamId)
            .HasFilter("deleted_date IS NULL")
            .HasDatabaseName("ix_agent_pool_team_active");
    }
}

public sealed class AgentPoolMemberConfiguration : IEntityTypeConfiguration<AgentPoolMember>
{
    public void Configure(EntityTypeBuilder<AgentPoolMember> builder)
    {
        builder.ToTable("agent_pool_member");
        builder.HasKey(m => new { m.PoolId, m.AgentInstanceId });
        builder.Property(m => m.Weight).HasDefaultValue(100);
        builder.Property(m => m.CreatedDate).HasDefaultValueSql("NOW()");
        builder.HasOne<AgentPool>().WithMany()
            .HasForeignKey(m => new { m.TeamId, m.PoolId })
            .HasPrincipalKey(p => new { p.TeamId, p.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AgentInstance>().WithMany()
            .HasForeignKey(m => new { m.TeamId, m.AgentInstanceId })
            .HasPrincipalKey(i => new { i.TeamId, i.Id })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(m => new { m.TeamId, m.AgentInstanceId })
            .HasDatabaseName("ix_agent_pool_member_instance");
    }
}
