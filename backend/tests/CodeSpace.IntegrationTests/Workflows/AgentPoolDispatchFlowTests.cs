using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentPoolDispatchFlowTests(PostgresFixture fixture)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(45);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class RecordingConnectionRegistry(
        IReadOnlyDictionary<Guid, Func<bool>>? handlers = null) : IAgentInstanceConnectionRegistry
    {
        public List<(Guid InstanceId, WsEnvelope Envelope)> Attempts { get; } = [];
        public List<(Guid InstanceId, WsEnvelope Envelope)> Delivered { get; } = [];

        public IDisposable Register(Guid agentInstanceId, Func<WsEnvelope, CancellationToken, Task> send, Action disconnect) =>
            NoopDisposable.Instance;

        public Task<bool> TryPushAsync(Guid agentInstanceId, WsEnvelope envelope, CancellationToken cancellationToken)
        {
            Attempts.Add((agentInstanceId, envelope));
            if (handlers is not null && handlers.TryGetValue(agentInstanceId, out var handler))
            {
                var ok = handler();
                if (ok) Delivered.Add((agentInstanceId, envelope));
                return Task.FromResult(ok);
            }

            Delivered.Add((agentInstanceId, envelope));
            return Task.FromResult(true);
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private async Task<(Guid InstanceId, AuthenticatedAgentInstance Auth)> CreatePoolMemberAsync(
        DeviceTeam team,
        string bindingKey,
        Guid poolId,
        Guid? ownerUserId = null,
        string harness = "codex-cli",
        int maxConcurrentRuns = 2,
        string dispatchScope = AgentInstanceDispatchScopes.TeamPool,
        bool autoAcceptEnabled = true,
        bool addToPool = true,
        bool online = true,
        DateTimeOffset? lastSeenAt = null,
        IReadOnlyList<Guid>? mappedRepositoryIds = null,
        string profileSummaryJson = "{}",
        IReadOnlyList<string>? labels = null,
        IReadOnlyList<Guid>? grantedRepositoryIds = null)
    {
        var owner = ownerUserId ?? team.Member;
        var repoIds = grantedRepositoryIds ?? [team.Repository];
        var binding = await team.Send(
            team.Binding(bindingKey) with
            {
                Harness = harness,
                AutoAcceptEnabled = autoAcceptEnabled,
                RepositoryIds = repoIds,
            },
            owner);

        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var entity = await db.AgentInstance.SingleAsync(i => i.Id == binding.InstanceId);
        entity.MaxConcurrentRuns = maxConcurrentRuns;
        entity.DispatchScope = dispatchScope;
        entity.ProfileSummaryJson = profileSummaryJson;

        if (online)
        {
            var seenAt = lastSeenAt ?? DateTimeOffset.UtcNow;
            db.AgentInstancePresence.Add(new AgentInstancePresence
            {
                TeamId = team.Id,
                AgentInstanceId = binding.InstanceId,
                LastSeenAt = seenAt,
                DeviceLabel = bindingKey,
                ReportedCapabilitiesJson = mappedRepositoryIds is null
                    ? "{}"
                    : AgentInstanceProfileMetadata.SerializeReportedCapabilities(mappedRepositoryIds, seenAt),
            });
        }

        if (labels is { Count: > 0 })
        {
            foreach (var label in labels)
            {
                db.AgentInstanceLabel.Add(new AgentInstanceLabel
                {
                    TeamId = team.Id,
                    AgentInstanceId = binding.InstanceId,
                    LabelKey = label,
                });
            }
        }

        if (addToPool)
        {
            db.AgentPoolMember.Add(new AgentPoolMember
            {
                TeamId = team.Id,
                PoolId = poolId,
                AgentInstanceId = binding.InstanceId,
                Weight = 100,
                AddedBy = team.Admin,
                CreatedDate = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        var auth = new AuthenticatedAgentInstance(
            entity.Id, team.Id, owner, entity.AgentHostType, entity.Harness, entity.DriverKey,
            entity.Os ?? "linux", entity.Model, entity.LifecycleStatus, entity.AutoAcceptEnabled);
        return (entity.Id, auth);
    }

    private async Task<Guid> CreatePoolAsync(
        DeviceTeam team,
        string name,
        string slug,
        BoardDispatchSelector? defaultSelector = null)
    {
        var created = await team.Send(new CreateAgentPoolCommand
        {
            Name = name,
            Slug = slug,
            RoutingStrategy = AgentPoolRoutingStrategies.LeastBusy,
            DefaultSelector = defaultSelector,
        }, team.Admin);
        return created.Id;
    }

    private async Task<Guid> CreateBoardAsync(DeviceTeam team, CancellationToken ct)
    {
        using var scope = fixture.BeginScope();
        var boards = scope.Resolve<IBoardService>();
        var group = await boards.CreateGroupAsync(team.Id, new CreateBoardGroupInput
        {
            Name = $"Pool Group {Guid.NewGuid():N}",
        }, team.Admin, ct);
        var board = await boards.CreateBoardAsync(team.Id, new CreateBoardInput
        {
            GroupId = group.Id,
            Name = "Pool Board",
            DefaultCompletionPolicy = BoardCompletionPolicy.ExternalConfirm,
        }, team.Admin, ct);
        return board.Id;
    }

    private async Task<Guid> CreateCardAsync(
        DeviceTeam team,
        Guid boardId,
        string title,
        Guid? repositoryId,
        IReadOnlyList<string>? labels,
        CancellationToken ct)
    {
        using var scope = fixture.BeginScope();
        var boards = scope.Resolve<IBoardService>();
        var created = await boards.CreateCardAsync(team.Id, new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = title,
            DescriptionMd = title,
            Labels = labels,
            SplitMode = "single",
            RepositoryId = repositoryId,
        }, BoardActor.User(team.Admin, "Admin"), ct);
        return created.Card.Id;
    }

    private async Task<BoardDispatchView> DispatchPoolCardAsync(
        DeviceTeam team,
        Guid cardId,
        Guid poolId,
        BoardDispatchSelector? selector = null,
        Guid? executionRequestId = null,
        CancellationToken ct = default)
    {
        using var scope = fixture.BeginScope();
        var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();
        var result = await lifecycle.CreateAsync(new CreateBoardDispatchCommand(
            team.Id,
            cardId,
            executionRequestId ?? Guid.NewGuid(),
            AgentDispatchTargetModes.Pool,
            TargetUserId: null,
            TargetAgentInstanceId: null,
            DispatchDeadlineAt: DateTimeOffset.UtcNow.AddMinutes(15),
            CommitSha: null,
            AcceptanceCriteria: null,
            ActorUserId: team.Admin,
            TargetAgentPoolId: poolId,
            DispatchSelector: selector), ct);
        result.Error.ShouldBeNull();
        return result.Dispatch.ShouldNotBeNull();
    }

    private async Task<ClaimDispatchResult> ClaimAsync(
        AuthenticatedAgentInstance auth,
        Guid executionRequestId,
        string mode,
        CancellationToken ct)
    {
        using var scope = fixture.BeginScope();
        return await scope.Resolve<IAgentDispatchService>().ClaimAsync(
            auth,
            new ClaimDispatchCommand(executionRequestId, Guid.NewGuid(), mode),
            ct);
    }

    private async Task SeedActiveDispatchSlotAsync(DeviceTeam team, Guid instanceId, CancellationToken ct)
    {
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        db.AgentRun.Add(new AgentRun
        {
            Id = runId,
            TeamId = team.Id,
            Harness = "codex-cli",
            AgentHostType = AgentHostTypes.Client,
            AgentInstanceId = instanceId,
            AgentInstanceSnapshotJson = "{}",
            Status = AgentRunStatus.Running,
            TaskJson = JsonSerializer.Serialize(new AgentTask { Goal = "busy", Harness = "codex-cli" }, Json),
        });
        db.AgentDispatchRequest.Add(new AgentDispatchRequest
        {
            ExecutionRequestId = requestId,
            TeamId = team.Id,
            SourceKind = AgentDispatchSourceKinds.BoardCard,
            SourceId = cardId,
            BoardId = boardId,
            RequestFingerprint = [1],
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        db.AgentRunDispatch.Add(new AgentRunDispatch
        {
            AgentRunId = runId,
            TeamId = team.Id,
            AgentHostType = AgentHostTypes.Client,
            AgentInstanceId = instanceId,
            SourceKind = AgentDispatchSourceKinds.BoardCard,
            SourceId = cardId,
            BoardId = boardId,
            AssignmentRevision = 1,
            ExecutionRequestId = requestId,
            RequestFingerprint = [1],
            DispatchState = AgentDispatchStates.Started,
            LeaseId = Guid.NewGuid(),
            LeaseGeneration = 1,
            LeaseExpiresAt = now.AddMinutes(10),
            CreatedAt = now,
            DispatchDeadlineAt = now.AddMinutes(10),
        });
        await db.SaveChangesAsync(ct);
    }

    [SkippableFact]
    public async Task Concurrent_claims_on_pool_card_allow_exactly_one_winner()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Race Pool", $"race-{Guid.NewGuid():N}"[..16]);
        var (_, auth1) = await CreatePoolMemberAsync(team, "race-a", poolId, mappedRepositoryIds: [team.Repository]);
        var (_, auth2) = await CreatePoolMemberAsync(team, "race-b", poolId, mappedRepositoryIds: [team.Repository]);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Single winner card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(team, cardId, poolId, ct: ct);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claim1Task = Task.Run(async () =>
        {
            await startGate.Task;
            return await ClaimAsync(auth1, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct);
        }, ct);
        var claim2Task = Task.Run(async () =>
        {
            await startGate.Task;
            return await ClaimAsync(auth2, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct);
        }, ct);

        startGate.SetResult();
        var results = await Task.WhenAll(claim1Task, claim2Task);

        results.Count(r => r.Error == null && r.Lease != null).ShouldBe(1);
        results.Count(r => r.Error == "AlreadyClaimed").ShouldBe(1);
    }

    [SkippableFact]
    public async Task Targeted_push_prefers_preferred_harness_and_least_busy_and_stops_on_first_success()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Push Pool", $"push-{Guid.NewGuid():N}"[..16]);

        var (nonPreferredIdle, _) = await CreatePoolMemberAsync(
            team, "push-codex", poolId, harness: "codex-cli", maxConcurrentRuns: 4,
            mappedRepositoryIds: [team.Repository], lastSeenAt: DateTimeOffset.UtcNow);
        var (preferredBusy, _) = await CreatePoolMemberAsync(
            team, "push-claude-busy", poolId, harness: "claude-code", maxConcurrentRuns: 2,
            mappedRepositoryIds: [team.Repository], lastSeenAt: DateTimeOffset.UtcNow.AddSeconds(-5));
        await SeedActiveDispatchSlotAsync(team, preferredBusy, ct);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Preferred harness card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(
            team, cardId, poolId,
            selector: new BoardDispatchSelector { PreferredHarness = "claude-code" },
            ct: ct);

        var registry = new RecordingConnectionRegistry();
        using (var scope = fixture.BeginScope(b => b.RegisterInstance(registry).As<IAgentInstanceConnectionRegistry>()))
        {
            await scope.Resolve<BoardDispatchLifecycleService>()
                .NotifyPendingAsync(team.Id, dispatch.ExecutionRequestId, ct);
        }

        registry.Attempts.Count.ShouldBe(1);
        registry.Attempts[0].InstanceId.ShouldBe(preferredBusy);
        registry.Attempts[0].Envelope.Type.ShouldBe("WorkAvailable");
        registry.Delivered.Select(x => x.InstanceId).ShouldBe([preferredBusy]);
        registry.Attempts.ShouldNotContain(x => x.InstanceId == nonPreferredIdle);
    }

    [SkippableFact]
    public async Task Targeted_push_falls_back_when_preferred_candidate_is_disconnected_or_throws()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Fallback Pool", $"fb-{Guid.NewGuid():N}"[..16]);

        var (firstDisconnected, _) = await CreatePoolMemberAsync(
            team, "fb-1", poolId, maxConcurrentRuns: 4,
            mappedRepositoryIds: [team.Repository], lastSeenAt: DateTimeOffset.UtcNow);
        var (secondThrows, _) = await CreatePoolMemberAsync(
            team, "fb-2", poolId, maxConcurrentRuns: 2,
            mappedRepositoryIds: [team.Repository], lastSeenAt: DateTimeOffset.UtcNow);
        await SeedActiveDispatchSlotAsync(team, secondThrows, ct);
        var (thirdConnected, _) = await CreatePoolMemberAsync(
            team, "fb-3", poolId, maxConcurrentRuns: 2,
            mappedRepositoryIds: [team.Repository], lastSeenAt: DateTimeOffset.UtcNow.AddSeconds(-10));
        await SeedActiveDispatchSlotAsync(team, thirdConnected, ct);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Fallback card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(team, cardId, poolId, ct: ct);

        var registry = new RecordingConnectionRegistry(new Dictionary<Guid, Func<bool>>
        {
            [firstDisconnected] = () => false,
            [secondThrows] = () => throw new InvalidOperationException("socket reset"),
            [thirdConnected] = () => true,
        });
        using (var scope = fixture.BeginScope(b => b.RegisterInstance(registry).As<IAgentInstanceConnectionRegistry>()))
        {
            await scope.Resolve<BoardDispatchLifecycleService>()
                .NotifyPendingAsync(team.Id, dispatch.ExecutionRequestId, ct);
        }

        registry.Attempts.Select(x => x.InstanceId).ShouldBe([firstDisconnected, secondThrows, thirdConnected]);
        registry.Delivered.Select(x => x.InstanceId).ShouldBe([thirdConnected]);
    }

    [SkippableFact]
    public async Task Owner_assigned_only_and_missing_mapped_repo_members_are_excluded_from_push_and_claim()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var otherRepoId = await AgentInstanceSeed.CreateRepositoryAsync(fixture, team.Id);
        var poolId = await CreatePoolAsync(team, "Guard Pool", $"grd-{Guid.NewGuid():N}"[..16]);

        var (scopeDisabledId, scopeDisabledAuth) = await CreatePoolMemberAsync(
            team, "scope-off", poolId,
            dispatchScope: AgentInstanceDispatchScopes.OwnerAssignedOnly,
            mappedRepositoryIds: [team.Repository]);
        var (unreportedId, unreportedAuth) = await CreatePoolMemberAsync(
            team, "unreported", poolId,
            mappedRepositoryIds: null);
        var (wrongRepoId, wrongRepoAuth) = await CreatePoolMemberAsync(
            team, "wrong-repo", poolId,
            mappedRepositoryIds: [otherRepoId]);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Mapped repo card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(team, cardId, poolId, ct: ct);

        var registry = new RecordingConnectionRegistry();
        using (var scope = fixture.BeginScope(b => b.RegisterInstance(registry).As<IAgentInstanceConnectionRegistry>()))
        {
            await scope.Resolve<BoardDispatchLifecycleService>()
                .NotifyPendingAsync(team.Id, dispatch.ExecutionRequestId, ct);
        }
        registry.Attempts.ShouldBeEmpty();

        (await ClaimAsync(scopeDisabledAuth, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.PoolScopeDisabled);
        (await ClaimAsync(unreportedAuth, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.RepositoryNotMapped);
        (await ClaimAsync(wrongRepoAuth, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.RepositoryNotMapped);

        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();

            var scopeDisabledEntity = await db.AgentInstance.SingleAsync(i => i.Id == scopeDisabledId, ct);
            (await lifecycle.ListBoardTasksAsync(scopeDisabledEntity, boardId, null, 20, ct)).Items.ShouldBeEmpty();

            var unreportedEntity = await db.AgentInstance.SingleAsync(i => i.Id == unreportedId, ct);
            var unreportedPage = await lifecycle.ListBoardTasksAsync(unreportedEntity, boardId, null, 20, ct);
            var unreportedItem = unreportedPage.Items.ShouldHaveSingleItem();
            unreportedItem.CanClaim.ShouldBeFalse();
            unreportedItem.IneligibleReason.ShouldBe(BoardDispatchEligibility.RepositoryNotMapped);

            var wrongRepoEntity = await db.AgentInstance.SingleAsync(i => i.Id == wrongRepoId, ct);
            var wrongRepoPage = await lifecycle.ListBoardTasksAsync(wrongRepoEntity, boardId, null, 20, ct);
            wrongRepoPage.Items.ShouldHaveSingleItem().IneligibleReason.ShouldBe(BoardDispatchEligibility.RepositoryNotMapped);
        }
    }

    [SkippableFact]
    public async Task Manual_list_includes_pool_card_when_auto_accept_is_disabled()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Manual Pool", $"man-{Guid.NewGuid():N}"[..16]);
        var (instanceId, auth) = await CreatePoolMemberAsync(
            team, "manual-dev", poolId,
            autoAcceptEnabled: false,
            mappedRepositoryIds: [team.Repository]);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Manual pool card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(team, cardId, poolId, ct: ct);

        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var lifecycle = scope.Resolve<BoardDispatchLifecycleService>();
            var instance = await db.AgentInstance.SingleAsync(i => i.Id == instanceId, ct);
            var page = await lifecycle.ListBoardTasksAsync(instance, boardId, null, 20, ct);
            var item = page.Items.ShouldHaveSingleItem();
            item.ExecutionRequestId.ShouldBe(dispatch.ExecutionRequestId);
            item.CanClaim.ShouldBeTrue();
            item.IneligibleReason.ShouldBeNull();

            var (autoIds, _) = await lifecycle.ListPendingNotificationsAsync(auth, null, ct);
            autoIds.ShouldBeEmpty();
        }

        (await ClaimAsync(auth, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.Ineligible);
        (await ClaimAsync(auth, dispatch.ExecutionRequestId, AgentClaimModes.Manual, ct))
            .Error.ShouldBeNull();
    }

    [SkippableFact]
    public async Task Revoking_scope_membership_or_writer_role_blocks_new_pool_cards_while_inflight_run_completes()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Revoke Pool", $"rvk-{Guid.NewGuid():N}"[..16]);
        var (instanceA, authA) = await CreatePoolMemberAsync(team, "rvk-a", poolId, mappedRepositoryIds: [team.Repository]);
        var (instanceB, authB) = await CreatePoolMemberAsync(team, "rvk-b", poolId, mappedRepositoryIds: [team.Repository]);
        var secondOwner = Guid.NewGuid();
        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            db.User.Add(new User { Id = secondOwner, Name = "member-2", Email = $"{secondOwner:N}@x" });
            db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = team.Id, UserId = secondOwner, Role = TeamRole.Member });
            await db.SaveChangesAsync(ct);
        }
        var (_, authC) = await CreatePoolMemberAsync(
            team, "rvk-c", poolId, ownerUserId: secondOwner, mappedRepositoryIds: [team.Repository]);

        var boardId = await CreateBoardAsync(team, ct);
        var inflightCard = await CreateCardAsync(team, boardId, "In-flight pool card", team.Repository, null, ct);
        var inflightDispatch = await DispatchPoolCardAsync(team, inflightCard, poolId, ct: ct);

        var claimA = await ClaimAsync(authA, inflightDispatch.ExecutionRequestId, AgentClaimModes.Auto, ct);
        claimA.Error.ShouldBeNull();
        var leaseA = claimA.Lease.ShouldNotBeNull();

        using (var scope = fixture.BeginScope())
        {
            var dispatcher = scope.Resolve<IAgentDispatchService>();
            (await dispatcher.GrantStartAsync(authA, new GrantStartCommand(leaseA.AgentRunId, leaseA.LeaseId, leaseA.LeaseGeneration), ct))
                .Error.ShouldBeNull();
            (await dispatcher.MarkStartedAsync(authA, new MarkRunStartedCommand(leaseA.AgentRunId, leaseA.LeaseId, leaseA.LeaseGeneration, "ext-1"), ct))
                .Error.ShouldBeNull();
        }

        // Revoke scope on A, remove B from pool, demote secondOwner (owner of C) to Viewer.
        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var entityA = await db.AgentInstance.SingleAsync(i => i.Id == instanceA, ct);
            entityA.DispatchScope = AgentInstanceDispatchScopes.OwnerAssignedOnly;
            await db.AgentPoolMember
                .Where(m => m.TeamId == team.Id && m.PoolId == poolId && m.AgentInstanceId == instanceB)
                .ExecuteDeleteAsync(ct);
            var membershipC = await db.TeamMembership.SingleAsync(m => m.TeamId == team.Id && m.UserId == secondOwner, ct);
            membershipC.Role = TeamRole.Viewer;
            await db.SaveChangesAsync(ct);
        }

        var nextCard = await CreateCardAsync(team, boardId, "Post-revoke pool card", team.Repository, null, ct);
        var nextDispatch = await DispatchPoolCardAsync(team, nextCard, poolId, ct: ct);

        (await ClaimAsync(authA, nextDispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.PoolScopeDisabled);
        (await ClaimAsync(authB, nextDispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.NotInPool);
        (await ClaimAsync(authC, nextDispatch.ExecutionRequestId, AgentClaimModes.Auto, ct))
            .Error.ShouldBe(BoardDispatchEligibility.Ineligible);

        // In-flight run on A still completes normally.
        using (var scope = fixture.BeginScope())
        {
            var dispatcher = scope.Resolve<IAgentDispatchService>();
            var completed = await dispatcher.CompleteAsync(
                authA,
                new CompleteRunCommand(
                    leaseA.AgentRunId,
                    leaseA.LeaseId,
                    leaseA.LeaseGeneration,
                    AgentRunStatus.Succeeded,
                    JsonSerializer.SerializeToElement(new
                    {
                        summary = "Completed cleanly after scope change",
                        outcome = "completed",
                    }, Json)),
                ct);
            completed.Error.ShouldBeNull();
        }
    }

    [SkippableFact]
    public async Task Workflow_create_card_and_assign_card_support_pool_dispatch_and_idempotency()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(
            team,
            "Workflow Pool",
            $"wf-{Guid.NewGuid():N}"[..16],
            defaultSelector: new BoardDispatchSelector
            {
                Strategy = AgentPoolRoutingStrategies.LeastBusy,
                RequiredLabels = ["backend"],
                PreferredHarness = "codex-cli",
            });
        var boardId = await CreateBoardAsync(team, ct);

        var workflowScope = new NodeRunScope
        {
            Trigger = new Dictionary<string, JsonElement>(),
            Sys = new Dictionary<string, JsonElement>
            {
                [SystemScopeKeys.TeamId] = JsonSerializer.SerializeToElement(team.Id.ToString(), Json),
                [SystemScopeKeys.WorkflowRunId] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString(), Json),
            },
        };

        var createRequestId = Guid.NewGuid();
        var createInputs = new Dictionary<string, JsonElement>
        {
            ["boardId"] = JsonSerializer.SerializeToElement(boardId, Json),
            ["title"] = JsonSerializer.SerializeToElement("Pool workflow created card", Json),
            ["splitMode"] = JsonSerializer.SerializeToElement("single", Json),
            ["dispatchMode"] = JsonSerializer.SerializeToElement("Pool", Json),
            ["targetAgentPoolId"] = JsonSerializer.SerializeToElement(poolId, Json),
            ["executionRequestId"] = JsonSerializer.SerializeToElement(createRequestId, Json),
            ["dispatchSelector"] = JsonSerializer.SerializeToElement(new
            {
                preferredHarness = "claude-code",
                requiredCapabilities = new[] { "skill:git" },
            }, Json),
        };

        NodeResult createResult;
        using (var scope = fixture.BeginScope())
        {
            var node = new BoardCreateCardNode(
                scope.Resolve<IBoardService>(),
                scope.Resolve<IBoardCardDispatchService>());
            createResult = await node.RunAsync(BuildNodeContext(createInputs, workflowScope), ct);
        }

        createResult.Status.ShouldBe(NodeStatus.Success, createResult.Error);
        var createdCard = createResult.Outputs["card"];
        createdCard.GetProperty("dispatchMode").GetString().ShouldBe("Pool");
        createdCard.GetProperty("targetAgentPoolId").GetGuid().ShouldBe(poolId);
        createdCard.GetProperty("targetAgentPoolName").GetString().ShouldBe("Workflow Pool");
        var mergedSelector = createdCard.GetProperty("dispatchSelector");
        mergedSelector.GetProperty("preferredHarness").GetString().ShouldBe("claude-code");
        mergedSelector.GetProperty("requiredLabels")[0].GetString().ShouldBe("backend");
        mergedSelector.GetProperty("requiredCapabilities")[0].GetString().ShouldBe("skill:git");

        // Idempotent replay with same executionRequestId succeeds; conflicting selector fails.
        using (var scope = fixture.BeginScope())
        {
            var node = new BoardCreateCardNode(
                scope.Resolve<IBoardService>(),
                scope.Resolve<IBoardCardDispatchService>());
            var replay = await node.RunAsync(BuildNodeContext(createInputs, workflowScope), ct);
            replay.Status.ShouldBe(NodeStatus.Success, replay.Error);
            replay.Outputs["deduplicated"].GetBoolean().ShouldBeTrue();

            var conflictInputs = new Dictionary<string, JsonElement>(createInputs)
            {
                ["dispatchSelector"] = JsonSerializer.SerializeToElement(new
                {
                    preferredHarness = "codex-cli",
                }, Json),
            };
            var conflict = await node.RunAsync(BuildNodeContext(conflictInputs, workflowScope), ct);
            conflict.Status.ShouldBe(NodeStatus.Failure);
        }

        // board.assign_card also dispatches an existing PendingDispatch card to Pool mode.
        var existingCardId = await CreateCardAsync(team, boardId, "Existing card for assign", null, null, ct);
        var assignInputs = new Dictionary<string, JsonElement>
        {
            ["cardId"] = JsonSerializer.SerializeToElement(existingCardId, Json),
            ["dispatchMode"] = JsonSerializer.SerializeToElement("Pool", Json),
            ["targetAgentPoolId"] = JsonSerializer.SerializeToElement(poolId, Json),
            ["dispatchSelector"] = JsonSerializer.SerializeToElement(new
            {
                requiredLabels = new[] { "frontend" },
            }, Json),
        };

        NodeResult assignResult;
        using (var scope = fixture.BeginScope())
        {
            var node = new BoardAssignCardNode(
                scope.Resolve<IBoardService>(),
                scope.Resolve<IBoardCardDispatchService>());
            assignResult = await node.RunAsync(BuildNodeContext(assignInputs, workflowScope), ct);
        }

        assignResult.Status.ShouldBe(NodeStatus.Success, assignResult.Error);
        var assignedCard = assignResult.Outputs["card"];
        assignedCard.GetProperty("dispatchMode").GetString().ShouldBe("Pool");
        assignedCard.GetProperty("targetAgentPoolId").GetGuid().ShouldBe(poolId);
        assignedCard.GetProperty("targetAgentPoolName").GetString().ShouldBe("Workflow Pool");
        assignedCard.GetProperty("dispatchSelector").GetProperty("requiredLabels")[0].GetString().ShouldBe("frontend");
        assignedCard.GetProperty("dispatchSelector").GetProperty("preferredHarness").GetString().ShouldBe("codex-cli");
    }

    [SkippableFact]
    public async Task Pool_assignment_released_before_start_creates_replacement_preserving_pool_and_selector()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(
            team,
            "Release Pool",
            $"rel-{Guid.NewGuid():N}"[..16],
            defaultSelector: new BoardDispatchSelector
            {
                Strategy = AgentPoolRoutingStrategies.LeastBusy,
                RequiredLabels = ["backend"],
                PreferredHarness = "codex-cli",
            });
        var (memberId, auth) = await CreatePoolMemberAsync(
            team,
            "rel-a",
            poolId,
            mappedRepositoryIds: [team.Repository],
            labels: ["backend"],
            profileSummaryJson: """{"skillNames":["git"]}""");

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Requeue pool card", team.Repository, null, ct);
        var initial = await DispatchPoolCardAsync(
            team,
            cardId,
            poolId,
            selector: new BoardDispatchSelector { RequiredCapabilities = ["skill:git"] },
            ct: ct);

        var claim = await ClaimAsync(auth, initial.ExecutionRequestId, AgentClaimModes.Auto, ct);
        claim.Error.ShouldBeNull();
        var lease = claim.Lease.ShouldNotBeNull();

        using (var scope = fixture.BeginScope())
        {
            var released = await scope.Resolve<IAgentDispatchService>().ReleaseBeforeStartAsync(
                auth,
                new ReleaseBeforeStartCommand(lease.AgentRunId, lease.LeaseId, lease.LeaseGeneration, "retry"),
                ct);
            released.Error.ShouldBeNull();
        }

        var registry = new RecordingConnectionRegistry();
        using (var scope = fixture.BeginScope(b => b.RegisterInstance(registry).As<IAgentInstanceConnectionRegistry>()))
        {
            await scope.Resolve<AgentDispatchOutboxService>().DeliverPendingBoardEventsAsync(ct);
        }

        using (var scope = fixture.BeginScope())
        {
            var db = scope.Resolve<CodeSpaceDbContext>();
            var card = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardId, ct);
            card.Status.ShouldBe(BoardCardStatus.PendingDispatch);
            card.DispatchMode.ShouldBe(AgentDispatchTargetModes.Pool);
            card.TargetAgentPoolId.ShouldBe(poolId);
            card.AssignmentRevision.ShouldBe(initial.AssignmentRevision + 1);
            card.CurrentExecutionRequestId.ShouldNotBeNull();
            card.CurrentExecutionRequestId.ShouldNotBe(initial.ExecutionRequestId);
            card.CurrentAgentRunId.ShouldBeNull();

            var oldAssignment = await db.AgentDispatchBoardAssignment.AsNoTracking()
                .SingleAsync(a => a.ExecutionRequestId == initial.ExecutionRequestId, ct);
            oldAssignment.ClosedAt.ShouldNotBeNull();
            oldAssignment.CloseReason.ShouldBe(AgentDispatchEventKinds.ReleasedBeforeStart);

            var replacementId = card.CurrentExecutionRequestId!.Value;
            var replacement = await db.AgentDispatchBoardAssignment.AsNoTracking()
                .SingleAsync(a => a.ExecutionRequestId == replacementId, ct);
            replacement.DispatchMode.ShouldBe(AgentDispatchTargetModes.Pool);
            replacement.TargetAgentPoolId.ShouldBe(poolId);
            replacement.TargetAssigneeUserId.ShouldBeNull();
            replacement.TargetAgentInstanceId.ShouldBeNull();
            replacement.AssignmentRevision.ShouldBe(initial.AssignmentRevision + 1);
            replacement.ClosedAt.ShouldBeNull();

            var parsedSelector = BoardDispatchSelector.Parse(replacement.DispatchSelectorJson).ShouldNotBeNull();
            parsedSelector.Strategy.ShouldBe(AgentPoolRoutingStrategies.LeastBusy);
            parsedSelector.RequiredLabels.ShouldBe(["backend"]);
            parsedSelector.PreferredHarness.ShouldBe("codex-cli");
            parsedSelector.RequiredCapabilities.ShouldBe(["skill:git"]);

            var cardSelector = BoardDispatchSelector.Parse(card.DispatchSelectorJson).ShouldNotBeNull();
            BoardDispatchSelector.Serialize(cardSelector).ShouldBe(BoardDispatchSelector.Serialize(parsedSelector));

            registry.Delivered.Count.ShouldBe(1);
            registry.Delivered[0].InstanceId.ShouldBe(memberId);
            registry.Delivered[0].Envelope.Type.ShouldBe("WorkAvailable");
            registry.Delivered[0].Envelope.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(replacementId);

            var reclaim = await ClaimAsync(auth, replacementId, AgentClaimModes.Auto, ct);
            reclaim.Error.ShouldBeNull();
            reclaim.Lease.ShouldNotBeNull();
        }
    }

    [SkippableFact]
    public async Task Non_pool_member_waiting_on_claimed_pool_card_lock_returns_not_in_pool()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "LockWait Pool", $"lkw-{Guid.NewGuid():N}"[..16]);
        var (winnerId, _) = await CreatePoolMemberAsync(
            team, "lkw-winner", poolId, mappedRepositoryIds: [team.Repository]);
        var (_, outsiderAuth) = await CreatePoolMemberAsync(
            team, "outsider", poolId, addToPool: false, mappedRepositoryIds: [team.Repository]);

        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Locked pool card", team.Repository, null, ct);
        var dispatch = await DispatchPoolCardAsync(team, cardId, poolId, ct: ct);

        Task<ClaimDispatchResult> outsiderClaim;
        using (var lockScope = fixture.BeginScope())
        {
            var db = lockScope.Resolve<CodeSpaceDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT id FROM board_card WHERE id = {cardId} FOR UPDATE
                """, ct);

            // Start outsider claim while board_card is locked so it clears GetAsync (unclaimed)
            // and blocks on LockCardAsync until the competing winner commits below.
            outsiderClaim = Task.Run(
                () => ClaimAsync(outsiderAuth, dispatch.ExecutionRequestId, AgentClaimModes.Auto, ct),
                ct);
            await Task.Delay(150, ct);
            outsiderClaim.IsCompleted.ShouldBeFalse();

            var winnerRunId = Guid.NewGuid();
            db.AgentRun.Add(new AgentRun
            {
                Id = winnerRunId,
                TeamId = team.Id,
                Harness = "codex-cli",
                AgentHostType = AgentHostTypes.Client,
                AgentInstanceId = winnerId,
                AgentInstanceSnapshotJson = "{}",
                Status = AgentRunStatus.Running,
                TaskJson = JsonSerializer.Serialize(new AgentTask { Goal = "winner", Harness = "codex-cli" }, Json),
            });
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET status = 'InProgress', current_agent_run_id = {winnerRunId}
                WHERE id = {cardId};
                UPDATE agent_dispatch_board_assignment
                SET current_agent_run_id = {winnerRunId}
                WHERE execution_request_id = {dispatch.ExecutionRequestId};
                """, ct);
            await tx.CommitAsync(ct);
        }

        (await outsiderClaim).Error.ShouldBe(BoardDispatchEligibility.NotInPool);
    }

    [SkippableFact]
    public async Task Pool_soft_deleted_concurrently_causes_create_dispatch_to_return_not_found()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var ct = timeout.Token;
        var team = await DeviceTeam.Create(fixture);
        var poolId = await CreatePoolAsync(team, "Delete Race Pool", $"del-{Guid.NewGuid():N}"[..16]);
        var boardId = await CreateBoardAsync(team, ct);
        var cardId = await CreateCardAsync(team, boardId, "Pool delete race card", team.Repository, null, ct);
        var requestId = Guid.NewGuid();

        Task<BoardDispatchMutationResult> createTask;
        using (var lockScope = fixture.BeginScope())
        {
            var db = lockScope.Resolve<CodeSpaceDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT id FROM board_card WHERE id = {cardId} FOR UPDATE
                """, ct);

            // Start CreateAsync while board_card is locked so it clears ResolveTargetAsync (pool still live)
            // and waits on LockCardAsync while DeleteAsync soft-deletes the pool without deadlocking.
            createTask = Task.Run(async () =>
            {
                using var createScope = fixture.BeginScope();
                return await createScope.Resolve<BoardDispatchLifecycleService>().CreateAsync(
                    new CreateBoardDispatchCommand(
                        team.Id,
                        cardId,
                        requestId,
                        AgentDispatchTargetModes.Pool,
                        TargetUserId: null,
                        TargetAgentInstanceId: null,
                        DispatchDeadlineAt: DateTimeOffset.UtcNow.AddMinutes(15),
                        CommitSha: null,
                        AcceptanceCriteria: null,
                        ActorUserId: team.Admin,
                        TargetAgentPoolId: poolId),
                    ct);
            }, ct);
            await Task.Delay(150, ct);
            createTask.IsCompleted.ShouldBeFalse();

            await team.Send(new DeleteAgentPoolCommand(poolId), team.Admin);
            await tx.CommitAsync(ct);
        }

        var result = await createTask;
        result.Error.ShouldBe("NotFound");
        result.Dispatch.ShouldBeNull();

        using (var verifyScope = fixture.BeginScope())
        {
            var db = verifyScope.Resolve<CodeSpaceDbContext>();
            var pool = await db.AgentPool.AsNoTracking().SingleAsync(p => p.Id == poolId, ct);
            pool.DeletedDate.ShouldNotBeNull();
            (await db.AgentDispatchBoardAssignment.AsNoTracking()
                .AnyAsync(a => a.TeamId == team.Id && a.TargetAgentPoolId == poolId && a.ClosedAt == null, ct))
                .ShouldBeFalse();
            (await db.AgentDispatchBoardAssignment.AsNoTracking()
                .AnyAsync(a => a.ExecutionRequestId == requestId, ct))
                .ShouldBeFalse();
            var card = await db.BoardCard.AsNoTracking().SingleAsync(c => c.Id == cardId, ct);
            card.CurrentExecutionRequestId.ShouldBeNull();
            card.TargetAgentPoolId.ShouldBeNull();
        }
    }

    private static NodeRunContext BuildNodeContext(Dictionary<string, JsonElement> inputs, NodeRunScope scope) => new()
    {
        NodeId = "n1",
        Config = new Dictionary<string, JsonElement>(),
        RawConfig = JsonDocument.Parse("{}").RootElement,
        RawInputs = JsonDocument.Parse("{}").RootElement,
        Inputs = inputs,
        Scope = scope,
        Logger = NullLogger.Instance,
        Observability = NodeObservability.NoOp,
    };
}
