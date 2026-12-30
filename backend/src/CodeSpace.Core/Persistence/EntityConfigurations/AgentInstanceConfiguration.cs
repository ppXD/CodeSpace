using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstanceConfiguration : IEntityTypeConfiguration<AgentInstance>
{
    public void Configure(EntityTypeBuilder<AgentInstance> builder)
    {
        builder.ToTable("agent_instance");
        builder.HasKey(i => i.Id);
        builder.HasAlternateKey(i => new { i.TeamId, i.Id }).HasName("ak_agent_instance_team_id");
        builder.Property(i => i.DisplayName).HasMaxLength(128);
        builder.Property(i => i.Description).HasMaxLength(500);
        builder.Property(i => i.HostDeviceKey).HasMaxLength(128);
        builder.Property(i => i.AgentHostType).HasMaxLength(64);
        builder.Property(i => i.Os).HasMaxLength(32);
        builder.Property(i => i.Harness).HasMaxLength(64);
        builder.Property(i => i.Model).HasMaxLength(128);
        builder.Property(i => i.HostAppName).HasMaxLength(128);
        builder.Property(i => i.MaxConcurrentRuns).HasDefaultValue(1);
        builder.Property(i => i.DispatchScope).HasMaxLength(32).HasDefaultValue(AgentInstanceDispatchScopes.OwnerAssignedOnly);
        builder.Property(i => i.SourceOrigin).HasMaxLength(32).HasDefaultValue(AgentInstanceSourceOrigins.Manual);
        builder.Property(i => i.ProfileSummaryJson).HasColumnName("profile_summary_jsonb").HasColumnType("jsonb");
        builder.Property(i => i.DriverConfigJson).HasColumnName("driver_config_jsonb").HasColumnType("jsonb");
        builder.Property(i => i.Version).IsConcurrencyToken();
        builder.HasOne<Team>().WithMany().HasForeignKey(i => i.TeamId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
    }
}
