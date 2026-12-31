using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CodeSpace.Core.Persistence.EntityConfigurations;

public class BoardGroupConfiguration : IEntityTypeConfiguration<BoardGroup>
{
    public void Configure(EntityTypeBuilder<BoardGroup> builder)
    {
        builder.HasKey(g => g.Id);
        builder.Property(g => g.Slug).HasMaxLength(64);
        builder.Property(g => g.Name).HasMaxLength(128);
    }
}

public class BoardConfiguration : IEntityTypeConfiguration<Board>
{
    public void Configure(EntityTypeBuilder<Board> builder)
    {
        builder.HasKey(b => b.Id);
        builder.HasOne(b => b.Group).WithMany().HasForeignKey(b => b.GroupId);
        builder.Property(b => b.Slug).HasMaxLength(64);
        builder.Property(b => b.Name).HasMaxLength(128);
        builder.Property(b => b.DefaultCompletionPolicy).HasConversion<string>().HasMaxLength(32);
    }
}

public class BoardCardConfiguration : IEntityTypeConfiguration<BoardCard>
{
    public void Configure(EntityTypeBuilder<BoardCard> builder)
    {
        builder.HasKey(c => c.Id);
        builder.HasOne(c => c.Board).WithMany().HasForeignKey(c => c.BoardId);
        builder.Property(c => c.Title).HasMaxLength(256);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(32);
        builder.Property(c => c.CompletionPolicy).HasConversion<string>().HasMaxLength(32);
        builder.Property(c => c.LabelsJson).HasColumnName("labels_jsonb").HasColumnType("jsonb");
        builder.Property(c => c.SourceType).HasMaxLength(64);
        builder.Property(c => c.SourceId).HasMaxLength(256);
        builder.Property(c => c.ProducedBranch).HasMaxLength(512);
        builder.Property(c => c.DispatchMode).HasMaxLength(32);
        builder.Property(c => c.DispatchSelectorJson).HasColumnName("dispatch_selector_jsonb").HasColumnType("jsonb");
        builder.Property(c => c.DispatchCommitSha).HasMaxLength(128);
        builder.Property(c => c.DispatchClosedReason).HasMaxLength(64);
        builder.Property(c => c.Xmin)
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }
}

public class BoardCardLeaseConfiguration : IEntityTypeConfiguration<BoardCardLease>
{
    public void Configure(EntityTypeBuilder<BoardCardLease> builder)
    {
        builder.HasKey(l => l.Id);
        builder.HasOne<BoardCard>().WithMany().HasForeignKey(l => l.CardId);
        builder.Property(l => l.AgentName).HasMaxLength(128);
        builder.Property(l => l.ClientInstanceId).HasMaxLength(128);
        builder.Property(l => l.LeaseTokenDigest).HasColumnName("lease_token_digest").HasMaxLength(64).IsFixedLength();
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(32);
        builder.Property(l => l.Xmin)
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }
}

public class BoardCardEventConfiguration : IEntityTypeConfiguration<BoardCardEvent>
{
    public void Configure(EntityTypeBuilder<BoardCardEvent> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Sequence).ValueGeneratedOnAdd();
        builder.Property(e => e.EventType).HasMaxLength(48);
        builder.Property(e => e.ActorType).HasConversion<string>().HasMaxLength(24);
        builder.Property(e => e.ActorNameSnapshot).HasMaxLength(128);
        builder.Property(e => e.PayloadJson).HasColumnName("payload_jsonb").HasColumnType("jsonb");
    }
}
