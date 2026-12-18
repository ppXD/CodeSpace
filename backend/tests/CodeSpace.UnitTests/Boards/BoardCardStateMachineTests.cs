using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.UnitTests.Boards;

[Trait("Category", "Unit")]
public class BoardCardStateMachineTests
{
    [Theory]
    [InlineData(BoardCompletionPolicy.OnDelivery, BoardCardStatus.Done)]
    [InlineData(BoardCompletionPolicy.ExternalConfirm, BoardCardStatus.PendingReview)]
    public void ResolveStatusOnDelivery_respects_completion_policy(BoardCompletionPolicy policy, BoardCardStatus expected)
    {
        BoardCardStateMachine.ResolveStatusOnDelivery(policy).ShouldBe(expected);
    }

    [Fact]
    public void Done_card_receiving_Done_again_is_idempotent_no_op()
    {
        var decision = BoardCardStateMachine.EvaluateManualOrWorkflowTransition(
            BoardCardStatus.Done,
            DateTimeOffset.UtcNow,
            BoardCardStatus.Done);

        decision.Kind.ShouldBe(StatusTransitionKind.AlreadyCompletedNoOp);
    }

    [Fact]
    public void Done_card_cannot_reopen_to_active_status()
    {
        var decision = BoardCardStateMachine.EvaluateManualOrWorkflowTransition(
            BoardCardStatus.Done,
            DateTimeOffset.UtcNow,
            BoardCardStatus.PendingReview);

        decision.Kind.ShouldBe(StatusTransitionKind.Rejected);
    }

    [Theory]
    [InlineData(new[] { "frontend" }, new[] { "frontend", "backend" }, true)]
    [InlineData(new[] { "frontend", "backend" }, new[] { "frontend" }, false)]
    [InlineData(new string[0], new[] { "frontend" }, true)]
    [InlineData(new[] { "frontend" }, new string[0], false)]
    public void LabelsMatchAgent_checks_subset_inclusion(string[] cardLabels, string[] agentLabels, bool expected)
    {
        BoardCardStateMachine.LabelsMatchAgent(cardLabels, agentLabels).ShouldBe(expected);
    }

    [Theory]
    [InlineData(BoardCardStatus.PendingDispatch, false, BoardCardWaitCondition.Delivered, false)]
    [InlineData(BoardCardStatus.InProgress, false, BoardCardWaitCondition.Delivered, false)]
    [InlineData(BoardCardStatus.PendingReview, true, BoardCardWaitCondition.Delivered, true)]
    [InlineData(BoardCardStatus.Done, true, BoardCardWaitCondition.Delivered, true)]
    [InlineData(BoardCardStatus.PendingReview, true, BoardCardWaitCondition.Done, false)]
    [InlineData(BoardCardStatus.Done, true, BoardCardWaitCondition.Done, true)]
    public void SatisfiesWaitCondition_matches_card_lifecycle(
        BoardCardStatus status,
        bool hasDeliveredAt,
        BoardCardWaitCondition condition,
        bool expected)
    {
        var deliveredAt = hasDeliveredAt ? DateTimeOffset.UtcNow : (DateTimeOffset?)null;
        BoardCardStateMachine.SatisfiesWaitCondition(status, deliveredAt, condition).ShouldBe(expected);
    }

    [Fact]
    public void NormalizeLabels_trims_lowercases_deduplicates_and_sorts_canonically()
    {
        var normalized = BoardCardStateMachine.NormalizeLabels([" Frontend ", "backend", "FRONTEND", "", "   ", "api", "backend"]);

        normalized.ShouldBe(["api", "backend", "frontend"]);
        BoardCardStateMachine.SerializeLabels(["frontend", "backend"])
            .ShouldBe(BoardCardStateMachine.SerializeLabels(["backend", "frontend"]));
    }

    [Fact]
    public void NormalizeLabels_sorts_by_unicode_code_point_order_matching_utf8_c_collation()
    {
        // U+E000 (private use) and U+FF01 ('！') sort AFTER U+1F680 ('🚀') under UTF-16 StringComparer.Ordinal
        // because surrogate pairs start at 0xD800..0xDBFF, whereas PostgreSQL UTF-8 COLLATE "C" sorts by
        // Unicode code point (0x0061 < 0xE000 < 0xFF01 < 0x1F680).
        var normalized = BoardCardStateMachine.NormalizeLabels(["🚀", "！", "a", "\uE000"]);

        normalized.ShouldBe(["a", "\uE000", "！", "🚀"]);

        // 64-code-point truncation must not split a supplementary surrogate pair.
        var emojiLabel = string.Concat(Enumerable.Repeat("🚀", 70));
        var truncated = BoardCardStateMachine.NormalizeLabels([emojiLabel]).Single();
        truncated.EnumerateRunes().Count().ShouldBe(64);
    }

    [Fact]
    public void Slugify_supports_both_ascii_and_chinese_names()
    {
        BoardCardStateMachine.Slugify("Frontend Team").ShouldBe("frontend-team");
        BoardCardStateMachine.Slugify("前端组").ShouldStartWith("b-");
    }

    [Theory]
    [InlineData("InProgress, PendingReview")]
    [InlineData("PendingDispatch, Done")]
    [InlineData("Done, Done")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("+3")]
    [InlineData("-1")]
    [InlineData("999")]
    public void Single_value_enum_parsers_reject_comma_combinations_and_numeric_strings(string invalidInput)
    {
        // "InProgress, PendingReview" bitwise-ORs to 1 | 2 = 3 (Done) under raw Enum.TryParse.
        BoardCardStateMachine.TryParseCardStatus(invalidInput, out _).ShouldBeFalse();
        BoardCardStateMachine.TryParseWaitCondition(invalidInput, out _).ShouldBeFalse();
        BoardCardStateMachine.TryParseCompletionPolicy(invalidInput, out _).ShouldBeFalse();
    }

    [Fact]
    public void Single_value_enum_parsers_accept_canonical_names_case_insensitively()
    {
        BoardCardStateMachine.TryParseCardStatus(" done ", out var status).ShouldBeTrue();
        status.ShouldBe(BoardCardStatus.Done);

        BoardCardStateMachine.TryParseWaitCondition("pendingreview", out var waitFor).ShouldBeTrue();
        waitFor.ShouldBe(BoardCardWaitCondition.PendingReview);

        BoardCardStateMachine.TryParseCompletionPolicy("OnDelivery", out var policy).ShouldBeTrue();
        policy.ShouldBe(BoardCompletionPolicy.OnDelivery);
    }
}
