using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Autofac;
using CodeSpace.Api.Controllers;
using CodeSpace.Api.Http;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using CodeSpace.Messages.Queries.Agents;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Trait("Category", "Integration")]
public sealed class AgentInstanceBoardDispatchFlowTests : IClassFixture<PostgresFixture>
{
    private const string ASqlDirectoryEnvironmentVariable = "WP5_A_SQL_DIR";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(45);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<string, string> ExpectedAScripts =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["0253_ai_board_core.sql"] =
                "de585e4d868e706b79082c129de9fd101d45a59260e940507b87053f9b85f14f",
            ["0254_agent_labels_and_board_card_wait_kind.sql"] =
                "f3c1f40eaf702c984cb4bfeeebafafcae025afc7c3ecdf99f10f8e116d8a9fdb",
            ["0255_board_card_lease_token_digest.sql"] =
                "1af9a12c68512e662810645c24917c2316f9aa4ee4ee72c89e6dc73a500e9813",
            ["0256_board_card_source_dedupe.sql"] =
                "d8831e82832ad1736a91fa947dd65d6db5d40220b6a94a56b39f2225d4466634",
            ["0257_decouple_board_dispatch_from_agents.sql"] =
                "a3a4f547179379d5c1e28a8b09947d9e722af23e254e1a6734d90a7bdfd74666",
            ["0258_canonical_board_card_labels.sql"] =
                "9d9dccdaaeb7b84e4e451a54956c191609414dcc06eb4ae2a2277929af2be1f8",
            ["0259_board_hardening.sql"] =
                "d1f43d0acc6280083d18e523e928f1b92d401108220ae5826224f26cdf8a659d",
        };

    private readonly PostgresFixture _fixture;

    public AgentInstanceBoardDispatchFlowTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableTheory]
    [InlineData("OnDelivery", "Done")]
    [InlineData("ExternalConfirm", "PendingReview")]
    public async Task Completion_policies_drive_card_state_receipts_and_committed_notification(
        string completionPolicy,
        string expectedStatus)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "completion", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Completion Board", completionPolicy, ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Completion card", "Do completion work", "[]", null,
            completionPolicy, DateTimeOffset.UtcNow, ct);

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var client = await WsTestClient.ConnectAsync(WsUri(host), device.RawToken!, ct);
        await client.SendHeartbeatAsync(ct);

        var requestId = Guid.NewGuid();
        var dispatched = await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestId);
        dispatched.ExecutionRequestId.ShouldBe(requestId);
        dispatched.AssignmentRevision.ShouldBe(1);
        await ReceiveWorkAvailableAsync(client, requestId, ct);

        var claimRequestId = Guid.NewGuid();
        var claimAck = await ClaimAsync(client, requestId, AgentClaimModes.Auto, claimRequestId, ct);
        claimAck.Payload.GetProperty("error").GetString().ShouldBeNull();
        var lease = LeaseFrom(claimAck);
        var task = TaskFrom(claimAck);
        task.ExecutionRequestId.ShouldBe(requestId);
        task.BoardCardId.ShouldBe(cardId);
        task.BoardId.ShouldBe(boardId);
        task.AssignmentRevision.ShouldBe(1);
        task.Goal.ShouldBe("Do completion work");
        task.DisplayTitle.ShouldBe("Completion card");

        var claimReplay = await ClaimAsync(client, requestId, AgentClaimModes.Auto, claimRequestId, ct);
        LeaseFrom(claimReplay).ShouldBe(lease);
        (await CountRunsForCardAsync(cardId, ct)).ShouldBe(1);

        var claimedCard = await ReadCardStateAsync(cardId, ct);
        claimedCard.Status.ShouldBe("InProgress");
        claimedCard.CurrentExecutionRequestId.ShouldBe(requestId);
        claimedCard.CurrentAgentRunId.ShouldBe(lease.AgentRunId);
        claimedCard.AssignmentRevision.ShouldBe(1);

        await GrantStartAsync(client, lease, ct);
        await MarkStartedAsync(client, lease, "session-completion", ct);

        var report1 = Guid.NewGuid();
        var progress1 = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report1, "working"),
            ct);
        progress1.Payload.GetProperty("error").GetString().ShouldBeNull();
        progress1.Payload.GetProperty("eventSeq").GetString().ShouldBe("4");

        var progressReplay = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report1, "working"),
            ct);
        progressReplay.Payload.GetProperty("eventSeq").GetString().ShouldBe("4");

        var progressConflict = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report1, "changed"),
            ct);
        progressConflict.Payload.GetProperty("error").GetString().ShouldBe("Conflict");

        var report2 = Guid.NewGuid();
        var progress2 = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report2, "working"),
            ct);
        progress2.Payload.GetProperty("error").GetString().ShouldBeNull();
        progress2.Payload.GetProperty("eventSeq").GetString().ShouldBe("5");

        async Task<string?> CompleteAsync(AgentRunStatus status, object result)
        {
            var frame = await client.ExchangeAsync(
                "RunCompleted",
                new RunCompletedNotice(
                    lease.AgentRunId,
                    lease.LeaseId,
                    lease.LeaseGeneration,
                    status,
                    JsonSerializer.SerializeToElement(result, Json)),
                ct);
            frame.Type.ShouldBe("RunCompletedAck");
            return frame.Payload.GetProperty("error").GetString();
        }

        (await CompleteAsync(AgentRunStatus.Succeeded, new { outcome = "completed" }))
            .ShouldBe("Invalid");
        (await CompleteAsync(
                AgentRunStatus.Succeeded,
                new { summary = "mismatched", outcome = "blocked" }))
            .ShouldBe("Invalid");
        (await CompleteAsync(
                AgentRunStatus.Succeeded,
                new { summary = "bad url", prUrl = "ftp://example.com/pull/1" }))
            .ShouldBe("Invalid");

        using (var verifyScope = _fixture.BeginScope())
        {
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            (await db.AgentRunDispatch.AsNoTracking().SingleAsync(
                row => row.AgentRunId == lease.AgentRunId, ct)).DispatchState
                .ShouldBe(AgentDispatchStates.Started);
            (await db.AgentRunDispatchEvent.AsNoTracking().AnyAsync(
                row => row.AgentRunId == lease.AgentRunId && row.EventKind == "Delivered", ct))
                .ShouldBeFalse();
        }

        var validResult = new
        {
            summary = "Implemented board flow",
            outcome = "completed",
            branchName = "codespace/board-flow",
            changedFilesCount = 3,
            verification = "pnpm test",
            prUrl = "https://github.com/acme/repo/pull/42",
            worktreePath = "/private/tmp/should-not-leak",
        };
        (await CompleteAsync(AgentRunStatus.Succeeded, validResult)).ShouldBeNull();
        var completionReplay = await client.ExchangeAsync(
            "RunCompleted",
            new RunCompletedNotice(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                AgentRunStatus.Succeeded,
                JsonSerializer.SerializeToElement(validResult, Json)),
            ct);
        completionReplay.Payload.GetProperty("error").GetString().ShouldBeNull();

        (await CompleteAsync(
                AgentRunStatus.Failed,
                new { summary = "changed status", outcome = "blocked" }))
            .ShouldBe("Conflict");
        (await CompleteAsync(
                AgentRunStatus.Succeeded,
                new { summary = "changed result", outcome = "completed" }))
            .ShouldBe("Conflict");

        string? observedStatus = null;
        var observer = new RecordingCommittedNotifier(async (teamId, cardIdAtCommit, _) =>
        {
            teamId.ShouldBe(team.Id);
            cardIdAtCommit.ShouldBe(cardId);
            observedStatus = (await ReadCardStateAsync(cardIdAtCommit, ct)).Status;
        });
        await Task.WhenAll(DeliverOutboxAsync(ct, observer), DeliverOutboxAsync(ct, observer));
        // SKIP LOCKED 可能把一条运行的事件拆给两个投递器。首轮只能确认连续前缀，锁释放后补齐余下事件。
        var firstPass = await ReadDispatchEventsAsync(lease.AgentRunId, ct);
        var prefixLength = firstPass.TakeWhile(row => row.DeliveredAt.HasValue).Count();
        prefixLength.ShouldBeGreaterThan(0);
        firstPass.Skip(prefixLength).ShouldAllBe(row => !row.DeliveredAt.HasValue);
        if (prefixLength < firstPass.Count) await DeliverOutboxAsync(ct, observer);
        observedStatus.ShouldBe(expectedStatus);
        observer.Calls.Count(call => call.CardId == cardId).ShouldBe(1);

        var card = await ReadCardStateAsync(cardId, ct);
        card.Status.ShouldBe(expectedStatus);
        card.DeliveredAt.ShouldNotBeNull();
        card.CompletedAt.HasValue.ShouldBe(completionPolicy == "OnDelivery");
        card.DeliverySummary.ShouldBe(validResult.summary);
        card.PrUrl.ShouldBe(validResult.prUrl);
        card.CurrentExecutionRequestId.ShouldBeNull();
        card.CurrentAgentRunId.ShouldBeNull();
        card.ActiveLeaseId.ShouldBeNull();
        card.DispatchClosedReason.ShouldBe("Delivered");

        var assignment = await ReadAssignmentAsync(requestId, ct);
        assignment.ShouldNotBeNull();
        assignment!.ClosedAt.ShouldNotBeNull();
        assignment.CloseReason.ShouldBe("Delivered");
        assignment.CurrentAgentRunId.ShouldBe(lease.AgentRunId);

        var run = await ReadRunAsync(lease.AgentRunId, ct);
        run.Status.ShouldBe(AgentRunStatus.Succeeded);
        (await ReadDispatchAsync(lease.AgentRunId, ct)).DispatchState
            .ShouldBe(AgentDispatchStates.Settled);

        var events = await ReadBoardEventsAsync(cardId, ct);
        events.Count(item => item.EventType == "Dispatched").ShouldBe(1);
        events.Count(item => item.EventType == "Claimed").ShouldBe(1);
        events.Count(item => item.EventType == "StartGranted").ShouldBe(1);
        events.Count(item => item.EventType == "RunStarted").ShouldBe(1);
        events.Count(item => item.EventType == "ProgressReported").ShouldBe(2);
        events.Count(item => item.EventType == "Delivered").ShouldBe(1);
        events.Count(item => item.EventType == "Completed")
            .ShouldBe(completionPolicy == "OnDelivery" ? 1 : 0);

        var delivered = events.Single(item => item.EventType == "Delivered");
        delivered.BodyMd.ShouldBe(validResult.summary);
        using (var payload = JsonDocument.Parse(delivered.PayloadJson))
        {
            var payloadRoot = payload.RootElement;
            payloadRoot.GetProperty("resultingStatus").GetString().ShouldBe(expectedStatus);
            payloadRoot.GetProperty("completionPolicy").GetString().ShouldBe(completionPolicy);
            payloadRoot.GetProperty("summary").GetString().ShouldBe(validResult.summary);
            payloadRoot.GetProperty("branchName").GetString().ShouldBe(validResult.branchName);
            payloadRoot.GetProperty("changedFilesCount").GetInt32().ShouldBe(3);
            payloadRoot.GetProperty("verification").GetString().ShouldBe(validResult.verification);
            payloadRoot.GetProperty("prUrl").GetString().ShouldBe(validResult.prUrl);
            payloadRoot.TryGetProperty("worktreePath", out _).ShouldBeFalse();
        }

        events.ShouldAllBe(item =>
            !item.PayloadJson.Contains("worktreePath", StringComparison.OrdinalIgnoreCase)
            && !item.PayloadJson.Contains("/private/tmp/should-not-leak", StringComparison.Ordinal));

        if (completionPolicy == "OnDelivery")
        {
            var completed = events.Single(item => item.EventType == "Completed");
            using var completedPayload = JsonDocument.Parse(completed.PayloadJson);
            completedPayload.RootElement.GetProperty("systemGenerated").GetBoolean().ShouldBeTrue();
            completedPayload.RootElement.GetProperty("eventSubSequence").GetInt32().ShouldBe(1);
            completedPayload.RootElement.GetProperty("sourceEventKind").GetString().ShouldBe("Delivered");
            completedPayload.RootElement.GetProperty("sourceEventSeq").GetString().ShouldBe("6");
        }

        var receipts = await ReadReceiptsAsync(lease.AgentRunId, ct);
        receipts.Select(item => item.EventSeq).ShouldBe(new long[] { 1, 2, 3, 4, 5, 6 });
        receipts.ShouldAllBe(item => item.Outcome == "Applied");
        var dispatchEvents = await ReadDispatchEventsAsync(lease.AgentRunId, ct);
        dispatchEvents.Count.ShouldBe(6);
        dispatchEvents.ShouldAllBe(item => item.DeliveredAt.HasValue);

        var eventCountBeforeReplay = events.Count;
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE agent_run_dispatch_event
                SET delivered_at = NULL
                WHERE agent_run_id = {lease.AgentRunId} AND event_seq = 6
                """, ct);
        }

        (await DeliverOutboxAsync(ct)).ShouldBeGreaterThanOrEqualTo(1);
        (await ReadBoardEventsAsync(cardId, ct)).Count.ShouldBe(eventCountBeforeReplay);
        (await ReadReceiptsAsync(lease.AgentRunId, ct)).Count.ShouldBe(6);
        (await ReadDispatchEventsAsync(lease.AgentRunId, ct))
            .Single(item => item.EventSeq == 6).DeliveredAt.ShouldNotBeNull();

        var settledReplay = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report1, "working"),
            ct);
        settledReplay.Payload.GetProperty("error").GetString().ShouldBeNull();
        settledReplay.Payload.GetProperty("eventSeq").GetString().ShouldBe("4");

        var settledConflict = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, report1, "changed"),
            ct);
        settledConflict.Payload.GetProperty("error").GetString().ShouldBe("Conflict");

        var settledStale = await client.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, Guid.NewGuid(), "new report"),
            ct);
        settledStale.Payload.GetProperty("error").GetString().ShouldBe("Stale");
    }

    [SkippableFact]
    public async Task Board_task_query_enforces_eligibility_pagination_and_zero_claim_side_effects()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device1 = await RegisterDeviceAsync(team, "query-a");
        var device2 = await RegisterDeviceAsync(team, "query-b");
        await team.Send(new ReplaceAgentInstanceLabelsCommand(device1.InstanceId, 1, ["frontend"]));
        await team.Send(new ReplaceAgentInstanceGrantsCommand(device1.InstanceId, 2, []));

        var board1 = await CreateBoardAsync(team, "Board One", "ExternalConfirm", ct);
        var board2 = await CreateBoardAsync(team, "Board Two", "ExternalConfirm", ct);
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        var cardA = await CreateCardAsync(
            team, board1, 1, "Card A", "Goal A", """["frontend"]""", null,
            "ExternalConfirm", baseTime.AddSeconds(1), ct);
        var cardB = await CreateCardAsync(
            team, board1, 2, "Card B", "Goal B", """["backend"]""", null,
            "ExternalConfirm", baseTime.AddSeconds(2), ct);
        var cardC = await CreateCardAsync(
            team, board1, 3, "Card C", "Goal C", """["frontend"]""", team.Repository,
            "ExternalConfirm", baseTime.AddSeconds(3), ct);
        var cardD = await CreateCardAsync(
            team, board1, 4, "Card D", "Goal D", "[]", null,
            "ExternalConfirm", baseTime.AddSeconds(4), ct);
        var cardE = await CreateCardAsync(
            team, board1, 5, "Card E", "Goal E", "[]", null,
            "ExternalConfirm", baseTime.AddSeconds(5), ct);
        var cardG = await CreateCardAsync(
            team, board2, 1, "Card G", "Goal G", "[]", null,
            "ExternalConfirm", baseTime.AddSeconds(6), ct);

        var requestA = Guid.NewGuid();
        var requestB = Guid.NewGuid();
        var requestC = Guid.NewGuid();
        var requestD = Guid.NewGuid();
        var requestE = Guid.NewGuid();
        var requestG = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardA, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestA, commitSha: "abcdef1234567890",
            acceptanceCriteria: "Acceptance A");
        await DispatchRequiredAsync(
            team, cardB, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestB);
        await DispatchRequiredAsync(
            team, cardC, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestC);
        await DispatchRequiredAsync(
            team, cardD, AgentDispatchTargetModes.Instance, null, device1.InstanceId, ct,
            executionRequestId: requestD);
        await DispatchRequiredAsync(
            team, cardE, AgentDispatchTargetModes.Instance, null, device2.InstanceId, ct,
            executionRequestId: requestE);
        await DispatchRequiredAsync(
            team, cardG, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestG);

        var repositoryFullPath = await ReadRepositoryFullPathAsync(team.Repository, ct);
        var dispatchCountBeforeQuery = await CountRowsAsync(
            "SELECT count(*)::int FROM agent_run_dispatch WHERE team_id = @teamId",
            ct,
            ("@teamId", team.Id));

        var page1 = await QueryBoardTasksAsync(
            team, team.Owner, device1.InstanceId, null, null, 2, ct);
        page1.Items.Count.ShouldBe(2);
        page1.NextCursor.ShouldNotBeNull();
        page1.HasMore.ShouldBeTrue();
        page1.Items.Select(item => item.CardId).ShouldBe(new[] { cardA, cardB });

        var itemA = page1.Items[0];
        itemA.ExecutionRequestId.ShouldBe(requestA);
        itemA.BoardId.ShouldBe(board1);
        itemA.Title.ShouldBe("Card A");
        itemA.RepositoryId.ShouldBeNull();
        itemA.CommitSha.ShouldBe("abcdef1234567890");
        itemA.AssignmentRevision.ShouldBe("1");
        itemA.AcceptanceCriteria.ShouldBe("Acceptance A");
        itemA.CardNumber.ShouldBe(1);
        itemA.BoardName.ShouldBe("Board One");
        itemA.RepositoryFullPath.ShouldBeNull();
        itemA.CanClaim.ShouldBeTrue();
        itemA.IneligibleReason.ShouldBeNull();

        var itemB = page1.Items[1];
        itemB.CanClaim.ShouldBeFalse();
        itemB.IneligibleReason.ShouldBe(BoardDispatchEligibility.LabelMismatch);

        var page2 = await QueryBoardTasksAsync(
            team, team.Owner, device1.InstanceId, null, page1.NextCursor, 2, ct);
        page2.Items.Select(item => item.CardId).ShouldBe(new[] { cardC, cardD });
        page2.NextCursor.ShouldNotBeNull();

        var itemC = page2.Items[0];
        itemC.RepositoryId.ShouldBe(team.Repository);
        itemC.RepositoryFullPath.ShouldBe(repositoryFullPath);
        itemC.CanClaim.ShouldBeFalse();
        itemC.IneligibleReason.ShouldBe(BoardDispatchEligibility.RepositoryNotGranted);
        page2.Items[1].CanClaim.ShouldBeTrue();

        var page3 = await QueryBoardTasksAsync(
            team, team.Owner, device1.InstanceId, null, page2.NextCursor, 2, ct);
        page3.Items.Select(item => item.CardId).ShouldBe(new[] { cardG });
        page3.NextCursor.ShouldBeNull();
        page3.HasMore.ShouldBeFalse();

        var filteredPage1 = await QueryBoardTasksAsync(
            team, team.Owner, device1.InstanceId, board1, null, 2, ct);
        filteredPage1.Items.Select(item => item.CardId).ShouldBe(new[] { cardA, cardB });
        filteredPage1.NextCursor.ShouldNotBeNull();
        var filteredPage2 = await QueryBoardTasksAsync(
            team, team.Owner, device1.InstanceId, board1, filteredPage1.NextCursor, 2, ct);
        filteredPage2.Items.Select(item => item.CardId).ShouldBe(new[] { cardC, cardD });
        filteredPage2.NextCursor.ShouldBeNull();

        var device2Page = await QueryBoardTasksAsync(
            team, team.Owner, device2.InstanceId, null, null, 10, ct);
        device2Page.Items.Select(item => item.CardId).ShouldContain(cardE);
        device2Page.Items.Select(item => item.CardId).ShouldNotContain(cardD);
        device2Page.Items.Single(item => item.CardId == cardE).CanClaim.ShouldBeTrue();
        device2Page.Items.Single(item => item.CardId == cardA).CanClaim.ShouldBeFalse();
        device2Page.Items.Single(item => item.CardId == cardA).IneligibleReason
            .ShouldBe(BoardDispatchEligibility.LabelMismatch);

        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device1.InstanceId, board1, page1.NextCursor, 2, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device2.InstanceId, null, page1.NextCursor, 2, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device1.InstanceId, null, filteredPage1.NextCursor, 2, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device1.InstanceId, null, "not-a-cursor", 2, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device1.InstanceId, null, null, 0, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Owner, device1.InstanceId, null, null, 501, ct),
            FailureKind.Invalid);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                team, team.Member, device1.InstanceId, null, null, 0, ct),
            FailureKind.NotFound);

        var otherTeam = await BoardTeam.CreateAsync(_fixture);
        await ShouldThrowAgentInstanceAsync(
            () => QueryBoardTasksAsync(
                otherTeam, otherTeam.Owner, device1.InstanceId, null, null, 2, ct),
            FailureKind.NotFound);

        using (var controllerScope = _fixture.BeginScopeAs(team.Owner, team.Id))
        {
            var controller = new AgentInstancesController(controllerScope.Resolve<IMediator>());
            var action = await controller.BoardTasks(device1.InstanceId, null, null, 2, ct);
            var page = action.ShouldBeOfType<OkObjectResult>().Value
                .ShouldBeOfType<AgentInstanceBoardTaskPage>();
            page.Items.Select(item => item.CardId).ShouldBe(new[] { cardA, cardB });
        }

        (await CountRowsAsync(
            "SELECT count(*)::int FROM agent_run_dispatch WHERE team_id = @teamId",
            ct,
            ("@teamId", team.Id))).ShouldBe(dispatchCountBeforeQuery);
        var untouchedCard = await ReadCardStateAsync(cardA, ct);
        untouchedCard.Status.ShouldBe("PendingDispatch");
        untouchedCard.CurrentAgentRunId.ShouldBeNull();
        var untouchedAssignment = await ReadAssignmentAsync(requestA, ct);
        untouchedAssignment.ShouldNotBeNull();
        untouchedAssignment!.CurrentAgentRunId.ShouldBeNull();
        untouchedAssignment.ClosedAt.ShouldBeNull();

        var verifiedDevice = await VerifyDeviceAsync(device1.RawToken!, ct);
        using var serviceScope = _fixture.BeginScope();
        var service = serviceScope.Resolve<IAgentDispatchService>();
        var autoClaim = await service.ClaimAsync(
            verifiedDevice,
            new ClaimDispatchCommand(requestA, Guid.NewGuid(), AgentClaimModes.Auto),
            ct);
        autoClaim.Error.ShouldBe("Ineligible");
        autoClaim.Lease.ShouldBeNull();

        var manualClaim = await service.ClaimAsync(
            verifiedDevice,
            new ClaimDispatchCommand(requestA, Guid.NewGuid(), AgentClaimModes.Manual),
            ct);
        manualClaim.Error.ShouldBeNull();
        manualClaim.Lease.ShouldNotBeNull();
        var manualTask = manualClaim.Task.ShouldNotBeNull();
        manualTask.ExecutionRequestId.ShouldBe(requestA);
        manualTask.BoardCardId.ShouldBe(cardA);
        manualTask.BoardId.ShouldBe(board1);
        manualTask.AssignmentRevision.ShouldBe(1);
        manualTask.Goal.ShouldBe("Goal A");
        manualTask.DisplayTitle.ShouldBe("Card A");
        manualTask.CommitSha.ShouldBe("abcdef1234567890");
        manualTask.AcceptanceCriteria.ShouldBe("Acceptance A");
    }

    [SkippableFact]
    public async Task Board_notification_scan_batches_cards_and_filters_ineligible_targets()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);
        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "batch", autoAccept: true);
        var instance = await VerifyDeviceAsync(device.RawToken!, ct);
        var boardId = await CreateBoardAsync(team, "Batch", "ExternalConfirm", ct);
        var expected = new List<Guid>();
        for (var i = 1; i <= 12; i++)
        {
            var cardId = await CreateCardAsync(team, boardId, i, $"Card {i}", "Goal",
                i == 1 ? "[\"missing\"]" : "[]", null, "ExternalConfirm", DateTimeOffset.UtcNow, ct);
            var dispatch = await DispatchRequiredAsync(team, cardId, AgentDispatchTargetModes.Member,
                team.Owner, null, ct);
            if (i != 1) expected.Add(dispatch.ExecutionRequestId);
        }

        var reads = 0;
        using var scope = _fixture.BeginScope(builder =>
        {
            var options = new DbContextOptionsBuilder<CodeSpaceDbContext>().UseNpgsql(_fixture.ConnectionString)
                .UseSnakeCaseNamingConvention()
                .LogTo(_ => reads++, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted])
                .Options;
            builder.RegisterInstance(options).As<DbContextOptions<CodeSpaceDbContext>>();
        });
        var page = await scope.Resolve<BoardDispatchLifecycleService>().ListPendingNotificationsAsync(instance, null, ct);
        page.Ids.ShouldBe(expected, ignoreOrder: true);
        page.NextCursor.ShouldBeNull();
        reads.ShouldBeInRange(1, 9);
    }

    [SkippableFact]
    public async Task Heartbeat_advances_past_an_entire_page_of_ineligible_cards()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);
        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "paged", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Paged", "ExternalConfirm", ct);
        using var scope = _fixture.BeginScope();
        await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_card (id, team_id, board_id, card_number, title, labels_jsonb, created_date,
                created_by, last_modified_by, dispatch_managed, current_execution_request_id,
                assignment_revision, dispatch_mode, target_assignee_user_id, dispatch_deadline_at)
            SELECT gen_random_uuid(), {team.Id}, {boardId}, n, 'Unavailable', '["missing"]'::jsonb,
                now() - interval '1 hour', {team.Owner}, {team.Owner}, TRUE, gen_random_uuid(),
                1, 'Member', {team.Owner}, now() + interval '10 minutes'
            FROM generate_series(1, 200) AS n
            """, ct);
        var card = await CreateCardAsync(team, boardId, 201, "Available", "Goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var dispatch = await DispatchRequiredAsync(team, card, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        await using var host = await StartBindingHostAsync(scope, null, ct);
        await using var client = await WsTestClient.ConnectAsync(WsUri(host), device.RawToken!, ct);
        await client.SendHeartbeatAsync(ct);
        await ReceiveWorkAvailableAsync(client, dispatch.ExecutionRequestId, ct);
        await client.SendHeartbeatAsync(ct);
        await client.SendHeartbeatAsync(ct);
        client.Received.Count(frame => frame.Type == "WorkAvailable").ShouldBe(1);
    }

    [SkippableFact]
    public async Task Board_notifications_push_after_commit_and_recover_offline_and_cross_process()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device1 = await RegisterDeviceAsync(team, "notify-a", autoAccept: true);
        var device2 = await RegisterDeviceAsync(team, "notify-b", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Notify Board", "ExternalConfirm", ct);
        var rolledBackCard = await CreateCardAsync(
            team, boardId, 1, "Rolled back", "Rolled back work", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var card1 = await CreateCardAsync(
            team, boardId, 2, "Notify one", "Notify work one", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(1), ct);
        var request1 = Guid.NewGuid();

        using (var root = _fixture.BeginScope())
        {
            await using var host = await StartBindingHostAsync(root, null, ct);
            await using var client1 = await WsTestClient.ConnectAsync(
                WsUri(host), device1.RawToken!, ct);
            await using var client2 = await WsTestClient.ConnectAsync(
                WsUri(host), device2.RawToken!, ct);
            await client1.SendHeartbeatAsync(ct);
            await client2.SendHeartbeatAsync(ct);

            var rolledBackRequestId = Guid.NewGuid();
            using (var scope = _fixture.BeginScope())
            {
                var db = scope.Resolve<CodeSpaceDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var rolledBack = await scope.Resolve<BoardDispatchLifecycleService>().CreateAsync(
                    new CreateBoardDispatchCommand(
                        team.Id, rolledBackCard, rolledBackRequestId,
                        AgentDispatchTargetModes.Member, team.Owner, null,
                        DateTimeOffset.UtcNow.AddMinutes(10), null, null, team.Owner),
                    ct);
                rolledBack.Error.ShouldBeNull();
                await transaction.RollbackAsync(ct);
            }

            (await ReadCardStateAsync(rolledBackCard, ct)).DispatchManaged.ShouldBeFalse();
            (await ReadAssignmentAsync(rolledBackRequestId, ct)).ShouldBeNull();
            client1.Received.Count(frame => frame.Type == "WorkAvailable").ShouldBe(0);
            client2.Received.Count(frame => frame.Type == "WorkAvailable").ShouldBe(0);

            await DispatchRequiredAsync(
                team, card1, AgentDispatchTargetModes.Member, team.Owner, null, ct,
                executionRequestId: request1);
            await ReceiveWorkAvailableAsync(client1, request1, ct);
            await ReceiveWorkAvailableAsync(client2, request1, ct);

            await client1.SendHeartbeatAsync(ct);
            client1.Received.Count(frame =>
                frame.Type == "WorkAvailable"
                && frame.Payload.GetProperty("executionRequestId").GetGuid() == request1)
                .ShouldBe(1);
        }

        using (var closeScope = _fixture.BeginScope())
        {
            var closed = await closeScope.Resolve<BoardDispatchLifecycleService>().CloseAsync(
                new CloseBoardDispatchCommand(team.Id, request1, "TestCleanup", true),
                ct);
            closed.Error.ShouldBeNull();
        }

        var card2 = await CreateCardAsync(
            team, boardId, 3, "Notify two", "Notify work two", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(2), ct);
        var apiRegistry = new AgentInstanceConnectionRegistry();
        using var workerScope = _fixture.BeginScope();
        await using var apiHost = await StartBindingHostAsync(workerScope, apiRegistry, ct);
        await using var apiClient = await WsTestClient.ConnectAsync(
            WsUri(apiHost), device1.RawToken!, ct);
        await apiClient.SendHeartbeatAsync(ct);

        var request2 = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, card2, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: request2);
        apiClient.Received.Count(frame =>
            frame.Type == "WorkAvailable"
            && frame.Payload.GetProperty("executionRequestId").GetGuid() == request2)
            .ShouldBe(0);

        var heartbeatRequestId = await apiClient.SendFrameAsync("Heartbeat", new { }, ct);
        var heartbeatNotice = await apiClient.ReceiveNextAsync(ct);
        heartbeatNotice.Type.ShouldBe("WorkAvailable");
        heartbeatNotice.Payload.EnumerateObject().Count().ShouldBe(1);
        heartbeatNotice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(request2);
        var heartbeatAck = await apiClient.ReceiveByRequestIdAsync(heartbeatRequestId, ct);
        heartbeatAck.Type.ShouldBe("HeartbeatAck");

        await using var reconnected = await WsTestClient.ConnectAsync(
            WsUri(apiHost), device2.RawToken!, ct);
        await ReceiveWorkAvailableAsync(reconnected, request2, ct);

        await apiClient.SendHeartbeatAsync(ct);
        apiClient.Received.Count(frame =>
            frame.Type == "WorkAvailable"
            && frame.Payload.GetProperty("executionRequestId").GetGuid() == request2)
            .ShouldBe(1);
    }

    [SkippableFact]
    public async Task Manual_claim_selects_exact_card_and_concurrent_claims_create_one_run()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device1 = await RegisterDeviceAsync(team, "manual-a");
        var device2 = await RegisterDeviceAsync(team, "manual-b");
        var device3 = await RegisterDeviceAsync(team, "manual-c");
        var boardId = await CreateBoardAsync(team, "Manual Board", "ExternalConfirm", ct);
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        var cardFirst = await CreateCardAsync(
            team, boardId, 1, "First card", "First goal", "[]", null,
            "ExternalConfirm", baseTime, ct);
        var cardSecond = await CreateCardAsync(
            team, boardId, 2, "Second card", "Second goal", "[]", team.Repository,
            "ExternalConfirm", baseTime.AddSeconds(1), ct);
        var cardThird = await CreateCardAsync(
            team, boardId, 3, "Third card", "Third goal", "[]", null,
            "ExternalConfirm", baseTime.AddSeconds(2), ct);

        var requestFirst = Guid.NewGuid();
        var requestSecond = Guid.NewGuid();
        var requestThird = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardFirst, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestFirst);
        await DispatchRequiredAsync(
            team, cardSecond, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestSecond, commitSha: "abcdef1234567890",
            acceptanceCriteria: "Accept second");
        await DispatchRequiredAsync(
            team, cardThird, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestThird);

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var client1 = await WsTestClient.ConnectAsync(
            WsUri(host), device1.RawToken!, ct);
        await client1.SendHeartbeatAsync(ct);

        var claimAck = await ClaimAsync(
            client1, requestSecond, AgentClaimModes.Manual, Guid.NewGuid(), ct);
        claimAck.Payload.GetProperty("error").GetString().ShouldBeNull();
        var lease = LeaseFrom(claimAck);
        var task = TaskFrom(claimAck);
        task.ExecutionRequestId.ShouldBe(requestSecond);
        task.BoardCardId.ShouldBe(cardSecond);
        task.BoardId.ShouldBe(boardId);
        task.AssignmentRevision.ShouldBe(1);
        task.Goal.ShouldBe("Second goal");
        task.DisplayTitle.ShouldBe("Second card");
        task.RepositoryId.ShouldBe(team.Repository);
        task.CommitSha.ShouldBe("abcdef1234567890");
        task.AcceptanceCriteria.ShouldBe("Accept second");
        task.Workspace.ShouldNotBeNull();
        task.Workspace!.Primary.ShouldNotBeNull();
        task.Workspace.Primary!.RepositoryId.ShouldBe(team.Repository);
        task.Workspace.Primary.PinnedSha.ShouldBe("abcdef1234567890");

        var firstState = await ReadCardStateAsync(cardFirst, ct);
        firstState.Status.ShouldBe("PendingDispatch");
        firstState.CurrentAgentRunId.ShouldBeNull();
        var secondState = await ReadCardStateAsync(cardSecond, ct);
        secondState.Status.ShouldBe("InProgress");
        secondState.CurrentExecutionRequestId.ShouldBe(requestSecond);
        secondState.CurrentAgentRunId.ShouldBe(lease.AgentRunId);

        await using var client2 = await WsTestClient.ConnectAsync(
            WsUri(host), device2.RawToken!, ct);
        await using var client3 = await WsTestClient.ConnectAsync(
            WsUri(host), device3.RawToken!, ct);
        await client2.SendHeartbeatAsync(ct);
        await client3.SendHeartbeatAsync(ct);

        var concurrent = await Task.WhenAll(
            ClaimAsync(client2, requestThird, AgentClaimModes.Manual, Guid.NewGuid(), ct),
            ClaimAsync(client3, requestThird, AgentClaimModes.Manual, Guid.NewGuid(), ct));
        var winners = concurrent
            .Where(frame => frame.Payload.GetProperty("lease").ValueKind == JsonValueKind.Object)
            .ToArray();
        var losers = concurrent
            .Where(frame => frame.Payload.GetProperty("lease").ValueKind == JsonValueKind.Null)
            .ToArray();
        winners.Length.ShouldBe(1);
        losers.Length.ShouldBe(1);
        losers[0].Payload.GetProperty("error").GetString().ShouldNotBeNullOrWhiteSpace();

        var winnerLease = LeaseFrom(winners[0]);
        (await CountRunsForCardAsync(cardThird, ct)).ShouldBe(1);
        var thirdState = await ReadCardStateAsync(cardThird, ct);
        thirdState.Status.ShouldBe("InProgress");
        thirdState.CurrentExecutionRequestId.ShouldBe(requestThird);
        thirdState.CurrentAgentRunId.ShouldBe(winnerLease.AgentRunId);
        var thirdAssignment = await ReadAssignmentAsync(requestThird, ct);
        thirdAssignment.ShouldNotBeNull();
        thirdAssignment!.CurrentAgentRunId.ShouldBe(winnerLease.AgentRunId);

        var busyAck = await ClaimAsync(
            client1, requestFirst, AgentClaimModes.Manual, Guid.NewGuid(), ct);
        busyAck.Payload.GetProperty("error").GetString()
            .ShouldBe(BoardDispatchEligibility.InstanceBusy);
        (await ReadCardStateAsync(cardFirst, ct)).CurrentAgentRunId.ShouldBeNull();
    }

    [SkippableFact]
    public async Task Release_before_start_requeues_and_failure_or_cancel_requires_explicit_redispatch()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "release", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Release Board", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Release card", "Release goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var client = await WsTestClient.ConnectAsync(
            WsUri(host), device.RawToken!, ct);
        await client.SendHeartbeatAsync(ct);

        var request1 = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: request1);
        await ReceiveWorkAvailableAsync(client, request1, ct);
        var lease1 = LeaseFrom(await ClaimAsync(
            client, request1, AgentClaimModes.Auto, Guid.NewGuid(), ct));

        var release = await client.ExchangeAsync(
            "ReleaseBeforeStart",
            new ReleaseBeforeStartRequest(
                lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration, "workspace unavailable"),
            ct);
        release.Type.ShouldBe("ReleaseBeforeStartAck");
        release.Payload.GetProperty("error").GetString().ShouldBeNull();

        await DeliverOutboxAsync(ct);
        var replacementWork = await client.ReceiveAsync(
            frame => frame.Type == "WorkAvailable", ct);
        var request2 = replacementWork.Payload.GetProperty("executionRequestId").GetGuid();
        request2.ShouldNotBe(request1);

        var oldAssignment = await ReadAssignmentAsync(request1, ct);
        oldAssignment.ShouldNotBeNull();
        oldAssignment!.ClosedAt.ShouldNotBeNull();
        oldAssignment.CloseReason.ShouldBe("ReleasedBeforeStart");
        var replacementAssignment = await ReadAssignmentAsync(request2, ct);
        replacementAssignment.ShouldNotBeNull();
        replacementAssignment!.AssignmentRevision.ShouldBe(2);
        replacementAssignment.ClosedAt.ShouldBeNull();
        replacementAssignment.CurrentAgentRunId.ShouldBeNull();
        replacementAssignment.DispatchMode.ShouldBe(AgentDispatchTargetModes.Member);
        replacementAssignment.TargetAssigneeUserId.ShouldBe(team.Owner);

        var requeuedCard = await ReadCardStateAsync(cardId, ct);
        requeuedCard.Status.ShouldBe("PendingDispatch");
        requeuedCard.CurrentExecutionRequestId.ShouldBe(request2);
        requeuedCard.AssignmentRevision.ShouldBe(2);
        requeuedCard.CurrentAgentRunId.ShouldBeNull();

        var releasedEvents = await ReadBoardEventsAsync(cardId, ct);
        var releasedEvent = releasedEvents.Single(item => item.EventType == "ReleasedBeforeStart");
        releasedEvent.BodyMd.ShouldBe("workspace unavailable");
        using (var payload = JsonDocument.Parse(releasedEvent.PayloadJson))
        {
            payload.RootElement.GetProperty("replacementExecutionRequestId")
                .GetGuid().ShouldBe(request2);
            payload.RootElement.GetProperty("replacementAssignmentRevision")
                .GetString().ShouldBe("2");
        }

        var lease2 = LeaseFrom(await ClaimAsync(
            client, request2, AgentClaimModes.Auto, Guid.NewGuid(), ct));
        await GrantStartAsync(client, lease2, ct);
        var failed = await CompleteAsync(
            client,
            lease2,
            AgentRunStatus.Failed,
            new { summary = "blocked by test", outcome = "blocked" },
            ct);
        failed.ShouldBeNull();
        await DeliverOutboxAsync(ct);

        var failedCard = await ReadCardStateAsync(cardId, ct);
        failedCard.Status.ShouldBe("PendingDispatch");
        failedCard.CurrentExecutionRequestId.ShouldBeNull();
        failedCard.CurrentAgentRunId.ShouldBeNull();
        var failedAssignment = await ReadAssignmentAsync(request2, ct);
        failedAssignment.ShouldNotBeNull();
        failedAssignment!.ClosedAt.ShouldNotBeNull();
        failedAssignment.CloseReason.ShouldBe("Failed");
        (await ReadBoardEventsAsync(cardId, ct)).Count(item => item.EventType == "Failed")
            .ShouldBe(1);

        var dispatch3 = await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        var request3 = dispatch3.ExecutionRequestId;
        request3.ShouldNotBe(request2);
        dispatch3.AssignmentRevision.ShouldBe(3);
        await ReceiveWorkAvailableAsync(client, request3, ct);

        var lease3 = LeaseFrom(await ClaimAsync(
            client, request3, AgentClaimModes.Auto, Guid.NewGuid(), ct));
        using (var scope = _fixture.BeginScope())
        {
            var cancel = await scope.Resolve<IAgentDispatchService>()
                .RequestCancelAsync(team.Id, lease3.AgentRunId, ct);
            cancel.Error.ShouldBeNull();
        }
        await DeliverOutboxAsync(ct);

        var cancelledCard = await ReadCardStateAsync(cardId, ct);
        cancelledCard.Status.ShouldBe("PendingDispatch");
        cancelledCard.CurrentExecutionRequestId.ShouldBeNull();
        cancelledCard.CurrentAgentRunId.ShouldBeNull();
        var cancelledAssignment = await ReadAssignmentAsync(request3, ct);
        cancelledAssignment.ShouldNotBeNull();
        cancelledAssignment!.ClosedAt.ShouldNotBeNull();
        cancelledAssignment.CloseReason.ShouldBe("Cancelled");
        (await ReadBoardEventsAsync(cardId, ct)).Count(item => item.EventType == "Cancelled")
            .ShouldBe(1);
    }

    [Fact]
    public async Task Valid_heartbeat_recovers_cancellation_from_another_api_without_reconnect()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(_fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var root = _fixture.BeginScope();
        var registryB = root.Resolve<IAgentInstanceConnectionRegistry>();
        AgentInstanceTrialResult trial;
        using (registryB.Register(binding.InstanceId, (_, _) => Task.CompletedTask, () => { }))
            trial = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "cancel"));

        await using var hostA = await StartBindingHostAsync(root, new AgentInstanceConnectionRegistry(), ct);
        await using var client = await WsTestClient.ConnectAsync(WsUri(hostA), binding.RawToken!, ct);
        await ReceiveWorkAvailableAsync(client, trial.ExecutionRequestId, ct);
        var lease = LeaseFrom(await ClaimAsync(client, trial.ExecutionRequestId, AgentClaimModes.Auto, Guid.NewGuid(), ct));
        await GrantStartAsync(client, lease, ct);
        await MarkStartedAsync(client, lease, "cancel-session", ct);
        await team.Send(new RequestAgentRunCancelCommand(binding.InstanceId, lease.AgentRunId));

        var heartbeat = new HeartbeatNotice(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration);
        var stale = await client.ExchangeAsync("Heartbeat", heartbeat with { LeaseId = Guid.NewGuid() }, ct);
        stale.Payload.GetProperty("error").GetString().ShouldBe("Stale");
        var requestId = await client.SendFrameAsync("Heartbeat", heartbeat, ct);
        var ack = await client.ReceiveNextAsync(ct);
        ack.RequestId.ShouldBe(requestId, "失效租约不能触发取消补推");
        ack.Type.ShouldBe("HeartbeatAck");
        ack.Payload.GetProperty("error").GetString().ShouldBeNull();
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var notice = await client.ReceiveNextAsync(wait.Token);
        notice.Type.ShouldBe("CancelRequested");
        notice.Payload.GetProperty("agentRunId").GetGuid().ShouldBe(lease.AgentRunId);
    }

    [SkippableFact]
    public async Task Uncertain_run_reconciles_generation_and_force_release_fences_old_completion()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "recover", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Recovery Board", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Recovery card", "Recovery goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var initial = await WsTestClient.ConnectAsync(
            WsUri(host), device.RawToken!, ct);
        await initial.SendHeartbeatAsync(ct);

        var request1 = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: request1);
        await ReceiveWorkAvailableAsync(initial, request1, ct);
        var lease1 = LeaseFrom(await ClaimAsync(
            initial, request1, AgentClaimModes.Auto, Guid.NewGuid(), ct));
        await GrantStartAsync(initial, lease1, ct);
        await MarkStartedAsync(initial, lease1, "session-recover", ct);

        await ExpireLeaseAsync(lease1.AgentRunId, ct);
        using (var scope = _fixture.BeginScope())
        {
            var summary = await scope.Resolve<AgentDispatchOutboxService>()
                .SweepExpiredLeasesAsync(ct);
            summary.Uncertain.ShouldBeGreaterThanOrEqualTo(1);
        }
        await DeliverOutboxAsync(ct);

        (await ReadDispatchAsync(lease1.AgentRunId, ct)).DispatchState
            .ShouldBe(AgentDispatchStates.Uncertain);
        var uncertainCard = await ReadCardStateAsync(cardId, ct);
        uncertainCard.Status.ShouldBe("InProgress");
        uncertainCard.CurrentAgentRunId.ShouldBe(lease1.AgentRunId);
        (await ReadBoardEventsAsync(cardId, ct))
            .Count(item => item.EventType == "MarkedUncertain").ShouldBe(1);

        await using var reconnected = await WsTestClient.ConnectAsync(
            WsUri(host), device.RawToken!, ct);
        var reconcile = await reconnected.ExchangeAsync(
            "Reconcile",
            new ReconcileRequest(lease1.AgentRunId, "session-recover"),
            ct);
        reconcile.Type.ShouldBe("ReconcileAck");
        reconcile.Payload.GetProperty("error").GetString().ShouldBeNull();
        var lease2 = reconcile.Payload.GetProperty("lease")
            .Deserialize<DispatchLease>(WsEnvelope.JsonOptions)
            .ShouldNotBeNull();
        lease2.LeaseGeneration.ShouldBe(2);
        lease2.LeaseId.ShouldNotBe(lease1.LeaseId);

        var staleProgress = await reconnected.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration,
                Guid.NewGuid(), "old generation"),
            ct);
        staleProgress.Payload.GetProperty("error").GetString().ShouldBe("Stale");

        var newReport = Guid.NewGuid();
        var newProgress = await reconnected.ExchangeAsync(
            "RunProgress",
            new RunProgressNotice(
                lease2.AgentRunId, lease2.LeaseId, lease2.LeaseGeneration,
                newReport, "reconnected"),
            ct);
        newProgress.Payload.GetProperty("error").GetString().ShouldBeNull();

        await ExpireLeaseAsync(lease2.AgentRunId, ct);
        using (var scope = _fixture.BeginScope())
        {
            var summary = await scope.Resolve<AgentDispatchOutboxService>()
                .SweepExpiredLeasesAsync(ct);
            summary.Uncertain.ShouldBeGreaterThanOrEqualTo(1);
        }
        await DeliverOutboxAsync(ct);
        (await ReadDispatchAsync(lease2.AgentRunId, ct)).DispatchState
            .ShouldBe(AgentDispatchStates.Uncertain);

        using (var adminScope = _fixture.BeginScopeAs(team.Admin, team.Id, Roles.Admin))
        {
            var force = await adminScope.Resolve<IMediator>().Send(
                new ForceReleaseAgentRunCommand(device.InstanceId, lease2.AgentRunId, "operator release"), ct);
            force.DispatchState.ShouldBe(AgentDispatchStates.Settled);
        }
        await DeliverOutboxAsync(ct);

        var releasedCard = await ReadCardStateAsync(cardId, ct);
        releasedCard.Status.ShouldBe("PendingDispatch");
        releasedCard.CurrentExecutionRequestId.ShouldBeNull();
        releasedCard.CurrentAgentRunId.ShouldBeNull();
        var releasedAssignment = await ReadAssignmentAsync(request1, ct);
        releasedAssignment.ShouldNotBeNull();
        releasedAssignment!.ClosedAt.ShouldNotBeNull();
        releasedAssignment.CloseReason.ShouldBe("ForceReleased");
        var forcedEvent = (await ReadBoardEventsAsync(cardId, ct))
            .Single(item => item.EventType == "ForceReleased");
        forcedEvent.BodyMd.ShouldBe("operator release");
        using (var payload = JsonDocument.Parse(forcedEvent.PayloadJson))
        {
            payload.RootElement.GetProperty("forceReleased").GetBoolean().ShouldBeTrue();
        }

        var nextDispatch = await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        var nextRequest = nextDispatch.ExecutionRequestId;
        nextRequest.ShouldNotBe(request1);
        nextDispatch.AssignmentRevision.ShouldBe(2);
        await ReceiveWorkAvailableAsync(reconnected, nextRequest, ct);

        var staleCompletion = await CompleteAsync(
            reconnected,
            lease2,
            AgentRunStatus.Succeeded,
            new { summary = "late success", outcome = "completed" },
            ct);
        staleCompletion.ShouldBe("Stale");
        var afterLate = await ReadCardStateAsync(cardId, ct);
        afterLate.Status.ShouldBe("PendingDispatch");
        afterLate.CurrentExecutionRequestId.ShouldBe(nextRequest);
        afterLate.AssignmentRevision.ShouldBe(2);
        afterLate.CurrentAgentRunId.ShouldBeNull();
    }

    [SkippableFact]
    public async Task Builtin_board_dispatch_retries_enqueue_delivers_terminal_and_cancels_cleanly()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var boardId = await CreateBoardAsync(team, "Builtin Board", "ExternalConfirm", ct);
        var card1 = await CreateCardAsync(
            team, boardId, 1, "Builtin one", "Builtin goal one", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var card2 = await CreateCardAsync(
            team, boardId, 2, "Builtin two", "Builtin goal two", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(1), ct);

        using var scope = _fixture.BeginScopeAs(team.Owner, team.Id);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        jobs.Reset();
        using var manual = jobs.ManualExecution();
        var service = scope.Resolve<IAgentDispatchService>();

        var request1 = Guid.NewGuid();
        var dispatch1 = await DispatchRequiredAsync(
            team, card1, AgentDispatchTargetModes.Builtin, null, null, ct,
            executionRequestId: request1);
        var assignment1 = new DispatchAssignment(
            AgentDispatchSourceKinds.BoardCard,
            card1,
            boardId,
            dispatch1.AssignmentRevision,
            new AgentTask
            {
                Goal = "builtin goal one",
                DisplayTitle = "Builtin one",
                Harness = "codex-cli",
            },
            dispatch1.DispatchDeadlineAt);
        var command1 = new SubmitBuiltInDispatchCommand(team.Id, request1, assignment1);

        jobs.ThrowOnEnqueue = new InvalidOperationException("queue unavailable");
        await Should.ThrowAsync<InvalidOperationException>(
            () => service.SubmitBuiltInDispatchAsync(command1, ct));

        var dispatchRow1 = await db.AgentRunDispatch.AsNoTracking()
            .SingleAsync(row => row.ExecutionRequestId == request1, ct);
        dispatchRow1.AgentHostType.ShouldBe(AgentHostTypes.BuiltIn);
        dispatchRow1.DispatchState.ShouldBe(AgentDispatchStates.Queued);
        var run1 = await db.AgentRun.AsNoTracking()
            .SingleAsync(row => row.Id == dispatchRow1.AgentRunId, ct);
        run1.Status.ShouldBe(AgentRunStatus.Queued);
        run1.AgentHostType.ShouldBe(AgentHostTypes.BuiltIn);
        var boundCard1 = await ReadCardStateAsync(card1, ct);
        boundCard1.Status.ShouldBe("InProgress");
        boundCard1.CurrentAgentRunId.ShouldBe(run1.Id);
        var boundAssignment1 = await ReadAssignmentAsync(request1, ct);
        boundAssignment1.ShouldNotBeNull();
        boundAssignment1!.CurrentAgentRunId.ShouldBe(run1.Id);

        var retry = await service.SubmitBuiltInDispatchAsync(command1, ct);
        retry.Error.ShouldBeNull();
        retry.AgentRunId.ShouldBe(run1.Id);
        jobs.Calls.Count(call => call.RunId == run1.Id).ShouldBe(1);
        jobs.Calls.Single(call => call.RunId == run1.Id).Queue
            .ShouldBe(HangfireConstants.AgentQueue);

        var trackedRun1 = await db.AgentRun.SingleAsync(row => row.Id == run1.Id, ct);
        trackedRun1.Status = AgentRunStatus.Succeeded;
        trackedRun1.CompletedAt = DateTimeOffset.UtcNow;
        trackedRun1.ResultJson = JsonSerializer.Serialize(
            new { summary = "builtin done", outcome = "completed" }, Json);
        await db.SaveChangesAsync(ct);

        (await service.SyncBuiltInDispatchesAsync(ct)).ShouldBeGreaterThanOrEqualTo(1);
        await DeliverOutboxAsync(ct);

        var deliveredCard1 = await ReadCardStateAsync(card1, ct);
        deliveredCard1.Status.ShouldBe("PendingReview");
        deliveredCard1.CompletionPolicy.ShouldBe("ExternalConfirm");
        deliveredCard1.CurrentExecutionRequestId.ShouldBeNull();
        deliveredCard1.CurrentAgentRunId.ShouldBeNull();
        deliveredCard1.DeliverySummary.ShouldBe("builtin done");
        var deliveredAssignment1 = await ReadAssignmentAsync(request1, ct);
        deliveredAssignment1.ShouldNotBeNull();
        deliveredAssignment1!.ClosedAt.ShouldNotBeNull();
        deliveredAssignment1.CloseReason.ShouldBe("Delivered");
        var events1 = await ReadBoardEventsAsync(card1, ct);
        events1.Count(item => item.EventType == "Delivered").ShouldBe(1);
        events1.Any(item => item.EventType == "Claimed").ShouldBeFalse();

        var request2 = Guid.NewGuid();
        var dispatch2 = await DispatchRequiredAsync(
            team, card2, AgentDispatchTargetModes.Builtin, null, null, ct,
            executionRequestId: request2);
        var assignment2 = new DispatchAssignment(
            AgentDispatchSourceKinds.BoardCard,
            card2,
            boardId,
            dispatch2.AssignmentRevision,
            new AgentTask
            {
                Goal = "builtin goal two",
                DisplayTitle = "Builtin two",
                Harness = "codex-cli",
            },
            dispatch2.DispatchDeadlineAt);
        var submitted2 = await service.SubmitBuiltInDispatchAsync(
            new SubmitBuiltInDispatchCommand(team.Id, request2, assignment2), ct);
        submitted2.Error.ShouldBeNull();
        var run2Id = submitted2.AgentRunId.ShouldNotBeNull();

        var cancel = await service.RequestCancelAsync(team.Id, run2Id, ct);
        cancel.Error.ShouldBeNull();
        await DeliverOutboxAsync(ct);

        var cancelledCard2 = await ReadCardStateAsync(card2, ct);
        cancelledCard2.Status.ShouldBe("PendingDispatch");
        cancelledCard2.CurrentExecutionRequestId.ShouldBeNull();
        cancelledCard2.CurrentAgentRunId.ShouldBeNull();
        var cancelledAssignment2 = await ReadAssignmentAsync(request2, ct);
        cancelledAssignment2.ShouldNotBeNull();
        cancelledAssignment2!.ClosedAt.ShouldNotBeNull();
        cancelledAssignment2.CloseReason.ShouldBe("Cancelled");
        (await ReadBoardEventsAsync(card2, ct))
            .Count(item => item.EventType == "Cancelled").ShouldBe(1);
        (await service.SyncBuiltInDispatchesAsync(ct)).ShouldBe(0);
    }

    [SkippableFact]
    public async Task Trial_request_identity_blocks_board_shadowing_and_claim_resolves_trial()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "trial", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Trial Board", "ExternalConfirm", ct);
        var card1 = await CreateCardAsync(
            team, boardId, 1, "Shadow card", "Shadow goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var card2 = await CreateCardAsync(
            team, boardId, 2, "Board card", "Board goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(1), ct);

        var trialRequest = Guid.NewGuid();
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var instance = await db.AgentInstance.SingleAsync(
                row => row.Id == device.InstanceId, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var queued = await scope.Resolve<AgentInstanceTrialStore>()
                .EnqueueAsync(instance, "trial prompt", trialRequest, ct);
            queued.ExecutionRequestId.ShouldBe(trialRequest);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        var blocked = await DispatchCardAsync(
            team, card1, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: trialRequest);
        blocked.Error.ShouldBe("Conflict");
        (await ReadCardStateAsync(card1, ct)).DispatchManaged.ShouldBeFalse();

        var boardRequest = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, card2, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: boardRequest);
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var instance = await db.AgentInstance.SingleAsync(
                row => row.Id == device.InstanceId, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var conflict = await Should.ThrowAsync<AgentInstanceException>(
                () => scope.Resolve<AgentInstanceTrialStore>()
                    .EnqueueAsync(instance, "shadow attempt", boardRequest, ct));
            conflict.Kind.ShouldBe(FailureKind.Conflict);
            await transaction.RollbackAsync(ct);
        }

        var verified = await VerifyDeviceAsync(device.RawToken!, ct);
        using (var scope = _fixture.BeginScope())
        {
            var claim = await scope.Resolve<IAgentDispatchService>().ClaimAsync(
                verified,
                new ClaimDispatchCommand(trialRequest, Guid.NewGuid(), AgentClaimModes.Auto),
                ct);
            claim.Error.ShouldBeNull();
            claim.Lease.ShouldNotBeNull();
            claim.Task.ShouldNotBeNull();
            claim.Task!.Goal.ShouldBe("trial prompt");
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_unclaimed_dispatch_can_be_replaced_even_when_a_claim_was_waiting(bool concurrentClaim)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);
        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "offline", autoAccept: true);
        var instance = await VerifyDeviceAsync(device.RawToken!, ct);
        var board = await CreateBoardAsync(team, "Offline", "ExternalConfirm", ct);
        var card = await CreateCardAsync(team, board, 1, "Card", "Goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var first = await DispatchRequiredAsync(team, card, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            deadline: DateTimeOffset.UtcNow.AddSeconds(2));
        (await DispatchCardAsync(team, card, AgentDispatchTargetModes.Member, team.Owner, null, ct))
            .Error.ShouldBe("AlreadyDispatched");
        using var scope = _fixture.BeginScope();
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, "SELECT id FROM board_card WHERE id = @id FOR UPDATE", ct, ("id", card));
        var claim = concurrentClaim ? scope.Resolve<IAgentDispatchService>().ClaimAsync(instance,
            new(first.ExecutionRequestId, Guid.NewGuid(), AgentClaimModes.Auto), ct) : null;
        await WaitPastDeadlineAsync(connection, transaction, first.DispatchDeadlineAt, concurrentClaim, ct);
        var next = DispatchCardAsync(team, card, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        await transaction.CommitAsync(ct);
        if (claim != null) (await claim).Error.ShouldBe("Stale");
        var replacement = await next;
        replacement.Error.ShouldBeNull();
        var current = replacement.Dispatch.ShouldNotBeNull();
        current.AssignmentRevision.ShouldBe(first.AssignmentRevision + 1);
        (await ReadCardStateAsync(card, ct)).CurrentExecutionRequestId.ShouldBe(current.ExecutionRequestId);
        var old = (await ReadAssignmentAsync(first.ExecutionRequestId, ct)).ShouldNotBeNull();
        old.ClosedAt.ShouldNotBeNull();
        old.CloseReason.ShouldBe("Expired");
        old.CurrentAgentRunId.ShouldBeNull();
        (await CountRunsForCardAsync(card, ct)).ShouldBe(0);
    }

    [SkippableFact]
    public async Task Builtin_submit_waiting_for_card_lock_rechecks_deadline_before_binding()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);
        var team = await BoardTeam.CreateAsync(_fixture);
        var board = await CreateBoardAsync(team, "Expiry", "ExternalConfirm", ct);
        var card = await CreateCardAsync(team, board, 1, "Card", "Goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        using var scope = _fixture.BeginScopeAs(team.Owner, team.Id);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        jobs.Reset();
        using var manual = jobs.ManualExecution();
        var dispatch = await DispatchRequiredAsync(team, card, AgentDispatchTargetModes.Builtin, null, null, ct,
            deadline: DateTimeOffset.UtcNow.AddSeconds(2));
        var assignment = new DispatchAssignment(AgentDispatchSourceKinds.BoardCard, card, board,
            dispatch.AssignmentRevision, new AgentTask { Goal = "Builtin", Harness = "codex-cli" }, dispatch.DispatchDeadlineAt);
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, "SELECT id FROM board_card WHERE id = @id FOR UPDATE", ct, ("id", card));
        var submit = scope.Resolve<IAgentDispatchService>().SubmitBuiltInDispatchAsync(
            new(team.Id, dispatch.ExecutionRequestId, assignment), ct);
        await WaitPastDeadlineAsync(connection, transaction, dispatch.DispatchDeadlineAt, true, ct);
        await transaction.CommitAsync(ct);
        (await submit).Error.ShouldBe("Stale");
        (await db.AgentRun.AnyAsync(row => row.TeamId == team.Id, ct)).ShouldBeFalse();
        (await CountRunsForCardAsync(card, ct)).ShouldBe(0);
        (await ReadCardStateAsync(card, ct)).CurrentAgentRunId.ShouldBeNull();
        jobs.Calls.ShouldBeEmpty();
    }

    private static async Task WaitPastDeadlineAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        DateTimeOffset deadline, bool expectWaiter, CancellationToken ct)
    {
        if (expectWaiter)
        {
            while (!await ReadScalarAsync<bool>(connection, transaction,
                "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid)))", ct))
            {
                DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "截止前应有另一事务等待卡片行锁");
                await Task.Delay(20, ct);
            }
        }
        await ExecuteAsync(connection, transaction,
            "SELECT pg_sleep(GREATEST(0, EXTRACT(EPOCH FROM @deadline - clock_timestamp())))", ct, ("deadline", deadline));
    }

    [SkippableFact]
    public async Task Board_replay_reuses_default_deadline_without_extending_or_redispatching()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);
        var team = await BoardTeam.CreateAsync(_fixture);
        var boardId = await CreateBoardAsync(team, "Replay", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(team, boardId, 1, "Card", "Goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var command = new CreateBoardDispatchCommand(team.Id, cardId, Guid.NewGuid(),
            AgentDispatchTargetModes.Member, team.Owner, null, null, null, null, team.Owner);
        using var scope = _fixture.BeginScope();
        var service = scope.Resolve<BoardDispatchLifecycleService>();
        var first = (await service.CreateAsync(command, ct)).Dispatch.ShouldNotBeNull();
        var retry = await service.CreateAsync(command, ct);
        retry.Error.ShouldBeNull();
        retry.Dispatch.ShouldBe(first);
        (await service.CreateAsync(command with { DispatchDeadlineAt = first.DispatchDeadlineAt.AddMinutes(1) }, ct))
            .Error.ShouldBe("Conflict");
        (await service.CloseAsync(new(team.Id, first.ExecutionRequestId, "Withdrawn", true), ct)).Error.ShouldBeNull();
        var history = (await service.CreateAsync(command, ct)).Dispatch.ShouldNotBeNull();
        history.DispatchDeadlineAt.ShouldBe(first.DispatchDeadlineAt);
        history.ClosedAt.ShouldNotBeNull();
        (await ReadBoardEventsAsync(cardId, ct)).Count(row => row.EventType == "Dispatched").ShouldBe(1);
    }

    [SkippableFact]
    public async Task Board_request_id_replay_is_scoped_to_team_board_and_card()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var otherTeam = await BoardTeam.CreateAsync(_fixture);
        var boardId = await CreateBoardAsync(team, "Identity Board", "ExternalConfirm", ct);
        var otherBoardId = await CreateBoardAsync(team, "Other Board", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Identity card", "Identity goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var otherCardId = await CreateCardAsync(
            team, otherBoardId, 1, "Other card", "Other goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(1), ct);
        var foreignBoardId = await CreateBoardAsync(otherTeam, "Foreign Board", "ExternalConfirm", ct);
        var foreignCardId = await CreateCardAsync(
            otherTeam, foreignBoardId, 1, "Foreign card", "Foreign goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var requestId = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);

        await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Builtin, null, null, ct, requestId, deadline);

        (await DispatchCardAsync(
            team, otherCardId, AgentDispatchTargetModes.Builtin, null, null, ct, requestId, deadline)).Error.ShouldBe("Conflict");
        (await DispatchCardAsync(
            otherTeam, foreignCardId, AgentDispatchTargetModes.Builtin, null, null, ct, requestId, deadline)).Error.ShouldBe("Conflict");
        (await DispatchCardAsync(
            otherTeam, cardId, AgentDispatchTargetModes.Builtin, null, null, ct, requestId, deadline)).Error.ShouldBe("NotFound");
        (await ReadCardStateAsync(otherCardId, ct)).CurrentExecutionRequestId.ShouldBeNull();
        (await ReadCardStateAsync(foreignCardId, ct)).CurrentExecutionRequestId.ShouldBeNull();

        var original = await ReadAssignmentAsync(requestId, ct);
        original.ShouldNotBeNull();
        original!.TeamId.ShouldBe(team.Id);
        original.BoardId.ShouldBe(boardId);
        original.CardId.ShouldBe(cardId);
    }

    [SkippableFact]
    public async Task Retryable_auto_claim_rejection_is_pushed_again_after_capacity_returns()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "retry-busy", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Retry Board", "ExternalConfirm", ct);
        var busyCardId = await CreateCardAsync(
            team, boardId, 1, "Busy card", "Busy goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var retryCardId = await CreateCardAsync(
            team, boardId, 2, "Retry card", "Retry goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow.AddSeconds(1), ct);
        var busyRequestId = Guid.NewGuid();
        var retryRequestId = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, busyCardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: busyRequestId);
        await DispatchRequiredAsync(
            team, retryCardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: retryRequestId);

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var client = await WsTestClient.ConnectAsync(
            WsUri(host), device.RawToken!, ct);

        async Task ReceiveExactWorkAsync(Guid expectedRequestId)
        {
            var frame = await client.ReceiveAsync(
                candidate => candidate.Type == "WorkAvailable"
                    && candidate.Payload.TryGetProperty("executionRequestId", out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetGuid() == expectedRequestId,
                ct);
            frame.Payload.EnumerateObject().Count().ShouldBe(1);
        }

        await ReceiveExactWorkAsync(busyRequestId);
        await ReceiveExactWorkAsync(retryRequestId);
        var verified = await VerifyDeviceAsync(device.RawToken!, ct);
        using var competing = _fixture.BeginScope();
        var service = competing.Resolve<IAgentDispatchService>();
        var busyLease = (await service.ClaimAsync(verified,
            new(busyRequestId, Guid.NewGuid(), AgentClaimModes.Auto), ct)).Lease.ShouldNotBeNull();

        var blocked = await ClaimAsync(
            client, retryRequestId, AgentClaimModes.Auto, Guid.NewGuid(), ct);
        blocked.Payload.GetProperty("error").GetString()
            .ShouldBe(BoardDispatchEligibility.InstanceBusy);

        var released = await service.ReleaseBeforeStartAsync(verified,
            new(busyLease.AgentRunId, busyLease.LeaseId, busyLease.LeaseGeneration, "retry"), ct);
        released.Error.ShouldBeNull();
        await DeliverOutboxAsync(ct);

        await client.SendHeartbeatAsync(ct);
        await ReceiveExactWorkAsync(retryRequestId);
        client.Received.Count(frame => frame.Type == "WorkAvailable"
            && frame.Payload.GetProperty("executionRequestId").GetGuid() == retryRequestId).ShouldBe(2);
    }

    [SkippableFact]
    public async Task Close_rechecks_the_locked_run_terminal_state()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "close-terminal", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Close Board", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Close card", "Close goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var requestId = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestId);
        var verified = await VerifyDeviceAsync(device.RawToken!, ct);

        Guid runId;
        using (var claimScope = _fixture.BeginScope())
        {
            runId = (await claimScope.Resolve<IAgentDispatchService>().ClaimAsync(
                verified, new(requestId, Guid.NewGuid(), AgentClaimModes.Auto), ct))
                .Lease.ShouldNotBeNull().AgentRunId;
        }

        using (var closeScope = _fixture.BeginScope())
        {
            var close = await closeScope.Resolve<BoardDispatchLifecycleService>().CloseAsync(
                new(team.Id, requestId, "Delivered", false), ct);
            close.Error.ShouldBe("Conflict");
        }

        var card = await ReadCardStateAsync(cardId, ct);
        card.CurrentExecutionRequestId.ShouldBe(requestId);
        card.CurrentAgentRunId.ShouldBe(runId);
        var assignment = await ReadAssignmentAsync(requestId, ct);
        assignment.ShouldNotBeNull();
        assignment!.ClosedAt.ShouldBeNull();
    }

    [SkippableFact]
    public async Task Delivered_wakes_real_board_card_wait_once()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        using (var check = _fixture.BeginScope())
        {
            var notifiers = check.Resolve<IEnumerable<IBoardExecutionEventCommittedNotifier>>().ToArray();
            Skip.If(
                notifiers.Length == 0,
                "未加载 A 侧 board.wait_card 通知器，跳过真实等待唤醒用例。");
        }

        var team = await BoardTeam.CreateAsync(_fixture);
        var device = await RegisterDeviceAsync(team, "wait", autoAccept: true);
        var boardId = await CreateBoardAsync(team, "Wait Board", "ExternalConfirm", ct);
        var cardId = await CreateCardAsync(
            team, boardId, 1, "Wait card", "Wait goal", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);

        Guid workflowId;
        using (var scope = _fixture.BeginScopeAs(team.Owner, team.Id))
        {
            workflowId = await scope.Resolve<IMediator>().Send(new CreateWorkflowCommand
            {
                Name = $"board-wait-{Guid.NewGuid():N}",
                Definition = WorkflowsTestSeed.MinimalDefinition(),
                Activations = [],
                Enabled = true,
            }, ct);
        }
        var workflowRunId = await WorkflowsTestSeed.SeedManualRunAsync(
            _fixture, workflowId, team.Id);
        var waitId = Guid.NewGuid();
        using (var scope = _fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var workflowRun = await db.WorkflowRun.SingleAsync(
                row => row.Id == workflowRunId, ct);
            workflowRun.Status = WorkflowRunStatus.Suspended;
            db.WorkflowRunWait.Add(new WorkflowRunWait
            {
                Id = waitId,
                RunId = workflowRunId,
                NodeId = "wait_card",
                IterationKey = string.Empty,
                WaitKind = "BoardCard",
                Token = cardId.ToString(),
                Status = WorkflowWaitStatuses.Pending,
                PayloadJson = """{"waitFor":"Delivered"}""",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }

        using var root = _fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, null, ct);
        await using var client = await WsTestClient.ConnectAsync(
            WsUri(host), device.RawToken!, ct);
        await client.SendHeartbeatAsync(ct);

        var requestId = Guid.NewGuid();
        await DispatchRequiredAsync(
            team, cardId, AgentDispatchTargetModes.Member, team.Owner, null, ct,
            executionRequestId: requestId);
        await ReceiveWorkAvailableAsync(client, requestId, ct);
        var lease = LeaseFrom(await ClaimAsync(
            client, requestId, AgentClaimModes.Auto, Guid.NewGuid(), ct));
        await GrantStartAsync(client, lease, ct);
        await MarkStartedAsync(client, lease, "session-wait", ct);
        (await CompleteAsync(
                client,
                lease,
                AgentRunStatus.Succeeded,
                new { summary = "wait satisfied", outcome = "completed" },
                ct))
            .ShouldBeNull();

        using (var jobsScope = _fixture.BeginScope())
        using (jobsScope.Resolve<InMemoryBackgroundJobClient>().ManualExecution())
        {
            await DeliverOutboxAsync(ct);
            (await DeliverOutboxAsync(ct)).ShouldBe(0);
        }

        using var verify = _fixture.BeginScope();
        var verifyDb = verify.Resolve<CodeSpaceDbContext>();
        var wait = await verifyDb.WorkflowRunWait.AsNoTracking()
            .SingleAsync(row => row.Id == waitId, ct);
        wait.Status.ShouldBe(WorkflowWaitStatuses.Resolved);
        wait.ResolvedAt.ShouldNotBeNull();
        using (var payload = JsonDocument.Parse(wait.PayloadJson!))
        {
            payload.RootElement.GetProperty("status").GetString().ShouldBe("PendingReview");
            payload.RootElement.GetProperty("card").GetProperty("id").GetGuid().ShouldBe(cardId);
        }
        (await verifyDb.WorkflowRun.AsNoTracking()
            .SingleAsync(row => row.Id == workflowRunId, ct)).Status
            .ShouldBe(WorkflowRunStatus.Enqueued);
    }

    private async Task EnsureBoardSchemaAsync(CancellationToken cancellationToken)
    {
        var directory = Environment.GetEnvironmentVariable(ASqlDirectoryEnvironmentVariable);
        IReadOnlyList<(string Name, string Path)> scripts = [];
        if (directory is not null)
            scripts = ValidateAScriptInputDirectory(directory);

        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            transaction,
            "SELECT pg_advisory_xact_lock(hashtext('codespace.wp5.agent_instance_board_flow.install'))",
            cancellationToken);

        var boardSchemaPresent = await ReadScalarAsync<bool>(
            connection,
            transaction,
            """
            SELECT to_regclass('board_card') IS NOT NULL
               AND to_regclass('board') IS NOT NULL
               AND to_regclass('board_group') IS NOT NULL
               AND to_regclass('board_card_event') IS NOT NULL
            """,
            cancellationToken);
        var platformSchemaPresent = await ReadScalarAsync<bool>(
            connection,
            transaction,
            """
            SELECT to_regclass('agent_dispatch_request') IS NOT NULL
               AND to_regclass('agent_dispatch_board_assignment') IS NOT NULL
               AND to_regclass('agent_dispatch_board_receipt') IS NOT NULL
            """,
            cancellationToken);
        platformSchemaPresent.ShouldBeTrue(
            "B 侧 WP5 分派、版本与回执表必须由生产迁移创建。");

        if (!boardSchemaPresent)
        {
            if (directory is null)
            {
                Skip.If(
                    true,
                    $"{ASqlDirectoryEnvironmentVariable} 未设置且当前独立测试库未安装真实看板表，跳过真实看板联调用例。");
                throw new InvalidOperationException("Skip.If 未终止测试。");
            }

            // 夹具已通过生产 DbUp 执行 0266；后装看板时不能手工调用安装函数。
            var upgrade = DbUp.DeployChanges.To.PostgresqlDatabase(_fixture.ConnectionString)
                .WithScripts(scripts.Select(script => new DbUp.Engine.SqlScript(script.Name, File.ReadAllText(script.Path))))
                .WithVariablesDisabled().WithTransaction().Build().PerformUpgrade();
            upgrade.Successful.ShouldBeTrue(upgrade.Error?.ToString());
            new DbUpRunner(_fixture.ConnectionString).Run();
        }

        (await ReadScalarAsync<bool>(connection, transaction, """
            SELECT EXISTS (SELECT FROM pg_attribute WHERE attrelid = 'board_card'::regclass
                           AND attname = 'dispatch_managed' AND NOT attisdropped)
               AND (SELECT count(*) FROM pg_trigger WHERE tgrelid = 'board_card'::regclass
                    AND tgname IN ('trg_board_card_dispatch_guard', 'trg_board_card_dispatch_sync')) = 2
            """, cancellationToken)).ShouldBeTrue("看板迁移后必须自动补装派工列和两个触发器");
        await transaction.CommitAsync(cancellationToken);
    }

    private static IReadOnlyList<(string Name, string Path)> ValidateAScriptInputDirectory(
        string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException(
                $"{ASqlDirectoryEnvironmentVariable} 已设置但为空。");
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(
                $"{ASqlDirectoryEnvironmentVariable} 指向的目录不存在：{directory}");

        var files = Directory
            .EnumerateFiles(directory, "*.sql", SearchOption.TopDirectoryOnly)
            .Select(path => (Name: Path.GetFileName(path), Path: path))
            .Where(item => item.Name is not null)
            .ToDictionary(item => item.Name!, item => item.Path, StringComparer.Ordinal);

        var missing = ExpectedAScripts.Keys
            .Except(files.Keys, StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"{ASqlDirectoryEnvironmentVariable} 缺少 A 组迁移脚本：{string.Join(", ", missing)}");

        var unexpected = files.Keys
            .Except(ExpectedAScripts.Keys, StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (unexpected.Length > 0)
            throw new InvalidOperationException(
                $"{ASqlDirectoryEnvironmentVariable} 包含未预期的 SQL 脚本：{string.Join(", ", unexpected)}");

        var validated = new List<(string Name, string Path)>(ExpectedAScripts.Count);
        foreach (var (name, expectedHash) in ExpectedAScripts)
        {
            var path = files[name];
            var actualHash = Convert
                .ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
                .ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"{ASqlDirectoryEnvironmentVariable} 中脚本 SH" + $"-256 指纹不匹配：{name}");
            validated.Add((name, path));
        }
        return validated;
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T> ReadScalarAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<Guid> CreateBoardAsync(
        BoardTeam team,
        string name,
        string completionPolicy,
        CancellationToken cancellationToken)
    {
        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO board_group
                (id, team_id, slug, name, created_date, created_by, last_modified_date, last_modified_by)
            VALUES
                (@groupId, @teamId, @slug, @name, @now, @owner, @now, @owner)
            """,
            cancellationToken,
            ("@groupId", groupId),
            ("@teamId", team.Id),
            ("@slug", $"group-{groupId:N}"),
            ("@name", name),
            ("@now", now),
            ("@owner", team.Owner));
        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO board
                (id, team_id, group_id, slug, name, default_completion_policy,
                 default_lease_ttl_seconds, next_card_number, sort_order,
                 created_date, created_by, last_modified_date, last_modified_by)
            VALUES
                (@boardId, @teamId, @groupId, 'board', @name, @policy,
                 1800, 1, 0, @now, @owner, @now, @owner)
            """,
            cancellationToken,
            ("@boardId", boardId),
            ("@teamId", team.Id),
            ("@groupId", groupId),
            ("@name", name),
            ("@policy", completionPolicy),
            ("@now", now),
            ("@owner", team.Owner));
        await transaction.CommitAsync(cancellationToken);
        return boardId;
    }

    private async Task<Guid> CreateCardAsync(
        BoardTeam team,
        Guid boardId,
        int cardNumber,
        string title,
        string descriptionMd,
        string labelsJson,
        Guid? repositoryId,
        string completionPolicy,
        DateTimeOffset createdDate,
        CancellationToken cancellationToken)
    {
        var cardId = Guid.NewGuid();
        await using var connection = await OpenConnectionAsync();
        await ExecuteAsync(
            connection,
            null,
            """
            INSERT INTO board_card
                (id, team_id, board_id, card_number, title, description_md, status,
                 completion_policy, labels_jsonb, repository_id, created_date, created_by,
                 last_modified_date, last_modified_by)
            VALUES
                (@id, @teamId, @boardId, @cardNumber, @title, @description, 'PendingDispatch',
                 @policy, CAST(@labels AS jsonb), @repositoryId, @createdDate, @owner,
                 @createdDate, @owner)
            """,
            cancellationToken,
            ("@id", cardId),
            ("@teamId", team.Id),
            ("@boardId", boardId),
            ("@cardNumber", cardNumber),
            ("@title", title),
            ("@description", descriptionMd),
            ("@policy", completionPolicy),
            ("@labels", labelsJson),
            ("@repositoryId", repositoryId),
            ("@createdDate", createdDate),
            ("@owner", team.Owner));
        return cardId;
    }

    private async Task<BoardDispatchView> DispatchRequiredAsync(
        BoardTeam team,
        Guid cardId,
        string targetMode,
        Guid? targetUserId,
        Guid? targetInstanceId,
        CancellationToken cancellationToken,
        Guid? executionRequestId = null,
        DateTimeOffset? deadline = null,
        string? commitSha = null,
        string? acceptanceCriteria = null)
    {
        var result = await DispatchCardAsync(
            team,
            cardId,
            targetMode,
            targetUserId,
            targetInstanceId,
            cancellationToken,
            executionRequestId,
            deadline,
            commitSha,
            acceptanceCriteria);
        result.Error.ShouldBeNull();
        return result.Dispatch.ShouldNotBeNull();
    }

    private async Task<BoardDispatchMutationResult> DispatchCardAsync(
        BoardTeam team,
        Guid cardId,
        string targetMode,
        Guid? targetUserId,
        Guid? targetInstanceId,
        CancellationToken cancellationToken,
        Guid? executionRequestId = null,
        DateTimeOffset? deadline = null,
        string? commitSha = null,
        string? acceptanceCriteria = null)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<BoardDispatchLifecycleService>().CreateAsync(
            new CreateBoardDispatchCommand(
                team.Id,
                cardId,
                executionRequestId,
                targetMode,
                targetUserId,
                targetInstanceId,
                deadline ?? DateTimeOffset.UtcNow.AddMinutes(10),
                commitSha,
                acceptanceCriteria,
                team.Owner),
            cancellationToken);
    }

    private async Task<CardState> ReadCardStateAsync(
        Guid cardId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var json = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'status', status,
                'completionPolicy', completion_policy,
                'currentExecutionRequestId', current_execution_request_id,
                'assignmentRevision', assignment_revision,
                'currentAgentRunId', current_agent_run_id,
                'activeLeaseId', active_lease_id,
                'deliveredAt', delivered_at,
                'completedAt', completed_at,
                'deliverySummary', delivery_summary,
                'prUrl', pr_url,
                'dispatchManaged', dispatch_managed,
                'dispatchClosedReason', dispatch_closed_reason,
                'dispatchCommitSha', dispatch_commit_sha,
                'dispatchAcceptanceCriteria', dispatch_acceptance_criteria
            )::text AS "Value"
            FROM board_card
            WHERE id = {cardId}
            """).SingleAsync(cancellationToken);
        return JsonSerializer.Deserialize<CardState>(json, Json)!;
    }

    private async Task<IReadOnlyList<BoardEventRow>> ReadBoardEventsAsync(
        Guid cardId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'eventType', event_type,
                'actorType', actor_type,
                'bodyMd', body_md,
                'payloadJson', payload_jsonb::text,
                'createdDate', created_date
            )::text AS "Value"
            FROM board_card_event
            WHERE card_id = {cardId}
            ORDER BY sequence, id
            """).ToListAsync(cancellationToken);
        return rows
            .Select(row => JsonSerializer.Deserialize<BoardEventRow>(row, Json)!)
            .ToArray();
    }

    private async Task<AgentDispatchBoardAssignment?> ReadAssignmentAsync(
        Guid executionRequestId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>()
            .AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.ExecutionRequestId == executionRequestId,
                cancellationToken);
    }

    private async Task<IReadOnlyList<AgentDispatchBoardReceipt>> ReadReceiptsAsync(
        Guid agentRunId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>()
            .AgentDispatchBoardReceipt.AsNoTracking()
            .Where(row => row.AgentRunId == agentRunId)
            .OrderBy(row => row.EventSeq)
            .ToListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<AgentRunDispatchEvent>> ReadDispatchEventsAsync(
        Guid agentRunId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>()
            .AgentRunDispatchEvent.AsNoTracking()
            .Where(row => row.AgentRunId == agentRunId)
            .OrderBy(row => row.EventSeq)
            .ToListAsync(cancellationToken);
    }

    private async Task<AgentRunDispatch> ReadDispatchAsync(
        Guid agentRunId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>()
            .AgentRunDispatch.AsNoTracking()
            .SingleAsync(row => row.AgentRunId == agentRunId, cancellationToken);
    }

    private async Task<AgentRun> ReadRunAsync(
        Guid agentRunId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>()
            .AgentRun.AsNoTracking()
            .SingleAsync(row => row.Id == agentRunId, cancellationToken);
    }

    private async Task<int> CountRunsForCardAsync(
        Guid cardId,
        CancellationToken cancellationToken) =>
        await CountRowsAsync(
            """
            SELECT count(*)::int
            FROM agent_run_dispatch
            WHERE source_kind = 'BoardCard' AND source_id = @cardId
            """,
            cancellationToken,
            ("@cardId", cardId));

    private async Task<int> CountRowsAsync(
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenConnectionAsync();
        return await ReadScalarAsync<int>(
            connection, null, sql, cancellationToken, parameters);
    }

    private async Task<string> ReadRepositoryFullPathAsync(
        Guid repositoryId,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return await scope.Resolve<CodeSpaceDbContext>().Repository.AsNoTracking()
            .Where(row => row.Id == repositoryId)
            .Select(row => row.FullPath)
            .SingleAsync(cancellationToken);
    }

    private async Task<AgentInstanceBoardTaskPage> QueryBoardTasksAsync(
        BoardTeam team,
        Guid actor,
        Guid instanceId,
        Guid? boardId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScopeAs(actor, team.Id);
        return await scope.Resolve<IMediator>().Send(
            new ListAgentInstanceBoardTasksQuery(instanceId, boardId, cursor, limit),
            cancellationToken);
    }

    private static async Task ShouldThrowAgentInstanceAsync(
        Func<Task> action,
        FailureKind kind)
    {
        var error = await Should.ThrowAsync<AgentInstanceException>(action);
        error.Kind.ShouldBe(kind);
    }

    private static async Task<AgentInstanceBindingResult> RegisterDeviceAsync(
        BoardTeam team,
        string key,
        bool autoAccept = false)
    {
        var binding = await team.Send(team.Binding(key, autoAccept));
        binding.RawToken.ShouldNotBeNull();
        return binding;
    }

    private async Task<AuthenticatedAgentInstance> VerifyDeviceAsync(
        string rawToken,
        CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        return (await scope.Resolve<IAgentInstanceAuthVerifier>()
            .VerifyTokenAsync(rawToken, cancellationToken)).ShouldNotBeNull();
    }

    private async Task<int> DeliverOutboxAsync(
        CancellationToken cancellationToken,
        IBoardExecutionEventCommittedNotifier? observer = null)
    {
        using var scope = observer is null
            ? _fixture.BeginScope()
            : _fixture.BeginScope(builder =>
                builder.RegisterInstance(observer).As<IBoardExecutionEventCommittedNotifier>());
        return await scope.Resolve<AgentDispatchOutboxService>()
            .DeliverPendingBoardEventsAsync(cancellationToken);
    }

    private async Task ExpireLeaseAsync(Guid agentRunId, CancellationToken cancellationToken)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_run_dispatch
            SET lease_expires_at = {DateTimeOffset.UtcNow.AddMinutes(-1)}
            WHERE agent_run_id = {agentRunId}
            """, cancellationToken);
    }

    private async Task<WebApplication> StartBindingHostAsync(
        ILifetimeScope root,
        IAgentInstanceConnectionRegistry? registry,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["AgentInstances:BoardTaskHeartbeatScanSeconds"] = "0";
        builder.Services.AddSingleton(
            registry ?? root.Resolve<IAgentInstanceConnectionRegistry>());
        builder.Services.AddScoped(_ => _fixture.BeginScope());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<IAgentInstanceAuthVerifier>());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<IAgentInstancePresenceRecorder>());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<IAgentDispatchService>());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<CodeSpaceDbContext>());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<AgentInstanceTrialStore>());
        builder.Services.AddScoped(provider =>
            provider.GetRequiredService<ILifetimeScope>().Resolve<BoardDispatchLifecycleService>());
        var host = builder.Build();
        host.UseAgentInstanceWebSockets();
        await host.StartAsync(cancellationToken);
        return host;
    }

    private static Uri WsUri(WebApplication host) =>
        new UriBuilder(host.Urls.Single())
        {
            Scheme = "ws",
            Path = "/ws/agent-instances",
        }.Uri;

    private static async Task<WsEnvelope> ClaimAsync(
        WsTestClient client,
        Guid executionRequestId,
        string mode,
        Guid claimRequestId,
        CancellationToken cancellationToken)
    {
        var frame = await client.ExchangeAsync(
            "Claim",
            new ClaimRequest(executionRequestId, claimRequestId, mode),
            cancellationToken);
        frame.Type.ShouldBe("ClaimAck");
        return frame;
    }

    private static DispatchLease LeaseFrom(WsEnvelope claimAck) =>
        claimAck.Payload.GetProperty("lease")
            .Deserialize<DispatchLease>(WsEnvelope.JsonOptions)
            .ShouldNotBeNull();

    private static AgentTask TaskFrom(WsEnvelope claimAck) =>
        claimAck.Payload.GetProperty("task")
            .Deserialize<AgentTask>(WsEnvelope.JsonOptions)
            .ShouldNotBeNull();

    private static async Task GrantStartAsync(
        WsTestClient client,
        DispatchLease lease,
        CancellationToken cancellationToken)
    {
        var response = await client.ExchangeAsync(
            "GrantStart",
            new GrantStartRequest(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration),
            cancellationToken);
        response.Type.ShouldBe("StartGranted");
        response.Payload.GetProperty("error").GetString().ShouldBeNull();
    }

    private static async Task MarkStartedAsync(
        WsTestClient client,
        DispatchLease lease,
        string sessionRef,
        CancellationToken cancellationToken)
    {
        var response = await client.ExchangeAsync(
            "RunStarted",
            new RunStartedNotice(
                lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, sessionRef),
            cancellationToken);
        response.Type.ShouldBe("RunStartedAck");
        response.Payload.GetProperty("error").GetString().ShouldBeNull();
    }

    private static async Task<string?> CompleteAsync(
        WsTestClient client,
        DispatchLease lease,
        AgentRunStatus status,
        object result,
        CancellationToken cancellationToken)
    {
        var response = await client.ExchangeAsync(
            "RunCompleted",
            new RunCompletedNotice(
                lease.AgentRunId,
                lease.LeaseId,
                lease.LeaseGeneration,
                status,
                JsonSerializer.SerializeToElement(result, Json)),
            cancellationToken);
        response.Type.ShouldBe("RunCompletedAck");
        return response.Payload.GetProperty("error").GetString();
    }

    private static async Task<Guid> ReceiveWorkAvailableAsync(
        WsTestClient client,
        Guid expectedRequestId,
        CancellationToken cancellationToken)
    {
        var frame = await client.ReceiveAsync(
            candidate => candidate.Type == "WorkAvailable",
            cancellationToken);
        frame.Payload.EnumerateObject().Count().ShouldBe(1);
        var actual = frame.Payload.GetProperty("executionRequestId").GetGuid();
        actual.ShouldBe(expectedRequestId);
        return actual;
    }

    private sealed record CardState(
        string Status,
        string CompletionPolicy,
        Guid? CurrentExecutionRequestId,
        long AssignmentRevision,
        Guid? CurrentAgentRunId,
        Guid? ActiveLeaseId,
        DateTimeOffset? DeliveredAt,
        DateTimeOffset? CompletedAt,
        string? DeliverySummary,
        string? PrUrl,
        bool DispatchManaged,
        string? DispatchClosedReason,
        string? DispatchCommitSha,
        string? DispatchAcceptanceCriteria);

    private sealed record BoardEventRow(
        string EventType,
        string ActorType,
        string? BodyMd,
        string PayloadJson,
        DateTimeOffset CreatedDate);

    private sealed class RecordingCommittedNotifier(
        Func<Guid, Guid, CancellationToken, Task>? onNotify = null)
        : IBoardExecutionEventCommittedNotifier
    {
        private readonly List<(Guid TeamId, Guid CardId)> _calls = [];

        public IReadOnlyList<(Guid TeamId, Guid CardId)> Calls
        {
            get
            {
                lock (_calls)
                    return _calls.ToArray();
            }
        }

        public Task NotifyCardChangedAsync(
            Guid teamId,
            Guid cardId,
            CancellationToken cancellationToken)
        {
            lock (_calls)
                _calls.Add((teamId, cardId));
            return onNotify?.Invoke(teamId, cardId, cancellationToken) ?? Task.CompletedTask;
        }
    }

    private sealed class BoardTeam
    {
        private readonly PostgresFixture _fixture;

        public required Guid Id { get; init; }
        public required Guid Owner { get; init; }
        public required Guid Member { get; init; }
        public required Guid Admin { get; init; }
        public required Guid Viewer { get; init; }
        public required Guid Repository { get; init; }

        private BoardTeam(PostgresFixture fixture)
        {
            _fixture = fixture;
        }

        public static async Task<BoardTeam> CreateAsync(PostgresFixture fixture)
        {
            var (teamId, ownerId) = await WorkflowsTestSeed.SeedTeamAsync(fixture);
            var memberId = Guid.NewGuid();
            var adminId = Guid.NewGuid();
            var viewerId = Guid.NewGuid();
            using (var scope = fixture.BeginScope())
            {
                var db = scope.Resolve<CodeSpaceDbContext>();
                AddUser(db, teamId, memberId, TeamRole.Member);
                AddUser(db, teamId, adminId, TeamRole.Admin);
                AddUser(db, teamId, viewerId, TeamRole.Viewer);
                await db.SaveChangesAsync();
            }
            var repositoryId = await AgentInstanceSeed.CreateRepositoryAsync(fixture, teamId);
            return new BoardTeam(fixture)
            {
                Id = teamId,
                Owner = ownerId,
                Member = memberId,
                Admin = adminId,
                Viewer = viewerId,
                Repository = repositoryId,
            };
        }

        public RegisterAgentInstanceCommand Binding(string key, bool autoAccept = false) => new()
        {
            HostAppId = "codex",
            HostAppName = "Codex",
            BindingKey = key,
            Os = "linux",
            Harness = "codex-cli",
            RepositoryIds = [Repository],
            AutoAcceptEnabled = autoAccept,
        };

        public async Task<T> Send<T>(IRequest<T> request, Guid? actor = null)
        {
            using var scope = _fixture.BeginScopeAs(actor ?? Owner, Id);
            return await scope.Resolve<IMediator>().Send(request);
        }

        private static void AddUser(
            CodeSpaceDbContext db,
            Guid teamId,
            Guid userId,
            TeamRole role)
        {
            db.User.Add(new User
            {
                Id = userId,
                Name = $"user-{userId:N}",
                Email = $"{userId:N}@test.local",
            });
            db.TeamMembership.Add(new TeamMembership
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                UserId = userId,
                Role = role,
            });
        }
    }

    private sealed class WsTestClient : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly Channel<WsEnvelope> _frames =
            Channel.CreateUnbounded<WsEnvelope>();
        private readonly CancellationTokenSource _readerCancellation;
        private readonly List<WsEnvelope> _buffered = [];
        private readonly List<WsEnvelope> _received = [];
        private Task _reader = Task.CompletedTask;

        private WsTestClient(CancellationToken timeout)
        {
            _readerCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(timeout);
        }

        public IReadOnlyList<WsEnvelope> Received
        {
            get
            {
                lock (_received)
                    return _received.ToArray();
            }
        }

        public static async Task<WsTestClient> ConnectAsync(
            Uri uri,
            string token,
            CancellationToken cancellationToken)
        {
            var client = new WsTestClient(cancellationToken);
            await client._socket.ConnectAsync(uri, cancellationToken);
            client._reader = client.ReadLoopAsync();
            var requestId = await client.SendFrameAsync(
                "Authenticate", new { token }, cancellationToken);
            var ack = await client.ReceiveByRequestIdAsync(requestId, cancellationToken);
            ack.Type.ShouldBe("AuthenticateAck");
            ack.Payload.GetProperty("error").GetString().ShouldBeNull();
            return client;
        }

        public async Task<WsEnvelope> ExchangeAsync(
            string type,
            object payload,
            CancellationToken cancellationToken)
        {
            var requestId = await SendFrameAsync(type, payload, cancellationToken);
            var response = await ReceiveByRequestIdAsync(requestId, cancellationToken);
            response.ProtocolVersion.ShouldBe(1);
            return response;
        }

        public async Task<string> SendFrameAsync(
            string type,
            object payload,
            CancellationToken cancellationToken)
        {
            var requestId = Guid.NewGuid().ToString("N");
            var frame = WsEnvelope.Create(type, requestId, payload);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions);
            await _socket.SendAsync(
                bytes,
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken);
            return requestId;
        }

        public async Task SendHeartbeatAsync(CancellationToken cancellationToken)
        {
            var requestId = await SendFrameAsync("Heartbeat", new { }, cancellationToken);
            var ack = await ReceiveByRequestIdAsync(requestId, cancellationToken);
            ack.Type.ShouldBe("HeartbeatAck");
            ack.Payload.GetProperty("error").GetString().ShouldBeNull();
        }

        public Task<WsEnvelope> ReceiveByRequestIdAsync(
            string requestId,
            CancellationToken cancellationToken) =>
            ReceiveAsync(
                frame => string.Equals(frame.RequestId, requestId, StringComparison.Ordinal),
                cancellationToken);

        public async Task<WsEnvelope> ReceiveNextAsync(CancellationToken cancellationToken)
        {
            lock (_buffered)
            {
                if (_buffered.Count > 0)
                {
                    var item = _buffered[0];
                    _buffered.RemoveAt(0);
                    return item;
                }
            }
            while (await _frames.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_frames.Reader.TryRead(out var frame))
                    return frame;
            }
            throw new InvalidOperationException("WebSocket 在收到下一帧前关闭。");
        }

        public async Task<WsEnvelope> ReceiveAsync(
            Func<WsEnvelope, bool> predicate,
            CancellationToken cancellationToken)
        {
            lock (_buffered)
            {
                var index = _buffered.FindIndex(frame => predicate(frame));
                if (index >= 0)
                {
                    var item = _buffered[index];
                    _buffered.RemoveAt(index);
                    return item;
                }
            }
            while (await _frames.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_frames.Reader.TryRead(out var frame))
                {
                    if (predicate(frame))
                        return frame;
                    lock (_buffered)
                        _buffered.Add(frame);
                }
            }
            throw new InvalidOperationException("WebSocket 在收到目标帧前关闭。");
        }

        private async Task ReadLoopAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    var count = 0;
                    ValueWebSocketReceiveResult part;
                    do
                    {
                        part = await _socket.ReceiveAsync(
                            buffer.AsMemory(count), _readerCancellation.Token);
                        if (part.MessageType == WebSocketMessageType.Close)
                        {
                            _frames.Writer.TryComplete();
                            return;
                        }
                        count += part.Count;
                    } while (!part.EndOfMessage);

                    var frame = JsonSerializer.Deserialize<WsEnvelope>(
                        buffer.AsSpan(0, count), WsEnvelope.JsonOptions);
                    if (frame is null)
                        continue;
                    lock (_received)
                        _received.Add(frame);
                    await _frames.Writer.WriteAsync(frame, _readerCancellation.Token);
                }
            }
            catch (OperationCanceledException) when (_readerCancellation.IsCancellationRequested)
            {
            }
            catch (WebSocketException)
            {
            }
            catch (Exception error)
            {
                _frames.Writer.TryComplete(error);
                return;
            }
            finally
            {
                _frames.Writer.TryComplete();
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (var close = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await _socket.CloseAsync(
                            WebSocketCloseStatus.NormalClosure, null, close.Token);
                    }
                    catch (Exception error) when (error is WebSocketException or OperationCanceledException)
                    {
                    }
                }
            }
            _readerCancellation.Cancel();
            _socket.Abort();
            _socket.Dispose();
            try
            {
                await _reader;
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException)
            {
            }
            _readerCancellation.Dispose();
        }
    }

    [SkippableFact]
    public async Task Require_label_match_blocks_untagged_member_dispatch_but_allows_tagged_and_instance_dispatch()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        await EnsureBoardSchemaAsync(ct);

        var team = await BoardTeam.CreateAsync(_fixture);
        var specialist = await RegisterDeviceAsync(team, "specialist-fe", autoAccept: true);
        await team.Send(new ChangeAgentInstanceStateCommand(
            specialist.InstanceId, 1, "settings",
            DisplayName: "FE Specialist", RequireLabelMatch: true));
        await team.Send(new ReplaceAgentInstanceLabelsCommand(
            specialist.InstanceId, 2, ["frontend"]));

        var boardId = await CreateBoardAsync(team, "Routing Board", "ExternalConfirm", ct);
        var untaggedMemberCard = await CreateCardAsync(
            team, boardId, 1, "Untagged member card", "Goal 1", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var taggedMemberCard = await CreateCardAsync(
            team, boardId, 2, "Tagged member card", "Goal 2", "[\"frontend\"]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);
        var untaggedInstanceCard = await CreateCardAsync(
            team, boardId, 3, "Untagged instance card", "Goal 3", "[]", null,
            "ExternalConfirm", DateTimeOffset.UtcNow, ct);

        var untaggedDispatch = await DispatchRequiredAsync(team, untaggedMemberCard, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        var taggedDispatch = await DispatchRequiredAsync(team, taggedMemberCard, AgentDispatchTargetModes.Member, team.Owner, null, ct);
        var instanceDispatch = await DispatchRequiredAsync(team, untaggedInstanceCard, AgentDispatchTargetModes.Instance, null, specialist.InstanceId, ct);

        var tasks = await team.Send(new ListAgentInstanceBoardTasksQuery(specialist.InstanceId, boardId, null, 20));
        var byCard = tasks.Items.ToDictionary(x => x.CardId);

        byCard[untaggedMemberCard].CanClaim.ShouldBeFalse();
        byCard[untaggedMemberCard].IneligibleReason.ShouldBe(BoardDispatchEligibility.LabelMismatch);
        byCard[taggedMemberCard].CanClaim.ShouldBeTrue();
        byCard[untaggedInstanceCard].CanClaim.ShouldBeTrue();

        // CheckClaimAsync and ListPendingNotificationsAsync enforce the same requireLabelMatch rule.
        var verified = await VerifyDeviceAsync(specialist.RawToken!, ct);
        using var scope = _fixture.BeginScope();
        var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();
        var db = scope.Resolve<CodeSpaceDbContext>();

        var notifications = await lifecycle.ListPendingNotificationsAsync(verified, null, ct);
        notifications.Ids.ShouldNotContain(untaggedDispatch.ExecutionRequestId);
        notifications.Ids.ShouldContain(taggedDispatch.ExecutionRequestId);
        notifications.Ids.ShouldContain(instanceDispatch.ExecutionRequestId);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var untaggedClaim = await lifecycle.CheckClaimAsync(
            new AgentInstanceEligibilityQuery(verified, untaggedDispatch.ExecutionRequestId, AgentClaimModes.Auto), ct);
        untaggedClaim.Assignment.ShouldBeNull();
        untaggedClaim.Error.ShouldBe(BoardDispatchEligibility.LabelMismatch);

        var taggedClaim = await lifecycle.CheckClaimAsync(
            new AgentInstanceEligibilityQuery(verified, taggedDispatch.ExecutionRequestId, AgentClaimModes.Auto), ct);
        taggedClaim.Error.ShouldBeNull();
        taggedClaim.Assignment.ShouldNotBeNull();

        var instanceClaim = await lifecycle.CheckClaimAsync(
            new AgentInstanceEligibilityQuery(verified, instanceDispatch.ExecutionRequestId, AgentClaimModes.Auto), ct);
        instanceClaim.Error.ShouldBeNull();
        instanceClaim.Assignment.ShouldNotBeNull();
        await tx.RollbackAsync(ct);
    }
}
