using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public class AgentRunConfiguration : IEntityTypeConfiguration<AgentRun>
{
    public void Configure(EntityTypeBuilder<AgentRun> builder)
    {
        builder.HasKey(r => r.Id);
        builder.HasAlternateKey(r => new { r.TeamId, r.Id }).HasName("ak_agent_run_team_id");

        // Stored as its string name (matches WorkflowRun); 16 chars covers the longest value ("Succeeded"/"Cancelled").
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(r => r.AgentHostType).HasColumnName("agent_host_type").HasMaxLength(64).HasDefaultValue(AgentHostTypes.BuiltIn);
        builder.Property(r => r.AgentInstanceId).HasColumnName("agent_instance_id");
        builder.Property(r => r.AgentInstanceSnapshotJson).HasColumnName("agent_instance_snapshot_jsonb").HasColumnType("jsonb");
        builder.HasOne<AgentInstance>().WithMany()
            .HasForeignKey(r => new { r.TeamId, r.AgentInstanceId })
            .HasPrincipalKey(i => new { i.TeamId, i.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // D4 — the owning workflow cell's iteration key (matches workflow_run_node.iteration_key: TEXT NOT NULL
        // DEFAULT ''). Empty for a top-level / standalone / non-container run.
        builder.Property(r => r.IterationKey).HasColumnName("iteration_key");

        builder.Property(r => r.TaskJson).HasColumnName("task_jsonb").HasColumnType("jsonb");
        builder.Property(r => r.SealedTaskCiphertext).HasColumnName("sealed_task_ciphertext");
        builder.Property(r => r.ResultJson).HasColumnName("result_jsonb").HasColumnType("jsonb");

        // P3.1a — the harness-native CLI session/thread id, promoted from result_jsonb so the rerun CONTINUE lookup
        // is a column read. Nullable (a pre-session CLI / in-flight run has none).
        builder.Property(r => r.SessionId).HasColumnName("session_id");

        // 3c (migration 0234) — the mid-run session-transcript checkpoint. Nullable with no default: the column is
        // metadata-only on this hot table, and NULL is the escape an older binary and every pre-3c run reads as
        // "no checkpoint, cold start".
        builder.Property(r => r.SessionTranscriptCheckpointArtifactId).HasColumnName("session_transcript_checkpoint_artifact_id");
        builder.Property(r => r.SessionTranscriptCheckpointAt).HasColumnName("session_transcript_checkpoint_at");
        builder.Property(r => r.ResumedFromAgentRunId).HasColumnName("resumed_from_agent_run_id");

        builder.Property(r => r.RunnerHandleJson).HasColumnName("runner_handle").HasColumnType("jsonb");
        builder.Property(r => r.SpoolCleanupAttempts).HasColumnName("spool_cleanup_attempts");
        builder.Property(r => r.SpoolCleanupLastAttemptAt).HasColumnName("spool_cleanup_last_attempt_at");
        builder.Property(r => r.SpoolCleanupNextAttemptAt).HasColumnName("spool_cleanup_next_attempt_at");
        builder.Property(r => r.SpoolCleanupLastErrorCode).HasColumnName("spool_cleanup_last_error_code").HasMaxLength(64);

        // The launch-stamped confinement posture (migration 0194). Nullable: a run from before the stamp, or a
        // runner that records none.
        builder.Property(r => r.SandboxConfinementJson).HasColumnName("sandbox_confinement").HasColumnType("jsonb");
        builder.Property(r => r.OwnerId).HasColumnName("owner_id");
        builder.Property(r => r.ReattachReservationId).HasColumnName("reattach_reservation_id");
        builder.Property(r => r.FenceEpoch).HasColumnName("fence_epoch");
        builder.Property(r => r.LeaseExpiresAt).HasColumnName("lease_expires_at");
        builder.Property(r => r.ReattachAttempts).HasColumnName("reattach_attempts");

        // Npgsql xmin concurrency token — see WorkflowRunConfiguration for the rationale.
        builder.Property(r => r.Xmin)
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }
}
