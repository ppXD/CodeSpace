using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentDispatchBoardReceiptConfiguration : IEntityTypeConfiguration<AgentDispatchBoardReceipt>
{
    public void Configure(EntityTypeBuilder<AgentDispatchBoardReceipt> builder)
    {
        builder.ToTable("agent_dispatch_board_receipt", table =>
        {
            table.HasCheckConstraint("ck_agent_dispatch_board_receipt_event_seq", "event_seq > 0");
            table.HasCheckConstraint("ck_agent_dispatch_board_receipt_outcome", "btrim(outcome) <> ''");
        });
        builder.HasKey(row => new { row.AgentRunId, row.EventSeq });
        builder.Property(row => row.AgentRunId).HasColumnName("agent_run_id").ValueGeneratedNever();
        builder.Property(row => row.EventSeq).HasColumnName("event_seq").ValueGeneratedNever();
        builder.Property(row => row.ReceivedAt).HasColumnName("received_at").HasDefaultValueSql("NOW()");
        builder.Property(row => row.Outcome).HasColumnName("outcome").HasMaxLength(64);
        builder.HasOne<AgentRunDispatch>().WithMany().HasForeignKey(row => row.AgentRunId).OnDelete(DeleteBehavior.Restrict);
    }
}
