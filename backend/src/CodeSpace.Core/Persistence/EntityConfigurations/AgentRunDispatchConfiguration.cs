using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentRunDispatchConfiguration : IEntityTypeConfiguration<AgentRunDispatch>
{
    public void Configure(EntityTypeBuilder<AgentRunDispatch> builder)
    {
        builder.ToTable("agent_run_dispatch");
        builder.HasKey(row => row.AgentRunId);
        builder.Property(row => row.AgentRunId).HasColumnName("agent_run_id").ValueGeneratedNever();
        builder.Property(row => row.TeamId).HasColumnName("team_id");
        builder.Property(row => row.AgentHostType).HasColumnName("agent_host_type").HasMaxLength(64);
        builder.Property(row => row.AgentInstanceId).HasColumnName("agent_instance_id");
        builder.Property(row => row.SourceKind).HasColumnName("source_kind").HasMaxLength(32);
        builder.Property(row => row.SourceId).HasColumnName("source_id");
        builder.Property(row => row.BoardId).HasColumnName("board_id");
        builder.Property(row => row.ExecutionRequestId).HasColumnName("execution_request_id");
        builder.Property(row => row.RetryOfAgentRunId).HasColumnName("retry_of_agent_run_id");
        builder.Property(row => row.AssignmentRevision).HasColumnName("assignment_revision");
        builder.Property(row => row.RequestFingerprint).HasColumnName("request_fingerprint");
        builder.Property(row => row.DispatchState).HasColumnName("dispatch_state").HasMaxLength(32);
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(row => row.DispatchDeadlineAt).HasColumnName("dispatch_deadline_at");
        builder.Property(row => row.LeaseGeneration).HasColumnName("lease_generation");
        builder.Property(row => row.LeaseId).HasColumnName("lease_id");
        builder.Property(row => row.ClaimRequestId).HasColumnName("claim_request_id");
        builder.Property(row => row.LeaseExpiresAt).HasColumnName("lease_expires_at");
        builder.Property(row => row.StartGrantedAt).HasColumnName("start_granted_at");
        builder.Property(row => row.ExternalSessionRef).HasColumnName("external_session_ref");
        builder.Property(row => row.CancelRequestedAt).HasColumnName("cancel_requested_at");
        builder.HasOne<AgentRun>().WithOne().HasForeignKey<AgentRunDispatch>(row => row.AgentRunId).OnDelete(DeleteBehavior.Restrict);
    }
}
