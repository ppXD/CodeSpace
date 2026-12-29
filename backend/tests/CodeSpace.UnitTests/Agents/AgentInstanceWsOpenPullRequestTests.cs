using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

[Trait("Category", "Unit")]
public sealed class AgentInstanceWsOpenPullRequestTests
{
    private sealed class FakeBoardPullRequestService : IBoardPullRequestService
    {
        public int CallCount { get; private set; }
        public OpenBoardCardPullRequestInput? LastInput { get; private set; }
        public Func<OpenBoardCardPullRequestInput, CancellationToken, Task<OpenBoardCardPullRequestResult>> Handler { get; set; } =
            (input, _) => Task.FromResult(new OpenBoardCardPullRequestResult
            {
                PrUrl = "https://github.com/acme/repo/pull/42",
                Number = 42,
                SourceBranch = input.SourceBranch,
                TargetBranch = input.TargetBranch ?? "main",
                Reused = false,
            });

        public Task<OpenBoardCardPullRequestResult> OpenForCardAsync(
            OpenBoardCardPullRequestInput input,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastInput = input;
            return Handler(input, cancellationToken);
        }
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly IContainer _container;
        public ILifetimeScope Scope { get; }
        public CodeSpaceDbContext Db { get; }
        public FakeBoardPullRequestService PullRequests { get; } = new();
        public AgentDispatchService Service { get; }

        public TestFixture()
        {
            var dbName = $"agent-ws-open-pr-{Guid.NewGuid():N}";
            var options = new DbContextOptionsBuilder<CodeSpaceDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;

            var builder = new ContainerBuilder();
            builder.Register(_ => new CodeSpaceDbContext(options)).AsSelf().InstancePerLifetimeScope();
            builder.RegisterInstance(PullRequests).As<IBoardPullRequestService>();
            _container = builder.Build();
            Scope = _container.BeginLifetimeScope();
            Db = Scope.Resolve<CodeSpaceDbContext>();
            Service = new AgentDispatchService(Scope);
        }

        public ValueTask DisposeAsync()
        {
            Scope.Dispose();
            _container.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static AuthenticatedAgentInstance MakeInstance(
        Guid? teamId = null,
        Guid? instanceId = null,
        string lifecycleStatus = "Active") =>
        new(
            AgentInstanceId: instanceId ?? Guid.NewGuid(),
            TeamId: teamId ?? Guid.NewGuid(),
            OwnerUserId: Guid.NewGuid(),
            AgentHostType: AgentHostTypes.Client,
            Harness: "codex-cli",
            DriverKey: "codex",
            Os: "darwin",
            Model: null,
            LifecycleStatus: lifecycleStatus,
            AutoAcceptEnabled: true);

    private static AgentRunDispatch SeedDispatch(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid instanceId,
        Guid cardId,
        string sourceKind = AgentDispatchSourceKinds.BoardCard,
        string dispatchState = AgentDispatchStates.Started,
        long leaseGeneration = 2,
        Guid? leaseId = null,
        DateTimeOffset? leaseExpiresAt = null)
    {
        var dispatch = new AgentRunDispatch
        {
            AgentRunId = Guid.NewGuid(),
            TeamId = teamId,
            AgentHostType = AgentHostTypes.Client,
            AgentInstanceId = instanceId,
            SourceKind = sourceKind,
            SourceId = cardId,
            BoardId = sourceKind == AgentDispatchSourceKinds.BoardCard ? Guid.NewGuid() : null,
            ExecutionRequestId = Guid.NewGuid(),
            AssignmentRevision = sourceKind == AgentDispatchSourceKinds.BoardCard ? 1 : null,
            RequestFingerprint = [1, 2, 3],
            DispatchState = dispatchState,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            DispatchDeadlineAt = DateTimeOffset.UtcNow.AddHours(1),
            LeaseGeneration = leaseGeneration,
            LeaseId = leaseId ?? Guid.NewGuid(),
            LeaseExpiresAt = leaseExpiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10),
        };
        db.AgentRunDispatch.Add(dispatch);
        return dispatch;
    }

