using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentDispatchRequestConfiguration : IEntityTypeConfiguration<AgentDispatchRequest>
{
    public void Configure(EntityTypeBuilder<AgentDispatchRequest> builder)
    {
        builder.ToTable("agent_dispatch_request");
        builder.HasKey(row => row.ExecutionRequestId);
        builder.Property(row => row.ExecutionRequestId).HasColumnName("execution_request_id").ValueGeneratedNever();
        builder.Property(row => row.TeamId).HasColumnName("team_id");
        builder.Property(row => row.SourceKind).HasColumnName("source_kind").HasMaxLength(32);
        builder.Property(row => row.SourceId).HasColumnName("source_id");
        builder.Property(row => row.BoardId).HasColumnName("board_id");
        builder.Property(row => row.RequestFingerprint).HasColumnName("request_fingerprint");
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.HasIndex(row => new { row.TeamId, row.SourceKind, row.SourceId, row.CreatedAt })
            .HasDatabaseName("ix_agent_dispatch_request_source");
    }
}

public sealed class AgentDispatchBoardAssignmentConfiguration : IEntityTypeConfiguration<AgentDispatchBoardAssignment>
{
    public void Configure(EntityTypeBuilder<AgentDispatchBoardAssignment> builder)
    {
        builder.ToTable("agent_dispatch_board_assignment");
        builder.HasKey(row => row.ExecutionRequestId);
        builder.Property(row => row.ExecutionRequestId).HasColumnName("execution_request_id").ValueGeneratedNever();
        builder.Property(row => row.TeamId).HasColumnName("team_id");
        builder.Property(row => row.BoardId).HasColumnName("board_id");
        builder.Property(row => row.CardId).HasColumnName("card_id");
        builder.Property(row => row.AssignmentRevision).HasColumnName("assignment_revision");
        builder.Property(row => row.DispatchMode).HasColumnName("dispatch_mode").HasMaxLength(32);
        builder.Property(row => row.TargetAssigneeUserId).HasColumnName("target_assignee_user_id");
        builder.Property(row => row.TargetAgentInstanceId).HasColumnName("target_agent_instance_id");
        builder.Property(row => row.TargetAgentPoolId).HasColumnName("target_agent_pool_id");
        builder.Property(row => row.DispatchSelectorJson).HasColumnName("dispatch_selector_jsonb").HasColumnType("jsonb");
        builder.Property(row => row.DispatchDeadlineAt).HasColumnName("dispatch_deadline_at");
        builder.Property(row => row.CommitSha).HasColumnName("commit_sha").HasMaxLength(128);
        builder.Property(row => row.AcceptanceCriteria).HasColumnName("acceptance_criteria");
        builder.Property(row => row.CurrentAgentRunId).HasColumnName("current_agent_run_id");
        builder.Property(row => row.ClosedAt).HasColumnName("closed_at");
        builder.Property(row => row.CloseReason).HasColumnName("close_reason").HasMaxLength(64);
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(row => row.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
        builder.HasOne<AgentInstance>().WithMany()
            .HasForeignKey(row => row.TargetAgentInstanceId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<AgentPool>().WithMany()
            .HasForeignKey(row => new { row.TeamId, row.TargetAgentPoolId })
            .HasPrincipalKey(p => new { p.TeamId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(row => new { row.TeamId, row.CardId, row.AssignmentRevision }).IsUnique()
            .HasDatabaseName("ak_agent_dispatch_board_revision");
    }
}
