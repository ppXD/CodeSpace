using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstancePresenceConfiguration : IEntityTypeConfiguration<AgentInstancePresence>
{
    public void Configure(EntityTypeBuilder<AgentInstancePresence> builder)
    {
        builder.ToTable("agent_instance_presence");
        builder.HasKey(p => p.AgentInstanceId);
        builder.Property(p => p.AgentInstanceId).ValueGeneratedNever();
        builder.Property(p => p.DeviceLabel).HasMaxLength(128);
        builder.Property(p => p.ReportedCapabilitiesJson).HasColumnName("reported_capabilities_jsonb").HasColumnType("jsonb");
        builder.HasOne<AgentInstance>().WithOne()
            .HasForeignKey<AgentInstancePresence>(p => new { p.TeamId, p.AgentInstanceId })
            .HasPrincipalKey<AgentInstance>(i => new { i.TeamId, i.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
