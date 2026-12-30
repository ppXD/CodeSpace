using System.Text.Json;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class AgentInstanceReportedCapabilitiesTests
{
    [Fact]
    public void TryNormalizeMappedRepositoryIds_preserves_null_and_empty_array()
    {
        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(null, out var omitted).ShouldBeTrue();
        omitted.ShouldBeNull();

        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds([], out var cleared).ShouldBeTrue();
        cleared.ShouldNotBeNull();
        cleared.ShouldBeEmpty();
    }

    [Fact]
    public void TryNormalizeMappedRepositoryIds_deduplicates_and_sorts_ascending()
    {
        var first = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var second = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var third = Guid.Parse("00000000-0000-0000-0000-000000000003");

        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(
            [third, first, second, first, third], out var normalized).ShouldBeTrue();
        normalized.ShouldBe([first, second, third]);
    }

    [Fact]
    public void TryNormalizeMappedRepositoryIds_rejects_empty_guid_and_more_than_500_items()
    {
        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds([Guid.NewGuid(), Guid.Empty], out var withEmpty)
            .ShouldBeFalse();
        withEmpty.ShouldBeNull();

        var overLimit = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray();
        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(overLimit, out var tooMany)
            .ShouldBeFalse();
        tooMany.ShouldBeNull();

        var duplicateId = Guid.NewGuid();
        var overLimitWithDuplicates = Enumerable.Repeat(duplicateId, 501).ToArray();
        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(overLimitWithDuplicates, out var tooManyDupes)
            .ShouldBeFalse();
        tooManyDupes.ShouldBeNull();

        var exactLimit = Enumerable.Range(0, 500).Select(_ => Guid.NewGuid()).ToArray();
        AgentInstanceProfileMetadata.TryNormalizeMappedRepositoryIds(exactLimit, out var accepted)
            .ShouldBeTrue();
        accepted.ShouldNotBeNull();
        accepted.Count.ShouldBe(500);
    }

    [Fact]
    public void SerializeReportedCapabilities_writes_normalized_ids_and_reported_at_and_round_trips()
    {
        var first = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var second = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var reportedAt = new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.FromHours(8));

        var clearedJson = AgentInstanceProfileMetadata.SerializeReportedCapabilities([], reportedAt);
        using (var doc = JsonDocument.Parse(clearedJson))
        {
            doc.RootElement.GetProperty("mappedRepositoryIds").GetArrayLength().ShouldBe(0);
            doc.RootElement.GetProperty("reportedAt").GetDateTimeOffset().ShouldBe(reportedAt.ToUniversalTime());
        }
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds(clearedJson).ShouldNotBeNull().ShouldBeEmpty();

        var populatedJson = AgentInstanceProfileMetadata.SerializeReportedCapabilities([second, first, second], reportedAt);
        using (var doc = JsonDocument.Parse(populatedJson))
        {
            doc.RootElement.GetProperty("mappedRepositoryIds").EnumerateArray()
                .Select(x => x.GetGuid()).ToArray().ShouldBe([first, second]);
            doc.RootElement.GetProperty("reportedAt").GetDateTimeOffset().ShouldBe(reportedAt.ToUniversalTime());
        }
        var parsed = AgentInstanceProfileMetadata.ParseMappedRepositoryIds(populatedJson);
        parsed.ShouldNotBeNull();
        parsed.Order().ToArray().ShouldBe([first, second]);

        Should.Throw<AgentInstanceException>(() =>
            AgentInstanceProfileMetadata.SerializeReportedCapabilities([Guid.Empty], reportedAt));
    }

    [Fact]
    public void ParseMappedRepositoryIds_distinguishes_unreported_from_explicit_empty_and_caps_at_500()
    {
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds(null).ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("   ").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("{}").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("{invalid").ShouldBeNull();
        AgentInstanceProfileMetadata.ParseMappedRepositoryIds("""{"other":[]}""").ShouldBeNull();

        var empty = AgentInstanceProfileMetadata.ParseMappedRepositoryIds("""{"mappedRepositoryIds":[]}""");
        empty.ShouldNotBeNull();
        empty.ShouldBeEmpty();

        var overLimit = Enumerable.Range(0, 505).Select(_ => Guid.NewGuid()).ToArray();
        var capped = AgentInstanceProfileMetadata.ParseMappedRepositoryIds(
            JsonSerializer.Serialize(new { mappedRepositoryIds = overLimit }));
        capped.ShouldNotBeNull();
        capped.Count.ShouldBe(AgentInstanceProfileMetadata.MaxMappedRepositoryIds);
    }

    [Fact]
    public void HeartbeatNotice_and_record_preserve_three_state_mapped_repository_ids()
    {
        var omitted = JsonSerializer.Deserialize<HeartbeatNotice>("{}", WsEnvelope.JsonOptions).ShouldNotBeNull();
        omitted.MappedRepositoryIds.ShouldBeNull();

        var cleared = JsonSerializer.Deserialize<HeartbeatNotice>(
            """{"mappedRepositoryIds":[]}""", WsEnvelope.JsonOptions).ShouldNotBeNull();
        cleared.MappedRepositoryIds.ShouldNotBeNull();
        cleared.MappedRepositoryIds.ShouldBeEmpty();

        var repoId = Guid.NewGuid();
        var populated = JsonSerializer.Deserialize<HeartbeatNotice>(
            $$$"""{"mappedRepositoryIds":["{{{repoId}}}"]}""", WsEnvelope.JsonOptions).ShouldNotBeNull();
        populated.MappedRepositoryIds.ShouldBe([repoId]);

        var record = new AgentInstanceHeartbeatRecord(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Mac", [repoId]);
        record.MappedRepositoryIds.ShouldBe([repoId]);
    }
}
