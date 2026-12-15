using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstanceLabelConfiguration : IEntityTypeConfiguration<AgentInstanceLabel>
{
    public void Configure(EntityTypeBuilder<AgentInstanceLabel> builder)
    {
        builder.ToTable("agent_instance_label");
        builder.HasKey(l => new { l.TeamId, l.AgentInstanceId, l.LabelKey });
        builder.HasOne<AgentInstance>().WithMany().HasForeignKey(l => new { l.TeamId, l.AgentInstanceId })
            .HasPrincipalKey(i => new { i.TeamId, i.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
