using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstanceRepositoryGrantConfiguration : IEntityTypeConfiguration<AgentInstanceRepositoryGrant>
{
    public void Configure(EntityTypeBuilder<AgentInstanceRepositoryGrant> builder)
    {
        builder.ToTable("agent_instance_repository_grant");
        builder.HasKey(g => new { g.AgentInstanceId, g.RepositoryId });
        builder.Property(g => g.GrantedAt).HasDefaultValueSql("now()");
        builder.HasOne<AgentInstance>().WithMany().HasForeignKey(g => new { g.TeamId, g.AgentInstanceId })
            .HasPrincipalKey(i => new { i.TeamId, i.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Repository>().WithMany().HasForeignKey(g => new { g.TeamId, g.RepositoryId })
            .HasPrincipalKey(r => new { r.TeamId, r.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(g => g.GrantedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}
