using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public sealed class AgentRunDispatchEventConfiguration : IEntityTypeConfiguration<AgentRunDispatchEvent>
{
    public void Configure(EntityTypeBuilder<AgentRunDispatchEvent> builder)
    {
        builder.ToTable("agent_run_dispatch_event");
        builder.HasKey(row => new { row.AgentRunId, row.EventSeq });
        builder.Property(row => row.AgentRunId).HasColumnName("agent_run_id");
        builder.Property(row => row.EventSeq).HasColumnName("event_seq");
        builder.Property(row => row.EventKind).HasColumnName("event_kind").HasMaxLength(32);
        builder.Property(row => row.ReportId).HasColumnName("report_id");
        builder.Property(row => row.PayloadJson).HasColumnName("payload_jsonb").HasColumnType("jsonb");
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(row => row.RequiresDelivery).HasColumnName("requires_delivery");
        builder.Property(row => row.DeliveredAt).HasColumnName("delivered_at");
        builder.HasOne<AgentRunDispatch>().WithMany().HasForeignKey(row => row.AgentRunId).OnDelete(DeleteBehavior.Restrict);
    }
}
