using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentInstanceTrialConfiguration : IEntityTypeConfiguration<AgentInstanceTrial>
{
    public void Configure(EntityTypeBuilder<AgentInstanceTrial> builder)
    {
        builder.ToTable("agent_instance_trial");
        builder.HasKey(trial => trial.ExecutionRequestId);
        builder.Property(trial => trial.ExecutionRequestId).ValueGeneratedNever();
        builder.Property(trial => trial.Prompt).HasMaxLength(2000);
        builder.Property(trial => trial.RequestFingerprint).HasColumnName("request_fingerprint");
        builder.HasOne<AgentInstance>().WithMany()
            .HasForeignKey(trial => new { trial.TeamId, trial.AgentInstanceId })
            .HasPrincipalKey(instance => new { instance.TeamId, instance.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(trial => new { trial.TeamId, trial.AgentInstanceId, trial.CreatedAt, trial.ExecutionRequestId })
            .HasDatabaseName("ix_agent_instance_trial_reconnect");
    }
}
