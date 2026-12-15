using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstanceCredentialConfiguration : IEntityTypeConfiguration<AgentInstanceCredential>
{
    public void Configure(EntityTypeBuilder<AgentInstanceCredential> builder)
    {
        builder.ToTable("agent_instance_credential");
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => c.TokenDigest).IsUnique();
        builder.HasOne<AgentInstance>().WithMany().HasForeignKey(c => new { c.TeamId, c.AgentInstanceId })
            .HasPrincipalKey(i => new { i.TeamId, i.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