    [Theory]
    [InlineData("stale_generation")]
    [InlineData("wrong_lease_id")]
    [InlineData("expired_lease")]
    [InlineData("wrong_instance")]
    [InlineData("wrong_team")]
    public async Task Rejects_stale_lease_generation_or_wrong_instance_without_calling_pr_service(string scenario)
    {
        await using var fixture = new TestFixture();
        var teamId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var dispatch = SeedDispatch(
            fixture.Db,
            teamId,
            instanceId,
            Guid.NewGuid(),
            leaseGeneration: 3,
            leaseExpiresAt: scenario == "expired_lease"
                ? DateTimeOffset.UtcNow.AddSeconds(-1)
                : DateTimeOffset.UtcNow.AddMinutes(10));
        await fixture.Db.SaveChangesAsync();

        var caller = MakeInstance(
            teamId: scenario == "wrong_team" ? Guid.NewGuid() : teamId,
            instanceId: scenario == "wrong_instance" ? Guid.NewGuid() : instanceId);

        var command = new OpenPullRequestCommand(
            AgentRunId: dispatch.AgentRunId,
            LeaseId: scenario == "wrong_lease_id" ? Guid.NewGuid() : dispatch.LeaseId!.Value,
            LeaseGeneration: scenario == "stale_generation" ? 2 : 3,
            SourceBranch: "codespace/card-1",
            Title: "Implement feature");

        var result = await fixture.Service.OpenPullRequestAsync(caller, command, CancellationToken.None);

        result.Error.ShouldNotBeNullOrWhiteSpace();
        result.PrUrl.ShouldBeNull();
        fixture.PullRequests.CallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(AgentDispatchSourceKinds.Trial, AgentDispatchStates.Started)]
    [InlineData(AgentDispatchSourceKinds.BoardCard, AgentDispatchStates.Settled)]
    [InlineData(AgentDispatchSourceKinds.BoardCard, AgentDispatchStates.Uncertain)]
    [InlineData(AgentDispatchSourceKinds.BoardCard, AgentDispatchStates.Queued)]
    public async Task Rejects_non_board_or_settled_run(string sourceKind, string dispatchState)
    {
        await using var fixture = new TestFixture();
        var instance = MakeInstance();
        var dispatch = SeedDispatch(
            fixture.Db,
            instance.TeamId,
            instance.AgentInstanceId,
            Guid.NewGuid(),
            sourceKind: sourceKind,
            dispatchState: dispatchState);
        await fixture.Db.SaveChangesAsync();

        var command = new OpenPullRequestCommand(
            AgentRunId: dispatch.AgentRunId,
            LeaseId: dispatch.LeaseId!.Value,
            LeaseGeneration: dispatch.LeaseGeneration,
            SourceBranch: "codespace/card-2",
            Title: "Implement feature");

        var result = await fixture.Service.OpenPullRequestAsync(instance, command, CancellationToken.None);

        result.Error.ShouldNotBeNullOrWhiteSpace();
        result.PrUrl.ShouldBeNull();
        fixture.PullRequests.CallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("feature/no-prefix", "Valid title")]
    [InlineData("codespace/", "Valid title")]
    [InlineData("codespace/has space", "Valid title")]
    [InlineData("", "Valid title")]
    [InlineData("codespace/card-3", "")]
    [InlineData("codespace/card-3", "   ")]
    public async Task Rejects_invalid_branch_prefix_or_empty_title(string sourceBranch, string title)
    {
        await using var fixture = new TestFixture();
        var instance = MakeInstance();
        var dispatch = SeedDispatch(
            fixture.Db,
            instance.TeamId,
            instance.AgentInstanceId,
            Guid.NewGuid());
        await fixture.Db.SaveChangesAsync();

        var command = new OpenPullRequestCommand(
            AgentRunId: dispatch.AgentRunId,
            LeaseId: dispatch.LeaseId!.Value,
            LeaseGeneration: dispatch.LeaseGeneration,
            SourceBranch: sourceBranch,
            Title: title);

        var result = await fixture.Service.OpenPullRequestAsync(instance, command, CancellationToken.None);

        result.Error.ShouldNotBeNullOrWhiteSpace();
        result.PrUrl.ShouldBeNull();
        fixture.PullRequests.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Delegates_to_board_pr_service_using_server_resolved_team_and_card_and_returns_ack()
    {
        await using var fixture = new TestFixture();
        var instance = MakeInstance();
        var realCardId = Guid.NewGuid();
        var dispatch = SeedDispatch(
            fixture.Db,
            instance.TeamId,
            instance.AgentInstanceId,
            realCardId,
            dispatchState: AgentDispatchStates.Leased);
        await fixture.Db.SaveChangesAsync();

        fixture.PullRequests.Handler = (input, _) => Task.FromResult(new OpenBoardCardPullRequestResult
        {
            PrUrl = "https://gitlab.example.com/acme/repo/-/merge_requests/19",
            Number = 19,
            SourceBranch = input.SourceBranch,
            TargetBranch = "develop",
            Reused = true,
        });

        var spoofedTeamId = Guid.NewGuid();
        var spoofedRepositoryId = Guid.NewGuid();
        var payloadJson = JsonSerializer.Serialize(new
        {
            agentRunId = dispatch.AgentRunId,
            leaseId = dispatch.LeaseId!.Value,
            leaseGeneration = dispatch.LeaseGeneration.ToString(),
            teamId = spoofedTeamId,
            repositoryId = spoofedRepositoryId,
            sourceBranch = "codespace/card-19",
            targetBranch = "develop",
            title = "  Deliver card 19  ",
            body = "Summary",
            draft = true,
        }, WsEnvelope.JsonOptions);

        var command = JsonSerializer.Deserialize<OpenPullRequestCommand>(payloadJson, WsEnvelope.JsonOptions)!;
        var result = await fixture.Service.OpenPullRequestAsync(instance, command, CancellationToken.None);

        result.Error.ShouldBeNull();
        result.PrUrl.ShouldBe("https://gitlab.example.com/acme/repo/-/merge_requests/19");
        result.Number.ShouldBe(19);
        result.Reused.ShouldBeTrue();
        result.TargetBranch.ShouldBe("develop");

        fixture.PullRequests.CallCount.ShouldBe(1);
        fixture.PullRequests.LastInput.ShouldNotBeNull();
        fixture.PullRequests.LastInput.TeamId.ShouldBe(instance.TeamId);
        fixture.PullRequests.LastInput.TeamId.ShouldNotBe(spoofedTeamId);
        fixture.PullRequests.LastInput.CardId.ShouldBe(realCardId);
        fixture.PullRequests.LastInput.SourceBranch.ShouldBe("codespace/card-19");
        fixture.PullRequests.LastInput.TargetBranch.ShouldBe("develop");
        fixture.PullRequests.LastInput.Title.ShouldBe("Deliver card 19");
        fixture.PullRequests.LastInput.Body.ShouldBe("Summary");
        fixture.PullRequests.LastInput.Draft.ShouldBe(true);
        fixture.PullRequests.LastInput.ActorUserId.ShouldBeNull();
        fixture.PullRequests.LastInput.ActorLabel.ShouldStartWith("agent:");
    }

    [Fact]
    public async Task Returns_structured_error_when_board_pr_service_throws()
    {
        await using var fixture = new TestFixture();
        var instance = MakeInstance();
        var dispatch = SeedDispatch(
            fixture.Db,
            instance.TeamId,
            instance.AgentInstanceId,
            Guid.NewGuid(),
            dispatchState: AgentDispatchStates.StartGranted);
        await fixture.Db.SaveChangesAsync();

        fixture.PullRequests.Handler = (_, _) =>
            throw new BoardException(FailureKind.Forbidden, FailureCodes.ProviderUnauthorized, "仓库凭据缺少写权限。");

        var command = new OpenPullRequestCommand(
            AgentRunId: dispatch.AgentRunId,
            LeaseId: dispatch.LeaseId!.Value,
            LeaseGeneration: dispatch.LeaseGeneration,
            SourceBranch: "codespace/card-err",
            Title: "Fail gracefully");

        var result = await fixture.Service.OpenPullRequestAsync(instance, command, CancellationToken.None);

        result.Error.ShouldBe("仓库凭据缺少写权限。");
        result.PrUrl.ShouldBeNull();
        result.Number.ShouldBeNull();
    }

    [Fact]
    public void Envelope_roundtrips_with_protocol_version_1()
    {
        var request = new OpenPullRequestRequest(
            AgentRunId: Guid.NewGuid(),
            LeaseId: Guid.NewGuid(),
            LeaseGeneration: 12,
            SourceBranch: "codespace/card-77",
            Title: "Open PR",
            TargetBranch: "main",
            Body: "Body",
            Draft: true);

        var frame = WsEnvelope.Create("OpenPullRequest", "req-77", request);
        frame.ProtocolVersion.ShouldBe(1);
        frame.Payload.GetProperty("leaseGeneration").ValueKind.ShouldBe(JsonValueKind.String);
        frame.Payload.GetProperty("leaseGeneration").GetString().ShouldBe("12");

        var roundtripped = JsonSerializer.Deserialize<WsEnvelope>(
            JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions),
            WsEnvelope.JsonOptions)!;
        roundtripped.Type.ShouldBe("OpenPullRequest");
        roundtripped.RequestId.ShouldBe("req-77");
        roundtripped.ProtocolVersion.ShouldBe(1);

        var decoded = roundtripped.Payload.Deserialize<OpenPullRequestRequest>(WsEnvelope.JsonOptions)!;
        decoded.ShouldBe(request);

        var ack = new OpenPullRequestAck(null, "https://github.com/acme/repo/pull/77", 77, true, "main");
        var ackFrame = WsEnvelope.Create("OpenPullRequestAck", "req-77", ack);
        ackFrame.ProtocolVersion.ShouldBe(1);
        ackFrame.Payload.Deserialize<OpenPullRequestAck>(WsEnvelope.JsonOptions).ShouldBe(ack);
    }
}
