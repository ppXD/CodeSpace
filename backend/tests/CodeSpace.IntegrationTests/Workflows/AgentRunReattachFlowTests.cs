using CodeSpace.IntegrationTests.Workflows.Infrastructure;
using System.Diagnostics;
using System.Text.Json;
using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.AgentRunLogging;
using CodeSpace.Core.Services.Agents.Capture;
using CodeSpace.Core.Services.Agents.Credentials.Broker;
using CodeSpace.Core.Services.Agents.Harnesses.Claude;
using CodeSpace.Core.Services.Agents.Harnesses.Codex;
using CodeSpace.Core.Services.Agents.ModelCredentials;
using CodeSpace.Core.Services.Agents.Sandbox;
using CodeSpace.Core.Services.Agents.Sandbox.Runners;
using CodeSpace.Core.Services.Agents.Workspace;
using CodeSpace.Core.Services.Credentials;
using CodeSpace.Core.Services.Fleet;
using CodeSpace.Core.Services.Workflows.Runtime;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.IntegrationTests.Infrastructure.Jobs;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

/// <summary>
/// The S2 live-re-attach path (Rule 12 high-fidelity): a REAL detached durable supervisor outlives its
/// observer (a backend restart), and the system resumes it WITHOUT losing or duplicating its timeline.
/// Covers the four things that make re-attach trustworthy:
///   1. a fresh observer resumes from the persisted checkpoint offset, so the timeline is continuous and
///      every line appears EXACTLY ONCE (no re-emit of the dead observer's prefix);
///   2. the resumed tail is REDACTED — ReattachAsync re-resolves the credential to rebuild the redactor,
///      never freezing an echoed secret into the append-only log;
///   3. the reconciler atomically re-claims (epoch bump + re-lease) a stale-but-alive run and dispatches
///      ReattachAsync — fencing a revived original observer out of completion;
///   4. re-attach attempts are BOUNDED — a permanently-unattachable-but-alive run is abandoned, never
///      reclaimed forever.
/// Real process + real Postgres + real services resolved through CodeSpaceModule (no mocks). POSIX-only.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentRunReattachFlowTests : IDisposable
{
    private readonly PostgresFixture _fixture;
    private readonly Dictionary<Guid, AgentRunReattachReservation> _reservations = new();
    private readonly List<int> _pidsToKill = new();
    private readonly List<string> _spoolDirs = new();

    public AgentRunReattachFlowTests(PostgresFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task Re_attaches_a_live_run_resuming_from_the_checkpoint_with_no_duplicate_events()
    {
        if (OperatingSystem.IsWindows()) return;

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // A REAL detached supervisor emits 6 lines over ~3s. A dead observer consumes the first few — persisting
        // their events + CHECKPOINTING the offset — then is torn down (the backend restart) WITHOUT killing it.
        var spec = new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "for i in 1 2 3 4 5 6; do echo step$i; sleep 0.5; done" }, TimeoutSeconds = 60 };

        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            var handle = await runner.LaunchAsync(spec, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            using var deadCts = new CancellationTokenSource();
            var persisted = 0;
            await Should.ThrowAsync<OperationCanceledException>(() => runner.AttachAsync(handle,
                async (frame, _) =>
                {
                    await svc.AppendEventAsync(runId, new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = frame.Text.Trim() }, CancellationToken.None);
                    persisted++;
                },
                deadCts.Token,
                async (offset, _) =>
                {
                    await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle with { StdoutOffset = offset }, AgentJson.Options), CancellationToken.None);
                    if (persisted >= 3) deadCts.Cancel();   // cancel AFTER the checkpoint persisted → clean teardown, no overlap
                }));
        }

        // The worker vanished without completing: still Running, with a mid-stream checkpoint and a partial log.
        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Running);
            JsonSerializer.Deserialize<SandboxHandle>(run.RunnerHandleJson!, AgentJson.Options)!.StdoutOffset
                .ShouldBeGreaterThan(0, "the dead observer checkpointed a mid-stream offset");
            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).Count.ShouldBeGreaterThanOrEqualTo(3);
        }

        // Reclaim (the reconciler's atomic step) then re-attach: ReattachAsync resumes from the checkpoint, reads
        // the remaining lines + the exit marker, and completes — under the reclaim-bumped epoch.
        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        var capture = new RecordingLogCaptureBridge();
        await ReattachAsync(runId, new ScriptedHarness(), capture);

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, "the re-attached observer tailed the live process to completion");
            var persistedHandle = JsonSerializer.Deserialize<SandboxHandle>(run.RunnerHandleJson!, AgentJson.Options)!;
            persistedHandle.AgentRunLogCaptureSessionId.ShouldBe(capture.OpenRequests.Single().Handle.AgentRunLogCaptureSessionId,
                "the legacy reattach handle is durable before the log observer starts");

            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).Select(e => e.Text)
                .ShouldBe(new[] { "step1", "step2", "step3", "step4", "step5", "step6" }, "the timeline is continuous + each line appears EXACTLY ONCE (resume skipped the already-emitted prefix)");
        }
        capture.OpenRequests.Count.ShouldBe(1);
        capture.OpenRequests[0].Handle.AgentRunLogCaptureSessionId.ShouldNotBeNull("a legacy handle is stamped and persisted before reattach observation");
        capture.OpenRequests[0].Source.ShouldBeAssignableTo<ISandboxDurableLogSource>();
        capture.Completions.ShouldBe(new[] { (teamId, runId, 2L) });
    }

    [Fact]
    public async Task Crash_between_a_batch_flush_and_the_offset_persist_re_emits_exactly_the_uncheckpointed_batch()
    {
        if (OperatingSystem.IsWindows()) return;

        // D1 bounded crash re-delivery (the documented "at worst re-emits the last batch, never loses a line"
        // floor). A dead observer FLUSHES a batch (committing it) then crashes BEFORE persisting the advanced
        // offset — exactly the gap the flush-before-offset ordering leaves open. On reattach the durable offset is
        // still behind that batch, so the re-tail re-emits it. We pin: NO line lost, and the duplicate set is
        // EXACTLY the un-checkpointed batch (not the whole prefix → unbounded growth, not zero → loss), each
        // duplicate a NEW append (greater Sequence), never a rewrite.
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var spec = new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "printf 'step1\\nstep2\\nstep3\\n'; sleep 3; printf 'step4\\nstep5\\nstep6\\n'" }, TimeoutSeconds = 60 };

        var flushedTexts = new List<string>();   // whatever the first non-empty checkpoint flushed (the un-checkpointed batch)
        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            var handle = await runner.LaunchAsync(spec, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);   // StdoutOffset = 0

            var buffered = new List<AgentEvent>();
            await Should.ThrowAsync<CrashSimulation>(() => runner.AttachAsync(handle,
                (frame, _) => { buffered.Add(new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = frame.Text.Trim() }); return Task.CompletedTask; },
                CancellationToken.None,
                async (_, _) =>
                {
                    if (buffered.Count == 0) return;   // wait for a checkpoint that actually carries a batch

                    flushedTexts = buffered.Select(e => e.Text).ToList();
                    await svc.AppendEventsAsync(runId, buffered.ToList(), CancellationToken.None);   // the batch COMMITS
                    buffered.Clear();
                    throw new CrashSimulation();        // ... then crash BEFORE SetRunnerHandleAsync → the offset never advances
                }));
        }

        flushedTexts.ShouldNotBeEmpty("the dead observer flushed at least one line before crashing");

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            (await svc.GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Running);
            JsonSerializer.Deserialize<SandboxHandle>((await svc.GetAsync(runId, CancellationToken.None)).RunnerHandleJson!, AgentJson.Options)!.StdoutOffset
                .ShouldBe(0, "the crash hit AFTER the flush committed but BEFORE the offset advanced");
            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).Select(e => e.Text).ShouldBe(flushedTexts, "exactly the flushed batch is durable so far");
        }

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ScriptedHarness());

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            (await svc.GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Succeeded, "the re-attached observer tailed the live process to completion");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            var texts = events.Select(e => e.Text).ToList();
            var allSteps = new[] { "step1", "step2", "step3", "step4", "step5", "step6" };

            foreach (var s in allSteps) texts.ShouldContain(s, $"{s} is never lost");
            texts.Count.ShouldBe(allSteps.Length + flushedTexts.Count, "exactly the un-checkpointed batch is re-emitted — nothing more (no whole-prefix re-emit), nothing less (no loss)");

            foreach (var s in allSteps)
                texts.Count(t => t == s).ShouldBe(flushedTexts.Contains(s) ? 2 : 1, $"{s} appears {(flushedTexts.Contains(s) ? "twice (flushed-then-re-emitted)" : "once")}");

            foreach (var s in flushedTexts)
            {
                var seqs = events.Where(e => e.Text == s).Select(e => e.Sequence).OrderBy(x => x).ToList();
                seqs[1].ShouldBeGreaterThan(seqs[0], $"the re-emitted {s} is a NEW append (greater Sequence), not a rewrite of the append-only log");
            }
        }
    }

    [Fact]
    public async Task A_transient_flush_failure_that_commits_nothing_recovers_a_complete_gap_free_log_on_reattach()
    {
        if (OperatingSystem.IsWindows()) return;

        // The RECOVERY half of the flush-before-offset contract: when a checkpoint flush FAILS before committing
        // (a transient DB blip), nothing is persisted AND the offset never advanced — so reattach re-tails from 0
        // and reconstructs the FULL log exactly once. A transient flush failure must cost AT MOST a re-emit of the
        // un-checkpointed batch, never a permanent hole.
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var spec = new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "printf 'step1\\nstep2\\nstep3\\n'; sleep 3; printf 'step4\\nstep5\\nstep6\\n'" }, TimeoutSeconds = 60 };

        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            var handle = await runner.LaunchAsync(spec, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            var sawLine = false;
            await Should.ThrowAsync<CrashSimulation>(() => runner.AttachAsync(handle,
                (_, _) => { sawLine = true; return Task.CompletedTask; },
                CancellationToken.None,
                (_, _) => sawLine ? throw new CrashSimulation() : Task.CompletedTask));   // the flush throws BEFORE committing anything
        }

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            (await svc.GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Running);
            JsonSerializer.Deserialize<SandboxHandle>((await svc.GetAsync(runId, CancellationToken.None)).RunnerHandleJson!, AgentJson.Options)!.StdoutOffset.ShouldBe(0);
            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).ShouldBeEmpty("the failed flush committed nothing");
        }

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ScriptedHarness());

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            (await svc.GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Succeeded);

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.Select(e => e.Text).ShouldBe(new[] { "step1", "step2", "step3", "step4", "step5", "step6" }, "the full log is recovered exactly once — no gap, no duplicate");
            events.Select(e => e.Sequence).SequenceEqual(events.Select(e => e.Sequence).OrderBy(s => s)).ShouldBeTrue("sequences strictly ascending");
        }
    }

    [Fact]
    public async Task Reattach_drains_exactly_the_post_offset_tail_via_the_final_flush_never_the_whole_spool_nor_zero()
    {
        if (OperatingSystem.IsWindows()) return;

        // D1 terminal-drain final-flush floor. The terminal drain has NO trailing checkpoint, so the executor's
        // FINAL FlushAsync (after AttachAsync returns) is the ONLY thing that persists the last batch. A regression
        // that dropped the final flush would silently TRUNCATE the tail of EVERY run while it still completes
        // Succeeded. We pre-stage a fully-emitted, exited spool with the dead observer's checkpoint at offset O
        // (after step3): reattach must append EXACTLY [O,end) = step4..step6 — never the whole spool (a re-emit
        // from 0), never zero (a dropped final flush).
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var spoolDir = NewSpoolDir();
        const string prefix = "step1\nstep2\nstep3\n";
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), prefix + "step4\nstep5\nstep6\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480010, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), StdoutOffset = prefix.Length };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ScriptedHarness());

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, "the exit marker said 0");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.Select(e => e.Text).ShouldBe(new[] { "step4", "step5", "step6" }, "the terminal drain re-emitted EXACTLY [O,end) — the final flush captured the un-checkpointed tail, and the pre-offset prefix was NOT re-read");
            events.Select(e => e.Sequence).SequenceEqual(events.Select(e => e.Sequence).OrderBy(s => s)).ShouldBeTrue("the drain batch's sequences are contiguous + ascending (one ordered flush)");

            // D3a: the reattach path captures its OWN transcript, scoped to the RESUMED tail [O,end). A small tail
            // stays inline. It must carry exactly the post-offset lines (step4..step6) and NOT the pre-crash prefix
            // (step1..step3) — that prefix lived in the dead observer's process and is never re-read into the tail.
            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options)!;
            result.TranscriptArtifactId.ShouldBeNull("a tiny resumed-tail transcript stays inline");
            var lines = result.Transcript.Split('\n');
            lines.ShouldContain("step4");
            lines.ShouldContain("step6");
            result.Transcript.ShouldNotContain("step1", customMessage: "the reattach transcript is the resumed TAIL only — the pre-offset prefix is not in it (documented tail-only contract)");
        }
    }

    /// <summary>
    /// The re-attach terminal path graded and completed a run without ever calling its configured output review, so a
    /// run that finished across a worker restart landed Succeeded and ungated — the crash chose whether the review ran.
    /// A finished process is staged in its spool beside a REAL git clone holding the agent's change; the re-attach
    /// captures that change and the production critic (the fixture's honest TestCritic row, pinned) reviews it.
    /// </summary>
    [Theory]
    [InlineData(true, AgentRunStatus.NeedsReview, OutputReviewState.Flagged)]
    [InlineData(false, AgentRunStatus.Succeeded, OutputReviewState.Approved)]
    public async Task A_re_attached_run_is_held_to_its_configured_output_review(bool flawed, AgentRunStatus expected, OutputReviewState expectedReview)
    {
        if (OperatingSystem.IsWindows() || !await GitAvailableAsync()) return;

        var teamId = await SeedTeamAsync();
        var (_, reviewerRowId) = await WorkflowsTestSeed.SeedCredentialedModelAsync(_fixture, teamId, "critic-model", provider: DeterministicCriticLlmClient.ProviderTag);
        var runId = await CreateReviewedRunAsync(teamId, reviewerRowId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var (clone, baseSha) = await NewCloneAsync();
        await File.WriteAllTextAsync(Path.Combine(clone, "auth.txt"), flawed ? $"grant admin  # {DeterministicCriticLlmClient.RejectMarker}\n" : "grant nothing\n");

        var spoolDir = NewSpoolDir();
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), "changed the auth check\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480011, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), WorkspaceDirectory = clone, WorkspaceBaseSha = baseSha };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        await LapseLeaseAsync(runId);
        using (var scope = _fixture.BeginScope())
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None)).ShouldNotBeNull();

        await ReattachAsync(runId, new ScriptedHarness());

        using var verify = _fixture.BeginScope();
        var run = await verify.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
        var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options)!;

        result.ChangedFiles.ShouldContain("auth.txt", customMessage: "fixture check: the re-attach captured the agent's change");
        run.Status.ShouldBe(expected, "the re-attached run is judged by its configured review exactly like a live one");
        result.OutputReview.ShouldBe(expectedReview);
    }

    private async Task<Guid> CreateReviewedRunAsync(Guid teamId, Guid reviewerRowId)
    {
        using var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId);
        var task = new AgentTask { Goal = "harden the auth check", Harness = "scripted", Model = "test-model", TimeoutSeconds = 1800, OutputReviewMode = ReviewMode.Gate, ReviewerModelId = reviewerRowId };

        return (await scope.Resolve<IAgentRunService>().CreateAsync(task, teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
    }

    /// <summary>A real git repository with one base commit — the clone a re-attach captures the agent's change from — and that commit's sha.</summary>
    private async Task<(string Directory, string BaseSha)> NewCloneAsync()
    {
        var clone = NewSpoolDir();

        await GitAsync(clone, "init", "-q");
        await GitAsync(clone, "config", "user.email", "test@codespace.dev");
        await GitAsync(clone, "config", "user.name", "Test");
        await GitAsync(clone, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(clone, "base.txt"), "base\n");
        await GitAsync(clone, "add", "-A");
        await GitAsync(clone, "commit", "-qm", "base");

        return (clone, (await GitAsync(clone, "rev-parse", "HEAD")).Trim());
    }

    private static async Task<string> GitAsync(string directory, params string[] args)
    {
        var result = await new LocalProcessRunner().RunAsync(new SandboxSpec { Command = "git", Args = args, WorkingDirectory = directory, TimeoutSeconds = 60 }, CancellationToken.None);

        return result.Status == SandboxStatus.Success ? result.Stdout : throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    private static async Task<bool> GitAvailableAsync()
    {
        try { return (await new LocalProcessRunner().RunAsync(new SandboxSpec { Command = "git", Args = new[] { "--version" }, TimeoutSeconds = 10 }, CancellationToken.None)).Status == SandboxStatus.Success; }
        catch { return false; }
    }

    [Fact]
    public async Task A_fully_checkpointed_reattach_is_a_log_no_op()
    {
        if (OperatingSystem.IsWindows()) return;

        // D1 upper bound on re-delivery: a reattach whose persisted offset is ALREADY at the full spool length must
        // re-read NOTHING — appending zero events while completing cleanly. Catches the stale-handle / resume-from-0
        // bug that would balloon the log by the whole spool on every reattach.
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var spoolDir = NewSpoolDir();
        const string allOutput = "line1\nline2\nline3\n";
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), allOutput);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480011, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), StdoutOffset = allOutput.Length };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ScriptedHarness());

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            (await svc.GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Succeeded);
            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).ShouldBeEmpty("the offset was already at the spool end → the reattach re-read nothing (a log no-op)");
        }
    }

    [Fact]
    public async Task Re_attach_redacts_an_echoed_model_key_in_the_resumed_tail()
    {
        if (OperatingSystem.IsWindows()) return;

        const string key = "sk-reattach-leak-7c1f2e";

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", key);
        var runId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // Simulate a finished supervisor whose spool tail ECHOES the injected key (a CLI printing its key in a
        // banner / 401 body), with the dead observer's checkpoint set BEFORE that line — so the key line lands in
        // the RE-ATTACHED tail. ReattachAsync must re-resolve the credential to rebuild the redactor and mask the
        // key before the append-only log freezes it; it must NEVER re-tail with SecretRedactor.None.
        var spoolDir = NewSpoolDir();
        const string preCrash = "pre-crash-line\n";
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), preCrash + $"echoed key={key} here\npost-crash-line\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        // The handle carries the fingerprint of the SAME key the run still resolves to, so the re-attach proves it
        // rebuilt the right redactor and re-tails (masking the echoed key) rather than falling back to marker-only.
        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480000, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), StdoutOffset = preCrash.Length, InjectedKeyFingerprint = new SecretRedactor(new[] { key }).Fingerprint };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY"));

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, "the marker said exit 0");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.ShouldNotBeEmpty();
            foreach (var e in events)
            {
                (e.Text ?? "").ShouldNotContain(key, customMessage: "the re-attached tail MUST be redacted — ReattachAsync re-resolved the credential, never re-tailing with SecretRedactor.None");
                (e.DataJson ?? "").ShouldNotContain(key);
            }
            events.ShouldContain(e => (e.Text ?? "").Contains(SecretRedactor.Placeholder), "the echoed key is masked, not silently dropped");
            run.ResultJson!.ShouldNotContain(key, customMessage: "the folded result must not carry the key either");
        }
    }

    /// <summary>
    /// The resumed tail reads the spool in 8 MiB passes like the live one, so a line longer than a pass arrives as a frame
    /// the reader cut and its continuation. A key the cut lands inside must be masked whole in the transcript, not kept
    /// as a head on one line and a tail on the next.
    /// </summary>
    [Fact]
    public async Task Re_attach_masks_a_model_key_the_read_pass_cut_splits_in_the_resumed_tail()
    {
        if (OperatingSystem.IsWindows()) return;

        var key = "sk-split-" + string.Concat(Enumerable.Range(0, 32).Select(_ => "BCDFGHJKLMNPQRSTVWZ23456789"[Random.Shared.Next(27)]));
        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", key);
        var runId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // The dead observer checkpointed after the first line. The resumed pass then cuts the long line 12 characters into the key.
        var spoolDir = NewSpoolDir();
        const string preCrash = "pre-crash-line\n";
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), preCrash + new string('x', 8 * 1024 * 1024 - 12) + key + "\npost-crash-line\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480000, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), StdoutOffset = preCrash.Length, InjectedKeyFingerprint = new SecretRedactor(new[] { key }).Fingerprint };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
        }

        await ReattachAsync(runId, new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY", maxLineChars: 1024));

        using (var scope = _fixture.BeginScope())
        {
            var run = await scope.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, run.Error);

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options)!;
            var transcript = result.TranscriptArtifactId is { } transcriptId ? System.Text.Encoding.UTF8.GetString((await scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>().GetBytesAsync(teamId, transcriptId, CancellationToken.None))!.Bytes) : result.Transcript;

            transcript.ShouldEndWith("x\n" + SecretRedactor.Placeholder + "\npost-crash-line\n", Case.Sensitive, "the key is masked whole on the line that continues the cut, not dropped");
            for (var start = 0; start + 6 <= key.Length; start++)
                transcript.Contains(key.Substring(start, 6), StringComparison.Ordinal).ShouldBeFalse($"the resumed transcript holds '{key.Substring(start, 6)}', a fragment of the model key");
        }
    }

    [Fact]
    public async Task A_re_attached_brokered_run_records_that_its_model_access_died_with_the_minting_worker()
    {
        if (OperatingSystem.IsWindows()) return;

        const string brokerRunToken = "brokered-run-token-that-died-with-its-worker";

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var spoolDir = NewSpoolDir();
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), "resumed-line\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        // The launch's posture as its runner stamped it — confined, brokered — plus the handle the launch left
        // behind, carrying the per-run bearer. The re-attach opens NO lease (the one that mattered lived in the dead
        // worker's memory), so the detached CLI is pointed at a port nothing answers on: its model access is over,
        // and the record has to say so WITHOUT losing what the launch recorded beside it.
        using (var scope = _fixture.BeginScope())
        {
            var runs = scope.Resolve<IAgentRunService>();
            await runs.SetSandboxConfinementAsync(runId, JsonSerializer.Serialize(new SandboxConfinement { Outcome = SandboxConfinementOutcome.Confined, NetworkSevered = true, ModelCredentialBrokered = true }, AgentJson.Options), CancellationToken.None);

            var fingerprint = AgentRunExecutor.WithModelBrokerRunToken(AgentRunExecutor.BuildRunRedactor(new Dictionary<string, string>(), null), brokerRunToken).Fingerprint;
            var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480000, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), ModelBrokerRunToken = brokerRunToken, InjectedKeyFingerprint = fingerprint };
            await runs.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
        }

        await ReattachAsync(runId, new ScriptedHarness());

        using var verify = _fixture.BeginScope();
        var stored = await verify.Resolve<CodeSpaceDbContext>().AgentRun.AsNoTracking().Where(r => r.Id == runId).Select(r => r.SandboxConfinementJson).SingleAsync();
        var confinement = JsonSerializer.Deserialize<SandboxConfinement>(stored!, AgentJson.Options).ShouldNotBeNull();

        confinement.ModelCredentialLeaseLost.ShouldBeTrue(
            "a re-attach re-opens no lease, so every model call the detached agent makes from here fails to connect — unrecorded, that presents as a provider outage nobody can attribute");
        confinement.Outcome.ShouldBe(SandboxConfinementOutcome.Confined, "the fact is MERGED onto the launch's posture; replacing it would lose what the sandbox actually did");
        confinement.ModelCredentialBrokered.ShouldBe(true);

        AgentAutonomyPolicy.DescribeNetwork(AgentAutonomyLevel.Trusted, AgentAutonomyLevel.Trusted, AgentAutonomyLevel.Unleashed, confinement)
            .ShouldEndWith(AgentAutonomyPolicy.LostBrokeredModelCredentialCaveat,
                customMessage: "the recorded fact has to reach the sentence a reader actually sees, or it is a column nobody consults");
    }

    [Fact]
    public async Task A_re_attached_brokered_run_whose_agent_is_still_alive_is_ended_typed_instead_of_left_to_degrade()
    {
        if (OperatingSystem.IsWindows()) return;

        const string brokerRunToken = "brokered-run-token-whose-listener-died-with-its-worker";

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // A REAL detached agent that outlives its worker and keeps running — the case that matters. Its lease lived
        // in the vanished worker's memory, so every model call it makes from here fails to connect, and nothing any
        // later pass can do restores it. The deadline is SHORTER than the child's own sleep, so the mutation (revert
        // to log-only) is bounded: the re-attach would tail this live process to its timeout and land TimedOut, which
        // is the silent degrade-until-the-spec-timeout this test exists to forbid.
        //
        // It emits real facts BEFORE it hangs — a session id and a token spend — because the verdict must be stamped
        // onto the attempt's FOLDED work, not instead of it. An attempt this deployment killed still cost the tenant
        // money and still left a resumable conversation; a terminal that dropped them would make "retry" a cold start
        // that re-pays for work nobody can see.
        var spec = new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", $"echo '{FactLine}'; sleep 120" }, TimeoutSeconds = 30 };

        SandboxHandle handle;
        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var runs = scope.Resolve<IAgentRunService>();

            var fingerprint = AgentRunExecutor.WithModelBrokerRunToken(AgentRunExecutor.BuildRunRedactor(new Dictionary<string, string>(), null), brokerRunToken).Fingerprint;
            handle = (await runner.LaunchAsync(spec, runId.ToString("N"), CancellationToken.None)) with { ModelBrokerRunToken = brokerRunToken, InjectedKeyFingerprint = fingerprint };
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);

            await runs.SetSandboxConfinementAsync(runId, JsonSerializer.Serialize(new SandboxConfinement { Outcome = SandboxConfinementOutcome.Confined, NetworkSevered = true, ModelCredentialBrokered = true }, AgentJson.Options), CancellationToken.None);
            await runs.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);
        }

        ProcessIsAlive(handle.ProcessId).ShouldBeTrue("precondition: the detached agent outlived its worker and is what a re-attach would find");

        // The handle above is the PRE-UPGRADE shape: a bearer and nothing else — no port, no route, no credential
        // row — which is what a worker on the previous build stamped. The re-attach below carries a live broker, so
        // the re-bind arm is genuinely REACHED and genuinely declines; without one it would be unreachable for a
        // reason that has nothing to do with the handle, and this test would pin nothing about the legacy path.
        handle.ModelBrokerPort.ShouldBeNull("precondition: a legacy handle records no address, which is exactly why this run's access cannot come back");
        using var broker = LoopbackModelCredentialBroker.ForTest(new NeverCalledUpstream());

        // The log stream the VANISHED worker opened, still Open at the fence it was minted under. Its own recovery
        // sweep refuses it once the reservation bumps the run's fence (a superseded claim), and the only writer that
        // could close it runs solely from the reconciler's abandon — which never visits a terminal run. Left alone it
        // stays Open forever and the Room reports the capture as "Finalizing" for the life of the row.
        var streamId = await SeedOpenLogStreamAsync(teamId, runId, workerFenceEpoch: 1);

        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
        }

        await ReattachAsync(runId, new FactCarryingHarness(), credentialBroker: broker);

        broker.HasLease(runId).ShouldBeFalse(
            "nothing may be installed for a handle that records no address: a re-bind onto a port nobody wrote down would be a guess, and a lease behind a guess reports model access this run does not have");

        using var verify = _fixture.BeginScope();
        var run = await verify.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);

        run.Status.ShouldBe(AgentRunStatus.Failed,
            "an agent with no model access cannot finish its attempt; leaving it Running only hides that until the spec timeout");

        var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();

        result.ExitReason.ShouldBe(FailureCodes.ModelCredentialLeaseLost,
            "the outcome has to be attributable — an operator must be able to tell a worker restart from a model that refused the work");

        // The verdict is stamped ONTO the fold, never instead of it (the kill lands before the tail, so the spool is
        // finished and reads normally). Drop either field and the sentence the run writes — "retry starts a fresh
        // attempt" — becomes a cold restart whose predecessor's spend went unrecorded.
        result.SessionId.ShouldBe(FactSessionId,
            "the killed conversation is resumable, and its id is the single input a WARM retry needs — a terminal that drops it makes every retry cold");
        result.TokenUsage.ShouldNotBeNull("the attempt burned the tenant's tokens before we stopped it; a terminal that reports none writes that spend off");
        (result.TokenUsage!.InputTokens + result.TokenUsage.OutputTokens).ShouldBeGreaterThan(0);

        run.Error.ShouldNotBeNull();
        run.Error!.ShouldNotContain("provider", Case.Insensitive, "the provider is up; a word here that sends an operator to check one is the misdiagnosis this change removes");
        run.Error!.ShouldNotContain("gateway", Case.Insensitive, "same reason — the failure is ours, and the text has to say so");

        var confinement = JsonSerializer.Deserialize<SandboxConfinement>(run.SandboxConfinementJson!, AgentJson.Options).ShouldNotBeNull();
        confinement.ModelCredentialLeaseLost.ShouldBeTrue("the posture stamp survives the typed landing — the two say different things and a reader needs both");
        confinement.Outcome.ShouldBe(SandboxConfinementOutcome.Confined, "the launch's own posture is merged onto, never replaced");

        var stream = await verify.Resolve<CodeSpaceDbContext>().AgentRunLogStream.AsNoTracking().SingleAsync(s => s.Id == streamId);
        stream.State.ShouldBe(AgentRunLogStreamState.CaptureFailed,
            "the vanished worker's capture can never be finished by anyone — its own sweep refuses it as superseded and nothing else writes it, so an Open row here is the Room saying 'Finalizing' forever about a capture whose owner is gone");

        await WaitUntilProcessGoneAsync(handle.ProcessId);
    }

    /// <summary>A log stream in the state a worker that DIED mid-capture leaves behind: Open, stamped with the fence it was minted under, which the re-attach reservation is about to move past.</summary>
    private async Task<Guid> SeedOpenLogStreamAsync(Guid teamId, Guid runId, long workerFenceEpoch)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();

        var stream = new AgentRunLogStream
        {
            Id = Guid.NewGuid(), TeamId = teamId, AgentRunId = runId,
            WorkerFenceEpoch = workerFenceEpoch, CaptureSessionId = Guid.NewGuid(),
            // Versioned identities, because ck_agent_run_log_stream_identity requires them — a fixture the schema
            // would have refused proves nothing about the rows production actually writes.
            StreamKind = "agent-run-native-log/v1", CaptureSource = "local-process-spool/v1", State = AgentRunLogStreamState.Open,
        };

        db.AgentRunLogStream.Add(stream);
        await db.SaveChangesAsync();
        return stream.Id;
    }

    /// <summary>The harness session id the fixture agent announces before it hangs — the one input a warm retry needs.</summary>
    private const string FactSessionId = "sess-killed-but-resumable-7f21";

    /// <summary>The line the fixture agent prints, in the shape <see cref="AgentRunFactKeys.Fallback"/> reads: a session id and a token spend, so the folded result carries real facts rather than fixture-shaped ones.</summary>
    private const string FactLine = "{\"session_id\":\"" + FactSessionId + "\",\"usage\":{\"input_tokens\":1200,\"output_tokens\":340}}";

    /// <summary>A scripted harness whose ParseEvents keeps the line's structured root, so <c>AgentRunFacts</c> can read the session id and usage out of it — the fidelity an assertion about "the attempt's work was preserved" actually requires.</summary>
    /// <summary>The provider seam for a broker that must never relay anything — a call reaching it would mean a lease was installed for a run whose address nobody recorded.</summary>
    private sealed class NeverCalledUpstream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The broker relayed a call for a run it should never have held a lease for.");
    }

    private sealed class FactCarryingHarness : IAgentHarness
    {
        public string Kind => "scripted";
        public string Version => "test";
        public IReadOnlyList<string> Models { get; } = new[] { "test-model" };

        public SandboxSpec BuildInvocation(AgentTask task) => new() { Command = "/bin/sh", Args = ["-c", "true"], TimeoutSeconds = task.TimeoutSeconds };

        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) return Array.Empty<AgentEvent>();

            JsonElement? data = null;
            try { using var doc = JsonDocument.Parse(line); data = doc.RootElement.Clone(); }
            catch (JsonException) { /* a plain line carries no facts, exactly as a real harness's would not */ }

            return new[] { new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = line, Data = data } };
        }

        // Every fact production reports, via the one shared construction AgentFolderDoubleFidelityTests measures.
        public IAgentEventFolder CreateFolder() => ScriptedFolders.Result();
    }

    /// <summary>The detached agent's supervisor pid, asked of the OS directly — the only witness that a terminal verdict actually stopped the process rather than just writing a row about it.</summary>
    private static bool ProcessIsAlive(int pid) => ProcessLiveness.IsAliveLikeTheProduct(pid);

    private static async Task WaitUntilProcessGoneAsync(int pid)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!ProcessIsAlive(pid)) return;
            await Task.Delay(100);
        }

        throw new Shouldly.ShouldAssertException($"The detached agent (pid {pid}) was still alive 15s after its run was landed {FailureCodes.ModelCredentialLeaseLost}. A run that can make no model call must be STOPPED, not just marked — otherwise it holds its workspace and burns its wall clock for nothing. Diagnose manually with `ps -p {pid} -o pid,stat,etime,command`.");
    }

    [Fact]
    public async Task Re_attach_does_NOT_re_tail_when_the_credential_no_longer_matches_the_launch_key()
    {
        if (OperatingSystem.IsWindows()) return;

        const string echoedOldKey = "sk-OLD-rotated-away-3b9c2e";
        const string currentKey = "sk-CURRENT-different-7a1d4f";

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", currentKey);   // what the run resolves NOW
        var runId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // The spool tail echoes the OLD key injected at launch; the handle's fingerprint is for THAT old key. At
        // re-attach the credential resolves to a DIFFERENT current key → fingerprint mismatch → ReattachAsync must
        // NOT re-tail (the rebuilt redactor could only mask the current key, never the old echoed one) → it
        // completes from the exit marker only, so the un-maskable old key is NEVER frozen into the log.
        var spoolDir = NewSpoolDir();
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), $"pre-crash\necho {echoedOldKey} leaked\npost-crash\n");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle { Kind = "local", ProcessId = 2147480001, SpoolDirectory = spoolDir, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), StdoutOffset = "pre-crash\n".Length, InjectedKeyFingerprint = new SecretRedactor(new[] { echoedOldKey }).Fingerprint };
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

        using (var scope = _fixture.BeginScope())
        {
            // The original observer has stopped; advance the persisted lease into the expired state.
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY"));

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, "the run completed from its exit marker only (exit 0)");

            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None))
                .ShouldBeEmpty("the mismatched-key tail was NOT re-emitted — the old echoed key never reached the append-only log");
            run.ResultJson!.ShouldNotContain(echoedOldKey);
            (run.Error ?? "").ShouldNotContain(echoedOldKey);
        }
    }

    [Fact]
    public async Task Reconciler_re_attaches_a_stale_but_alive_run_dispatching_the_executor()
    {
        if (OperatingSystem.IsWindows()) return;

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);

        long claimedEpoch;
        using (var scope = _fixture.BeginScope())
            claimedEpoch = await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        await LaunchAliveSupervisorAsync(runId);

        // No window override needed: the run has emitted no events, so it's already a stale candidate under the
        // real (5-min) liveness window once its lease lapses — and the reclaim then stamps a genuinely FUTURE lease
        // (a zeroed window would make the reclaim's lease = now, masking the re-lease behaviour we assert here).
        InMemoryBackgroundJobClient jobs;
        using (var scope = _fixture.BeginScope()) jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        var originalAutoExecute = jobs.AutoExecute;

        try
        {
            jobs.AutoExecute = false;   // RECORD the dispatch only — never run the DI executor (its registry lacks the scripted harness)

            await LapseLeaseAsync(runId);

            AgentRunReconcileSummary summary;
            using (var scope = _fixture.BeginScope())
                summary = await scope.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None);

            // >= not == : ReattachedStaleRunning is a deployment-wide bounded-batch tally (see
            // AgentRunReconcileSummary) — another test's stale row sharing this collection can legitimately land
            // in the same sweep. The FenceEpoch + LeaseExpiresAt + dispatched-call assertions below are what prove
            // THIS run was reattached.
            summary.ReattachedStaleRunning.ShouldBeGreaterThanOrEqualTo(1, "the reconciler re-attached the stale-but-alive run");
            jobs.Calls.ShouldContain(c => c.MethodName == nameof(IAgentRunExecutor.ReattachAsync) && c.RunId == runId, "it dispatched the executor's ReattachAsync for this run");

            using var verify = _fixture.BeginScope();
            var run = await verify.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
            run.FenceEpoch.ShouldBe(claimedEpoch + 1, "the reclaim bumped the fence epoch");
            run.LeaseExpiresAt!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow, "the reclaim re-leased the run so it drops out of the stale sweep");
        }
        finally
        {
            jobs.AutoExecute = originalAutoExecute;
        }
    }

    [Fact]
    public async Task Re_attach_attempts_are_bounded_then_the_run_is_abandoned()
    {
        if (OperatingSystem.IsWindows()) return;

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        long claimedEpoch;
        using (var scope = _fixture.BeginScope())
            claimedEpoch = await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        await LaunchAliveSupervisorAsync(runId);

        var originalWindow = Environment.GetEnvironmentVariable(AgentRunReconcilerService.LivenessWindowEnvVar);
        InMemoryBackgroundJobClient jobs;
        using (var scope = _fixture.BeginScope()) jobs = scope.Resolve<InMemoryBackgroundJobClient>();
        var originalAutoExecute = jobs.AutoExecute;

        try
        {
            Environment.SetEnvironmentVariable(AgentRunReconcilerService.LivenessWindowEnvVar, "00:00:00");
            jobs.AutoExecute = false;   // the re-attach worker never actually runs (it "dies" before renewing the lease)

            // Each sweep re-attaches (within budget); we lapse the lease before each to model the worker dying.
            for (var attempt = 1; attempt <= AgentRunReconcilerService.MaxReattachAttempts; attempt++)
            {
                await LapseLeaseAsync(runId);
                using var scope = _fixture.BeginScope();

                // >= not == : ReattachedStaleRunning is a deployment-wide bounded-batch tally (see
                // AgentRunReconcileSummary) — another test's stale row sharing this collection can legitimately
                // land in the same sweep. THIS run's own FenceEpoch below (bumped by exactly 1 per reclaim) is
                // the proof it — not some other row — was reattached on sweep {attempt}.
                (await scope.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None)).ReattachedStaleRunning
                    .ShouldBeGreaterThanOrEqualTo(1, $"sweep {attempt} re-attaches (still within the attempt budget)");

                (await scope.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None)).FenceEpoch
                    .ShouldBe(claimedEpoch + attempt, $"sweep {attempt}'s reclaim bumped THIS run's fence epoch by one — proof it was reattached, not merely tallied");
            }

            // Budget exhausted → the next sweep abandons, so a permanently-unattachable-but-alive run still
            // reaches a terminal state instead of being reclaimed forever.
            await LapseLeaseAsync(runId);
            using (var scope = _fixture.BeginScope())
                // >= not == : MarkedAbandonedFromRunning is the same deployment-wide tally; THIS run's Status flip
                // to Failed (asserted below) is what proves it — not just some other row — was abandoned.
                (await scope.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None)).MarkedAbandonedFromRunning
                    .ShouldBeGreaterThanOrEqualTo(1, "past the re-attach budget the run is abandoned");

            using (var scope = _fixture.BeginScope())
                (await scope.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None)).Status.ShouldBe(AgentRunStatus.Failed);
        }
        finally
        {
            jobs.AutoExecute = originalAutoExecute;
            Environment.SetEnvironmentVariable(AgentRunReconcilerService.LivenessWindowEnvVar, originalWindow);
        }
    }

    /// <summary>Marks a deliberately-injected observer crash in a flush/checkpoint callback — distinct from any real failure so the test's Should.ThrowAsync can't be fooled.</summary>
    private sealed class CrashSimulation : Exception { }

    [Fact]
    public async Task Legacy_job_is_no_adopt_and_normal_reconciler_dispatches_a_serializable_one_time_job_for_the_historical_process()
    {
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        var gateDirectory = NewSpoolDir();
        var gate = Path.Combine(gateDirectory, "release");
        SandboxHandle handle;
        using (var setup = _fixture.BeginScope())
        {
            var runs = setup.Resolve<IAgentRunService>();
            await runs.MarkRunningAsync(runId, CancellationToken.None);
            var runner = (ISandboxDurableRunner)setup.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            handle = await runner.LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = ["-c", "echo started; while [ ! -f \"$1\" ]; do sleep 0.1; done; echo recovered", "ownership", gate], TimeoutSeconds = 30 }, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await runs.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);
            await BuildExecutor(setup, new ScriptedHarness()).ReattachAsync(runId, CancellationToken.None);
            (await runs.GetAsync(runId, CancellationToken.None)).OwnerId.ShouldBeNull();
        }
        await LapseLeaseAsync(runId);
        using var dispatcher = _fixture.BeginScope();
        var jobs = dispatcher.Resolve<InMemoryBackgroundJobClient>();
        var autoExecute = jobs.AutoExecute;
        try
        {
            jobs.AutoExecute = false;
            await dispatcher.Resolve<IAgentRunReconcilerService>().ReconcileAsync(CancellationToken.None);
            var call = jobs.Calls.Last(c => c.MethodName == nameof(IAgentRunExecutor.ReattachAsync) && c.RunId == runId);
            var reserved = call.FirstArgument.ShouldBeOfType<AgentRunReattachReservation>();
            var serialized = global::Hangfire.Storage.InvocationData.SerializeJob(global::Hangfire.Common.Job.FromExpression<IAgentRunExecutor>(e => e.ReattachAsync(reserved, CancellationToken.None)));
            var payload = serialized.DeserializeJob().Args[0].ShouldBeOfType<AgentRunReattachReservation>();
            payload.ShouldBe(reserved);
            _reservations[runId] = payload;
            var before = await dispatcher.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
            await BuildExecutor(dispatcher, new ScriptedHarness()).ReattachAsync(runId, CancellationToken.None);
            var afterLegacy = await dispatcher.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
            afterLegacy.OwnerId.ShouldBeNull();
            afterLegacy.ReattachReservationId.ShouldBe(before.ReattachReservationId);
            afterLegacy.LeaseExpiresAt.ShouldBe(before.LeaseExpiresAt);
            await File.WriteAllTextAsync(gate, "release the existing physical process");
            var captures = new RecordingLogCaptureBridge();
            await Task.WhenAll(ReattachAsync(runId, new ScriptedHarness(), captures), ReattachAsync(runId, new ScriptedHarness(), captures));
            captures.OpenRequests.Count.ShouldBe(1, "only the activated reservation may open the physical process for observation");
            var finished = await dispatcher.Resolve<IAgentRunService>().GetAsync(runId, CancellationToken.None);
            finished.Status.ShouldBe(AgentRunStatus.Succeeded);
            finished.FenceEpoch.ShouldBe(payload.Epoch);
            JsonSerializer.Deserialize<SandboxHandle>(finished.RunnerHandleJson!, AgentJson.Options)!.ProcessId.ShouldBe(handle.ProcessId);
            var rows = await dispatcher.Resolve<CodeSpaceDbContext>().AgentRunEvent.AsNoTracking().Where(e => e.AgentRunId == runId).ToListAsync();
            rows.Count(e => e.WriterKind == "worker" && e.Text == "recovered").ShouldBe(1);
            rows.Where(e => e.WriterKind == "worker").All(e => e.WriterOwnerId == finished.OwnerId && e.WriterEpoch == payload.Epoch).ShouldBeTrue();
            rows.ShouldContain(e => e.WriterKind == "system");
        }
        finally { jobs.AutoExecute = autoExecute; }
    }

    [Fact]
    public async Task Revived_original_observer_cannot_append_or_kill_successors_process_or_delete_its_workspace()
    {
        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        var gate = Path.Combine(NewSpoolDir(), "release");
        var harness = new ScriptedHarness($"echo started; while [ ! -f '{gate}' ]; do sleep 0.1; done; echo recovered");
        using var originalScope = _fixture.BeginScope();
        var reached = new TaskCompletionSource<AgentRunOwnerToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instrumented = new InstrumentedAgentRunService(originalScope.Resolve<IAgentRunService>()) { BeforeOwnedAppendAsync = async owner => { reached.TrySetResult(owner); await resume.Task; } };
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = BuildExecutor(originalScope, harness, runs: instrumented).ExecuteAsync(runId, bounded.Token);
        Task? successor = null;
        try
        {
            var stale = await reached.Task.WaitAsync(bounded.Token);
            using var reclaim = _fixture.BeginScope();
            var runs = reclaim.Resolve<IAgentRunService>();
            var launched = await runs.GetAsync(runId, bounded.Token);
            var handle = JsonSerializer.Deserialize<SandboxHandle>(launched.RunnerHandleJson!, AgentJson.Options)!;
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await LapseLeaseAsync(runId);
            _reservations[runId] = (await runs.ReserveReattachAsync(runId, bounded.Token))!;
            successor = ReattachAsync(runId, new ScriptedHarness());
            AgentRun current;
            do
            {
                current = await runs.GetAsync(runId, bounded.Token);
                if (current.OwnerId is null) await Task.Delay(20, bounded.Token);
            } while (current.OwnerId is null);
            current.OwnerId.ShouldNotBe(stale.OwnerId);
            resume.SetResult();
            await Should.ThrowAsync<CodeSpace.Core.Services.Agents.Exceptions.AgentRunOwnershipLostException>(() => original);
            Directory.Exists(harness.ObservedWorkspace).ShouldBeTrue("the losing observer cannot delete the shared workspace");
            var durable = (ISandboxDurableRunner)reclaim.Resolve<ISandboxRunnerRegistry>().Resolve(handle.Kind);
            (await durable.ProbeAsync(handle, bounded.Token)).State.ShouldBe(SandboxRunState.Running, "losing observation must not terminate the shared process");
            await File.WriteAllTextAsync(gate, "release", bounded.Token);
            await successor.WaitAsync(bounded.Token);
            var completed = await runs.GetAsync(runId, bounded.Token);
            completed.Status.ShouldBe(AgentRunStatus.Succeeded);
            completed.OwnerId.ShouldBe(current.OwnerId);
            var events = await reclaim.Resolve<CodeSpaceDbContext>().AgentRunEvent.AsNoTracking().Where(e => e.AgentRunId == runId).ToListAsync();
            events.ShouldNotContain(e => e.WriterOwnerId == stale.OwnerId);
            events.Count(e => e.Text == "recovered").ShouldBe(1);
        }
        finally
        {
            resume.TrySetResult();
            await File.WriteAllTextAsync(gate, "release");
            bounded.Cancel();
            try { await original; } catch { }
            if (successor != null) try { await successor.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (harness.ObservedWorkspace is { } workspace && Directory.Exists(workspace)) Directory.Delete(workspace, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sealed_auto_run_keeps_its_sealed_task_and_a_current_worker_re_attaches_its_tail_whatever_the_fleet_gate_said_at_launch(bool everyLiveWorkerReadsSealedPayloadsAtLaunch)
    {
        if (OperatingSystem.IsWindows()) return;

        // An auto run (no pinned model) re-persists its task with the resolved model at launch. Written through the fleet
        // gate while a previous-version worker was live, that write unsealed the Running row: a re-attach then rebuilt
        // the launch's redactor without the task's workflow secrets, failed the handle's fingerprint and landed the run
        // marker-only, its tail lost. No previous-version worker ever launches a Running row, so nothing gained.
        var secret = $"CANARY-reattach-{Guid.NewGuid():N}";
        var teamId = await SeedTeamAsync();
        var credentialId = await SeedModelCredentialAsync(teamId, "scripted-provider", "sk-reattach-gate-5e81d0");
        await SeedDefaultModelAsync(credentialId, "credential-default-model");
        var runId = await CreateSealedAutoRunAsync(teamId, credentialId, secret);
        var gate = Path.Combine(NewSpoolDir(), "release");
        var harness = new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY", script: $"echo started; while [ ! -f '{gate}' ]; do sleep 0.1; done; echo recovered");
        using var originalScope = _fixture.BeginScope();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instrumented = new InstrumentedAgentRunService(originalScope.Resolve<IAgentRunService>()) { BeforeOwnedAppendAsync = async _ => { reached.TrySetResult(); await resume.Task; } };
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var original = BuildExecutor(originalScope, harness, runs: instrumented, sealer: GatedSealer(originalScope, everyLiveWorkerReadsSealedPayloadsAtLaunch)).ExecuteAsync(runId, bounded.Token);
        Task? successor = null;
        try
        {
            await reached.Task.WaitAsync(bounded.Token);
            using var reclaim = _fixture.BeginScope();
            var runs = reclaim.Resolve<IAgentRunService>();
            var launched = await runs.GetAsync(runId, bounded.Token);
            var handle = JsonSerializer.Deserialize<SandboxHandle>(launched.RunnerHandleJson!, AgentJson.Options)!;
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);

            launched.SealedTaskCiphertext.ShouldNotBeNull("the launch re-persisted the resolved model onto a row that was sealed, so it stays sealed");
            launched.TaskJson.ShouldNotContain(secret);
            JsonSerializer.Deserialize<AgentTask>(launched.TaskJson, AgentJson.Options)!.Model.ShouldBe("credential-default-model", "precondition: the auto run re-persisted its resolved model");

            await LapseLeaseAsync(runId);
            _reservations[runId] = (await runs.ReserveReattachAsync(runId, bounded.Token))!;
            successor = ReattachAsync(runId, harness, sealer: GatedSealer(reclaim, everyLiveWorkerReadsSealedPayloads: true));
            AgentRun current;
            do
            {
                current = await runs.GetAsync(runId, bounded.Token);
                if (current.OwnerId is null || current.OwnerId == launched.OwnerId) await Task.Delay(20, bounded.Token);
            } while (current.OwnerId is null || current.OwnerId == launched.OwnerId);
            resume.SetResult();
            await Should.ThrowAsync<CodeSpace.Core.Services.Agents.Exceptions.AgentRunOwnershipLostException>(() => original);
            await File.WriteAllTextAsync(gate, "release", bounded.Token);
            await successor.WaitAsync(bounded.Token);

            var completed = await runs.GetAsync(runId, bounded.Token);
            completed.Status.ShouldBe(AgentRunStatus.Succeeded, "a re-attach that cannot rebuild the launch's redactor (the handle's fingerprint differs) does not read the tail; a later sweep lands the run marker-only");
            completed.ResultJson.ShouldNotBeNull().ShouldNotContain("reattach-marker-only");
            var events = await reclaim.Resolve<CodeSpaceDbContext>().AgentRunEvent.AsNoTracking().Where(e => e.AgentRunId == runId).ToListAsync(bounded.Token);
            events.Count(e => e.Text == "recovered").ShouldBe(1, "the line the agent wrote while no worker observed it is captured exactly once");
        }
        finally
        {
            resume.TrySetResult();
            await File.WriteAllTextAsync(gate, "release");
            bounded.Cancel();
            try { await original; } catch { }
            if (successor != null) try { await successor.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    [Fact]
    public async Task Real_process_multi_chunk_terminal_drain_checkpoints_honors_cancel_and_reattaches_without_duplicates()
    {
        if (OperatingSystem.IsWindows()) return;

        // Real detached process emits 280 lines of ~64 KiB (~18.3 MiB, spanning 3 x 8 MiB read passes) and exits 0.
        // Observer 1 attaches after exit:
        //   - live pass reads chunk 1 (~8 MiB) + checkpoints;
        //   - CompleteFromSpoolAsync -> DrainAllFramesAsync reads chunk 2 (~8 MiB), checkpoints to Postgres, and cancels ct;
        //   - DrainAllFramesAsync immediately stops (does NOT drain chunk 3).
        // Observer 2 re-attaches via ReattachAsync from the persisted mid-drain checkpoint -> drains ONLY chunk 3 -> Succeeded,
        // with every single line 1..280 persisted exactly once (0 duplicates, 0 lost lines).
        const int totalLines = 280;
        const string script =
            "s='xxxxxxxxxxxxxxxx'; i=0; while [ $i -lt 12 ]; do s=\"$s$s\"; i=$((i+1)); done; " +
            "n=1; while [ $n -le 280 ]; do printf 'line-%03d-%s\\n' \"$n\" \"$s\"; n=$((n+1)); done";

        var teamId = await SeedTeamAsync();
        var runId = await CreateScriptedRunAsync(teamId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        SandboxHandle handle;
        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            handle = await runner.LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", script }, TimeoutSeconds = 60 }, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(handle.ProcessId);
            _spoolDirs.Add(handle.SpoolDirectory);
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            // Wait for the real process to finish writing the entire ~18 MiB spool and write its exit marker.
            var exitFile = Path.Combine(handle.SpoolDirectory, "exit");
            for (var wait = 0; wait < 200 && !File.Exists(exitFile); wait++)
                await Task.Delay(50);
            File.Exists(exitFile).ShouldBeTrue("precondition: real process finished and wrote exit marker");

            using var cancelMidDrain = new CancellationTokenSource();
            var buffered = new List<AgentEvent>();
            var checkpoints = new List<long>();
            await Should.ThrowAsync<OperationCanceledException>(() => runner.AttachAsync(
                handle,
                (frame, _) =>
                {
                    var line = frame.Text.Trim();
                    var dash = line.IndexOf('-', 5);
                    var tag = dash > 0 ? line[..dash] : line;
                    buffered.Add(new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = tag });
                    return Task.CompletedTask;
                },
                cancelMidDrain.Token,
                async (offset, _) =>
                {
                    if (buffered.Count > 0)
                    {
                        await svc.AppendEventsAsync(runId, buffered.ToList(), CancellationToken.None);
                        buffered.Clear();
                    }
                    await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle with { StdoutOffset = offset }, AgentJson.Options), CancellationToken.None);
                    checkpoints.Add(offset);
                    // Checkpoint 1 = live pass (0..8 MiB); Checkpoint 2 = first batch inside CompleteFromSpoolAsync -> DrainAllFramesAsync (8..16 MiB).
                    if (checkpoints.Count >= 2)
                        cancelMidDrain.Cancel();
                }));

            checkpoints.Count.ShouldBe(2, "must checkpoint live batch + first terminal-drain batch and stop immediately on cancel");
            checkpoints[1].ShouldBeGreaterThan(checkpoints[0]);
            buffered.ShouldBeEmpty("no post-cancel frames should have been delivered");
        }

        // Verify mid-drain checkpoint landed in Postgres before re-attach.
        int preReattachCount;
        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Running);
            var savedHandle = JsonSerializer.Deserialize<SandboxHandle>(run.RunnerHandleJson!, AgentJson.Options)!;
            savedHandle.StdoutOffset.ShouldBeGreaterThan(8 * 1024 * 1024, "mid-drain checkpoint advanced past the first 8 MiB chunk");
            preReattachCount = (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).Count;
            preReattachCount.ShouldBeLessThan(totalLines, "observer 1 stopped mid-drain before reaching the tail");
        }

        // Reclaim and re-attach using a compact-tag harness so only the remaining chunk 3 lines are appended.
        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, new TagExtractingScriptedHarness());

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, "re-attached observer drained chunk 3 and completed cleanly");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            var expected = Enumerable.Range(1, totalLines).Select(i => $"line-{i:D3}").ToArray();
            events.Select(e => e.Text).ShouldBe(expected, "every line across all 3 chunks must appear exactly once with zero duplicates and zero loss");
        }
    }

    [Fact]
    public async Task Real_process_timeout_drains_multi_chunk_output_with_checkpoints()
    {
        if (OperatingSystem.IsWindows()) return;

        // Real detached process writes 200 lines of ~64 KiB (~13 MiB, >8 MiB MaxReadChunk) then hangs until TimeoutSeconds=1 fires.
        // TimeoutAsync kills the sleeper and drains all remaining stdout via DrainAllFramesAsync with per-batch checkpoints.
        const int totalLines = 200;
        const string script =
            "s='xxxxxxxxxxxxxxxx'; i=0; while [ $i -lt 12 ]; do s=\"$s$s\"; i=$((i+1)); done; " +
            "n=1; while [ $n -le 200 ]; do printf 'tout-%03d-%s\\n' \"$n\" \"$s\"; n=$((n+1)); done; sleep 30";

        using var scope = _fixture.BeginScope();
        var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);

        var handle = await runner.LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", script }, TimeoutSeconds = 1 }, Guid.NewGuid().ToString("N"), CancellationToken.None);
        _pidsToKill.Add(handle.ProcessId);
        _spoolDirs.Add(handle.SpoolDirectory);

        // Wait briefly so the process finishes printing >12 MiB and reaches the 1s deadline while still sleeping.
        var stdoutPath = Path.Combine(handle.SpoolDirectory, "out.log");
        for (var wait = 0; wait < 100 && (!File.Exists(stdoutPath) || new FileInfo(stdoutPath).Length < 12_000_000); wait++)
            await Task.Delay(50);

        var seenTags = new List<string>();
        var checkpoints = new List<long>();
        var result = await runner.AttachAsync(
            handle,
            (frame, _) =>
            {
                var line = frame.Text.Trim();
                var dash = line.IndexOf('-', 5);
                seenTags.Add(dash > 0 ? line[..dash] : line);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (offset, _) =>
            {
                checkpoints.Add(offset);
                return Task.CompletedTask;
            });

        result.Status.ShouldBe(SandboxStatus.TimedOut);
        var expected = Enumerable.Range(1, totalLines).Select(i => $"tout-{i:D3}").ToArray();
        seenTags.ShouldBe(expected, ignoreOrder: false, customMessage: "timeout drain must deliver every line beyond the 8 MiB chunk boundary");
        checkpoints.Count.ShouldBeGreaterThanOrEqualTo(2, "multi-chunk timeout drain must advance checkpoints per complete batch");
        checkpoints[^1].ShouldBeGreaterThan(8 * 1024 * 1024);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Reattach_after_final_eof_checkpoint_preserves_harness_reported_failure_without_duplicate_events(string harnessKind)
    {
        if (OperatingSystem.IsWindows()) return;

        // Real detached process emits >8 MiB of output so chunk 1 is checkpointed in the live pass and the final
        // chunk (containing Codex's turn.failed or Claude's is_error:true) is drained and checkpointed to exact EOF
        // by DrainAllFramesAsync, while the OS process exits 0. Observer 1 cancels inside that final EOF checkpoint
        // (simulating a worker crash AFTER the final checkpoint succeeded and BEFORE run finalization commits).
        // Observer 2 then re-attaches via ReattachAsync: the run must still land Failed with the recovered error
        // message and session id, and zero duplicate events in agent_run_event.
        const string modelKey = "sk-eof-reattach-failure-key-9e4d2a1b";
        IAgentHarness harness;
        string provider;
        string model;
        string sessionId;
        string expectedError;
        string openingLine;
        string assistantLine;
        string padPrefix;
        string terminalFailureLine;

        if (harnessKind == "codex")
        {
            harness = new CodexHarness();
            provider = "OpenAI";
            model = "gpt-5.4";
            sessionId = "019f01b0-6aad-72a0-a14e-1c9fc9d1387a";
            expectedError = "upstream gateway 502 bad gateway";
            openingLine = "{\"type\":\"thread.started\",\"thread_id\":\"" + sessionId + "\"}";
            assistantLine = "{\"type\":\"item.completed\",\"item\":{\"id\":\"item_1\",\"type\":\"agent_message\",\"text\":\"working on task\"}}";
            padPrefix = "{\"type\":\"turn.started\",\"pad\":\"";
            terminalFailureLine = "{\"type\":\"turn.failed\",\"error\":{\"message\":\"" + expectedError + "\"}}";
        }
        else
        {
            harness = new ClaudeCodeHarness();
            provider = "Anthropic";
            model = "claude-sonnet-4-6";
            sessionId = "019f01b0-6aad-72a0-a14e-1c9fc9d1387b";
            expectedError = "rate limit exceeded (429)";
            openingLine = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"" + sessionId + "\",\"model\":\"" + model + "\"}";
            assistantLine = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"working on task\"}]}}";
            padPrefix = "{\"type\":\"system\",\"subtype\":\"hook_progress\",\"pad\":\"";
            terminalFailureLine = "{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true,\"result\":\"" + expectedError + "\",\"usage\":{\"input_tokens\":120,\"output_tokens\":15}}";
        }

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, provider, modelKey);
        Guid runId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            runId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = "verify eof failure recovery", Harness = harness.Kind, Model = model, ModelCredentialId = credId, TimeoutSeconds = 1800 },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // Emit >8 MiB via suppressed lifecycle lines so DrainAllFramesAsync drains the final chunk carrying the
        // terminal failure event, then exit 0 cleanly.
        var script =
            $"printf '%s\\n' '{openingLine}'; " +
            $"printf '%s\\n' '{assistantLine}'; " +
            "s='xxxxxxxxxxxxxxxx'; i=0; while [ $i -lt 12 ]; do s=\"$s$s\"; i=$((i+1)); done; " +
            $"n=1; while [ $n -le 150 ]; do printf '%s%s\"}}\\n' '{padPrefix}' \"$s\"; n=$((n+1)); done; " +
            $"printf '%s\\n' '{terminalFailureLine}'; exit 0";

        long stdoutLength;
        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            var launched = await runner.LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = ["-c", script], TimeoutSeconds = 60 }, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(launched.ProcessId);
            _spoolDirs.Add(launched.SpoolDirectory);

            var handle = launched with { InjectedKeyFingerprint = new SecretRedactor([modelKey]).Fingerprint };
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            var exitFile = Path.Combine(handle.SpoolDirectory, "exit");
            for (var wait = 0; wait < 200 && !File.Exists(exitFile); wait++)
                await Task.Delay(50);
            File.Exists(exitFile).ShouldBeTrue("precondition: detached process finished with exit code 0");
            (await File.ReadAllTextAsync(exitFile)).Trim().ShouldBe("0");

            stdoutLength = new FileInfo(Path.Combine(handle.SpoolDirectory, "out.log")).Length;
            stdoutLength.ShouldBeGreaterThan(8 * 1024 * 1024, "precondition: spool spans multiple 8 MiB read passes");

            using var crashBeforeFinalize = new CancellationTokenSource();
            var buffered = new List<AgentEvent>();
            var checkpoints = new List<long>();
            await Should.ThrowAsync<OperationCanceledException>(() => runner.AttachAsync(
                handle,
                (frame, _) =>
                {
                    buffered.AddRange(harness.ParseEvents(frame.Text));
                    return Task.CompletedTask;
                },
                crashBeforeFinalize.Token,
                async (offset, _) =>
                {
                    if (buffered.Count > 0)
                    {
                        await svc.AppendEventsAsync(runId, buffered.ToList(), CancellationToken.None);
                        buffered.Clear();
                    }
                    await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle with { StdoutOffset = offset }, AgentJson.Options), CancellationToken.None);
                    checkpoints.Add(offset);
                    // Interrupt AFTER the final EOF checkpoint succeeds and BEFORE run finalization can commit.
                    if (offset == stdoutLength)
                        crashBeforeFinalize.Cancel();
                }));

            checkpoints.Count.ShouldBeGreaterThanOrEqualTo(2, "live pass + final DrainAllFramesAsync EOF checkpoint");
            checkpoints[^1].ShouldBe(stdoutLength);
            buffered.ShouldBeEmpty();
        }

        // Verify the run is still Running with checkpoint at exact EOF and all 3 normalized events already durable.
        IReadOnlyList<AgentRunEvent> preReattachEvents;
        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Running);
            JsonSerializer.Deserialize<SandboxHandle>(run.RunnerHandleJson!, AgentJson.Options)!.StdoutOffset
                .ShouldBe(stdoutLength, "the final checkpoint reached exact EOF before the simulated crash");

            preReattachEvents = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            preReattachEvents.Select(e => e.Kind).ShouldBe([AgentEventKind.Started, AgentEventKind.AssistantMessage, AgentEventKind.Error]);
            preReattachEvents[^1].Text.ShouldBe(expectedError);
        }

        // Reclaim and re-attach through the real executor with the real Codex/Claude harness.
        using (var scope = _fixture.BeginScope())
        {
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await scope.Resolve<IAgentRunService>().ReserveReattachAsync(runId, CancellationToken.None))!;
            _reservations[runId].ShouldNotBeNull();
        }

        await ReattachAsync(runId, harness);

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Failed, "a harness-reported failure before an EOF checkpoint must remain Failed even when the process exited 0");
            run.Error.ShouldBe(expectedError, "the pre-checkpoint harness error message must be recovered on re-attach");

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            result.ExitReason.ShouldBe("harness-reported-failure");
            result.SessionId.ShouldBe(sessionId, "pre-checkpoint run facts must also be reconstructed on re-attach");
            if (harnessKind == "claude")
            {
                result.Model.ShouldBe(model);
                result.TokenUsage.ShouldNotBeNull();
                result.TokenUsage!.InputTokens.ShouldBe(120);
                result.TokenUsage!.OutputTokens.ShouldBe(15);
            }

            var postReattachEvents = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            postReattachEvents.Select(e => (e.Id, e.Sequence, e.Kind, e.Text))
                .ShouldBe(preReattachEvents.Select(e => (e.Id, e.Sequence, e.Kind, e.Text)),
                    customMessage: "reconstructing fold state on re-attach must not duplicate already-persisted events");
        }
    }

    [Theory]
    [InlineData(true, true)]   // missing out.log, DB already persisted turn.failed -> recovers Failed + exact error
    [InlineData(false, true)]  // truncated out.log (< checkpoint), DB already persisted turn.failed -> recovers Failed + exact error
    [InlineData(true, false)]  // missing out.log, DB lacks terminal failure -> fails closed (never Succeeded)
    [InlineData(false, false)] // truncated out.log (< checkpoint), DB lacks terminal failure -> fails closed (never Succeeded)
    public async Task Reattach_when_spool_prefix_is_missing_or_truncated_never_turns_run_into_succeeded(bool deleteSpool, bool persistedFailureInDb)
    {
        if (OperatingSystem.IsWindows()) return;

        const string modelKey = "sk-missing-truncated-spool-key-4a8c1e";
        const string sessionId = "019f01b0-6aad-72a0-a14e-1c9fc9d13890";
        const string expectedError = "upstream gateway 503 service unavailable";
        var harness = new CodexHarness();

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "OpenAI", modelKey);
        Guid runId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            runId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = "verify incomplete spool recovery", Harness = harness.Kind, Model = "gpt-5.4", ModelCredentialId = credId, TimeoutSeconds = 1800 },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var openingLine = "{\"type\":\"thread.started\",\"thread_id\":\"" + sessionId + "\"}";
        var assistantLine = "{\"type\":\"item.completed\",\"item\":{\"id\":\"item_1\",\"type\":\"agent_message\",\"text\":\"working on task\"}}";
        var failureLine = "{\"type\":\"turn.failed\",\"error\":{\"message\":\"" + expectedError + "\"}}";
        var fullSpoolText = openingLine + "\n" + assistantLine + "\n" + failureLine + "\n";
        var checkpointOffset = System.Text.Encoding.UTF8.GetByteCount(fullSpoolText);

        var spoolDir = NewSpoolDir();
        var stdoutPath = Path.Combine(spoolDir, "out.log");
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");
        if (!deleteSpool)
        {
            // Truncate out.log strictly before the failure line and checkpoint offset.
            await File.WriteAllTextAsync(stdoutPath, openingLine + "\n");
            new FileInfo(stdoutPath).Length.ShouldBeLessThan(checkpointOffset);
        }

        var persistedEvents = new List<AgentEvent>();
        persistedEvents.AddRange(harness.ParseEvents(openingLine));
        persistedEvents.AddRange(harness.ParseEvents(assistantLine));
        if (persistedFailureInDb)
            persistedEvents.AddRange(harness.ParseEvents(failureLine));

        var handle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480091,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            StdoutOffset = checkpointOffset,
            InjectedKeyFingerprint = new SecretRedactor([modelKey]).Fingerprint,
        };

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            await svc.AppendEventsAsync(runId, persistedEvents, CancellationToken.None);
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await svc.ReserveReattachAsync(runId, CancellationToken.None)).ShouldNotBeNull();
        }

        await ReattachAsync(runId, harness);

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Failed, "missing or truncated stdout spool before checkpoint must never resolve as Succeeded");

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            result.SessionId.ShouldBe(sessionId, "persisted run facts must still be recovered from durable events");

            if (persistedFailureInDb)
            {
                run.Error.ShouldBe(expectedError);
                result.ExitReason.ShouldBe("harness-reported-failure");
            }
            else
            {
                result.ExitReason.ShouldBe("reattach-spool-incomplete");
                run.Error.ShouldNotBeNull().ShouldContain(checkpointOffset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            (await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None)).Count
                .ShouldBe(persistedEvents.Count, "fallback reconstruction must not duplicate already-persisted events");
        }
    }

    [Theory]
    [InlineData(false)] // Direct resume from legacy mid-line checkpoint inside secret (native already at checkpoint)
    [InlineData(true)]  // Native capture behind legacy mid-line checkpoint (backfill + resume without double-splicing)
    public async Task Reattach_from_legacy_midline_checkpoint_inside_secret_redacts_across_boundary_without_leaks(bool nativeBehindCheckpoint)
    {
        if (OperatingSystem.IsWindows()) return;

        const int readChunk = 8 * 1024 * 1024;
        const string secret = "sk-legacy-midline-boundary-secret-7e3f1a9c5b2d";
        var redactor = new SecretRedactor([secret]);

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", secret);
        var runId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        // Stage a legacy spool whose persisted StdoutOffset lands 12 characters into the secret on a >8 MiB line.
        const string prefixLine = "prefix-line\n";
        var longLineHead = new string('x', readChunk - 12);
        var fullSpool = prefixLine + longLineHead + secret + "\npost-crash-line\n";
        var legacyMidLineOffset = System.Text.Encoding.UTF8.GetByteCount(prefixLine) + readChunk;

        var spoolDir = NewSpoolDir();
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), System.Text.Encoding.UTF8.GetBytes(fullSpool));
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var harness = new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY");
        var handle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480092,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            StdoutOffset = legacyMidLineOffset,
            InjectedKeyFingerprint = redactor.Fingerprint,
        };

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            // Open a real native-record execution for this run:
            //   - nativeBehindCheckpoint=true: 0 records persisted -> Reattach rewinds native to 0 and backfills [0, legacyMidLineOffset).
            //   - nativeBehindCheckpoint=false: pre-checkpoint prefix already recorded -> Reattach resumes directly at legacyMidLineOffset.
            var plane = scope.Resolve<INativeRecordPlane>();
            var pump = await AgentNativeRecordPump.OpenAsync(
                plane,
                new NativeRecordCaptureRequest
                {
                    TeamId = teamId,
                    AgentRunId = runId,
                    HarnessTypeKey = AgentNativeRecordPump.HarnessTypeKeyOf(harness),
                    ModelCallObservationCoverage = AgentNativeRecordPump.ModelCallObservationCoverageOf(harness),
                    RunnerKind = LocalProcessRunner.LocalKind,
                    RunnerLocatorJson = JsonSerializer.Serialize(new { spoolDirectory = spoolDir }, AgentJson.Options),
                    WorkerFenceEpoch = 1,
                    Channel = NativeRecordChannel.Stdout,
                },
                redactor,
                NullLogger.Instance,
                CancellationToken.None);

            if (!nativeBehindCheckpoint)
            {
                var preStream = redactor.CreateFrameStream();
                var preFrames = new List<SandboxOutputFrame>();
                LocalProcessRunner.ReplayFrames(spoolDir, legacyMidLineOffset, preFrames.Add, CancellationToken.None);
                foreach (var frame in preFrames)
                {
                    var redacted = preStream.Redact(frame.Text, frame.IsComplete);
                    await pump.CaptureAsync(frame, redacted, harness, CancellationToken.None, parseLine: frame.IsComplete ? null : redacted);
                }
                await pump.FlushAsync(CancellationToken.None);
            }

            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await svc.ReserveReattachAsync(runId, CancellationToken.None)).ShouldNotBeNull();
        }

        using (var scope = _fixture.BeginScope())
        {
            var plane = scope.Resolve<INativeRecordPlane>();
            await BuildExecutor(scope, harness, nativeRecords: plane).ReattachAsync(_reservations[runId], CancellationToken.None);
        }

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, run.Error);

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            var transcript = result.TranscriptArtifactId is { } transcriptId
                ? System.Text.Encoding.UTF8.GetString((await scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>().GetBytesAsync(teamId, transcriptId, CancellationToken.None))!.Bytes)
                : result.Transcript;

            transcript.ShouldContain(SecretRedactor.Placeholder);
            transcript.ShouldContain("post-crash-line");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.ShouldContain(e => e.Text == "post-crash-line");

            var nativeRecords = await db.WorkflowRunNativeRecord.AsNoTracking()
                .Where(r => r.AgentRunId == runId)
                .OrderBy(r => r.SourceOffsetBytes)
                .ThenBy(r => r.Ordinal)
                .ToListAsync();
            nativeRecords.ShouldNotBeEmpty();

            if (nativeBehindCheckpoint)
            {
                nativeRecords[0].SourceOffsetBytes.ShouldBe(0, "native backfill must start cleanly at byte 0");
                nativeRecords.Select(r => r.SourceOffsetBytes).Distinct().Count().ShouldBe(nativeRecords.Count, "native backfill must not duplicate or double-splice ranges");
            }

            var persistedTexts = new List<string> { transcript, run.ResultJson ?? "" };
            persistedTexts.AddRange(events.Select(e => e.Text ?? ""));
            persistedTexts.AddRange(events.Select(e => e.DataJson ?? ""));
            persistedTexts.AddRange(nativeRecords.Select(r => r.InlinePayload ?? ""));

            foreach (var payload in persistedTexts)
                for (var start = 0; start + 6 <= secret.Length; start++)
                    payload.Contains(secret.Substring(start, 6), StringComparison.Ordinal)
                        .ShouldBeFalse($"no fragment of the split secret ('{secret.Substring(start, 6)}') may leak into persisted transcript, native records, events, or result");
        }
    }

    [Fact]
    public async Task Protocol_colliding_secret_produces_identical_events_verdict_and_redaction_across_live_and_reattach()
    {
        if (OperatingSystem.IsWindows()) return;

        // A workflow secret whose literal value equals Codex's protocol event type ("turn.failed"):
        //   - Live execution parses raw frames before redacting normalized events, so Kind remains Error and Status=Failed.
        //   - Re-attach prefix replay must follow the exact same order, producing identical event kinds, terminal status,
        //     and redacted error/event/transcript/native-record outputs without downgrading turn.failed to Warning.
        const string collidingSecret = "turn.failed";
        const string sessionId = "019f01b0-6aad-72a0-a14e-1c9fc9d13895";
        var openingLine = "{\"type\":\"thread.started\",\"thread_id\":\"" + sessionId + "\"}";
        var assistantLine = "{\"type\":\"item.completed\",\"item\":{\"id\":\"item_1\",\"type\":\"agent_message\",\"text\":\"before turn.failed check\"}}";
        var failureLine = "{\"type\":\"turn.failed\",\"error\":{\"message\":\"provider aborted at turn.failed\"}}";
        var script = $"printf '%s\\n%s\\n%s\\n' '{openingLine}' '{assistantLine}' '{failureLine}'; exit 0";

        var teamId = await SeedTeamAsync();
        var liveHarness = new ScriptedCodexHarness(script);

        // 1. Live execution through ExecuteAsync (Goal embeds collidingSecret so AgentTaskSecrets seals and re-opens it,
        //    matching real workflow secret staging).
        Guid liveRunId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            liveRunId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = $"live check with {collidingSecret}", Harness = liveHarness.Kind, Model = "gpt-5.4", TimeoutSeconds = 60, WorkflowSecrets = [collidingSecret] },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
            await BuildExecutor(scope, liveHarness, nativeRecords: scope.Resolve<INativeRecordPlane>(), sealer: GatedSealer(scope, everyLiveWorkerReadsSealedPayloads: true))
                .ExecuteAsync(liveRunId, CancellationToken.None);

        // 2. Re-attach execution after the exact same spool was already checkpointed at EOF.
        Guid reattachRunId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            reattachRunId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = $"reattach check with {collidingSecret}", Harness = liveHarness.Kind, Model = "gpt-5.4", TimeoutSeconds = 60, WorkflowSecrets = [collidingSecret] },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(reattachRunId, CancellationToken.None);

        var spoolDir = NewSpoolDir();
        var fullSpool = openingLine + "\n" + assistantLine + "\n" + failureLine + "\n";
        var eofOffset = System.Text.Encoding.UTF8.GetByteCount(fullSpool);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "out.log"), fullSpool);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var redactor = new SecretRedactor([collidingSecret]);
        var prePersisted = new[] { openingLine, assistantLine, failureLine }
            .SelectMany(line => liveHarness.ParseEvents(line))
            .Select(ev => new AgentEvent
            {
                Kind = ev.Kind,
                Text = redactor.Redact(ev.Text),
                Data = ev.Data is { } d ? JsonDocument.Parse(redactor.Redact(d.GetRawText())).RootElement.Clone() : null,
            })
            .ToList();

        var reattachHandle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480093,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            StdoutOffset = eofOffset,
            InjectedKeyFingerprint = redactor.Fingerprint,
        };

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var seeded = await svc.GetAsync(reattachRunId, CancellationToken.None);
            seeded.SealedTaskCiphertext.ShouldNotBeNull("precondition: workflow secret is sealed on the run row so re-attach rebuilds the matching redactor");
            await svc.AppendEventsAsync(reattachRunId, prePersisted, CancellationToken.None);
            await svc.SetRunnerHandleAsync(reattachRunId, JsonSerializer.Serialize(reattachHandle, AgentJson.Options), CancellationToken.None);
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {reattachRunId}");
            _reservations[reattachRunId] = (await svc.ReserveReattachAsync(reattachRunId, CancellationToken.None)).ShouldNotBeNull();
        }

        using (var scope = _fixture.BeginScope())
            await BuildExecutor(scope, liveHarness, nativeRecords: scope.Resolve<INativeRecordPlane>(), sealer: GatedSealer(scope, everyLiveWorkerReadsSealedPayloads: true))
                .ReattachAsync(_reservations[reattachRunId], CancellationToken.None);

        // 3. Compare live vs re-attach outcomes, events, and redaction.
        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var db = scope.Resolve<CodeSpaceDbContext>();
            var liveRun = await svc.GetAsync(liveRunId, CancellationToken.None);
            var reattachRun = await svc.GetAsync(reattachRunId, CancellationToken.None);

            liveRun.Status.ShouldBe(AgentRunStatus.Failed);
            reattachRun.Status.ShouldBe(liveRun.Status, "re-attach must land on the exact same Failed status as live execution");
            liveRun.Error.ShouldBe("provider aborted at ***");
            reattachRun.Error.ShouldBe(liveRun.Error, "re-attach must recover the exact same redacted error text");

            var liveResult = JsonSerializer.Deserialize<AgentRunResult>(liveRun.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            var reattachResult = JsonSerializer.Deserialize<AgentRunResult>(reattachRun.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            liveResult.ExitReason.ShouldBe("harness-reported-failure");
            reattachResult.ExitReason.ShouldBe(liveResult.ExitReason);
            liveResult.SessionId.ShouldBe(sessionId);
            reattachResult.SessionId.ShouldBe(liveResult.SessionId);

            var liveEvents = await svc.GetEventsAsync(liveRunId, teamId, 0, CancellationToken.None);
            var reattachEvents = await svc.GetEventsAsync(reattachRunId, teamId, 0, CancellationToken.None);

            liveEvents.Select(e => e.Kind).ShouldBe([AgentEventKind.Started, AgentEventKind.AssistantMessage, AgentEventKind.Error]);
            reattachEvents.Select(e => (e.Kind, e.Text, e.DataJson)).ShouldBe(liveEvents.Select(e => (e.Kind, e.Text, e.DataJson)));

            var liveNative = await db.WorkflowRunNativeRecord.AsNoTracking().Where(r => r.AgentRunId == liveRunId).ToListAsync();
            liveNative.ShouldNotBeEmpty();

            var allPersisted = new List<string> { liveRun.ResultJson ?? "", reattachRun.ResultJson ?? "", liveResult.Transcript, reattachResult.Transcript };
            allPersisted.AddRange(liveEvents.Select(e => e.Text ?? ""));
            allPersisted.AddRange(liveEvents.Select(e => e.DataJson ?? ""));
            allPersisted.AddRange(reattachEvents.Select(e => e.Text ?? ""));
            allPersisted.AddRange(reattachEvents.Select(e => e.DataJson ?? ""));
            allPersisted.AddRange(liveNative.Select(r => r.InlinePayload ?? ""));

            foreach (var payload in allPersisted)
                payload.ShouldNotContain(collidingSecret, customMessage: "the protocol-colliding secret must remain redacted in all persisted artifacts");
        }
    }

    [Fact]
    public async Task Reattach_from_legacy_midline_checkpoint_at_current_eof_preserves_redactor_carry_until_live_producer_appends_rest()
    {
        if (OperatingSystem.IsWindows()) return;

        // Staged live-producer race:
        //   1. Real detached process writes ONLY up to a legacy mid-line checkpoint landing 12 chars into the secret
        //      (so out.log.Length == StdoutOffset, NO trailing newline, NO exit marker yet) and pauses on a gate file.
        //   2. Native capture is caught up to that exact checkpoint offset.
        //   3. ReattachAsync starts, completes prefix replay while out.log ends right at the checkpoint, and enters
        //      AttachAsync (signalled deterministically via AttachNotifyingRunner).
        //   4. Only AFTER prefix replay finished does the live producer append the remaining secret suffix, newline,
        //      post-live line, and exit 0.
        // Assert: zero 6-char fragments of the secret leak into transcript, native records, events, or ResultJson.
        const string secret = "sk-staged-midline-eof-secret-4f8b2c9a6d1e7305";
        var secretHead = secret[..12];
        var secretTail = secret[12..];
        var redactor = new SecretRedactor([secret]);

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", secret);
        var runId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(runId, CancellationToken.None);

        var coordDir = NewSpoolDir();
        var stage1Ready = Path.Combine(coordDir, "stage1.ready");
        var releaseGate = Path.Combine(coordDir, "release.gate");
        const string prefixLine = "prefix-line\n";
        var midLinePrefix = "echoed key=" + secretHead;
        var legacyCheckpointOffset = System.Text.Encoding.UTF8.GetByteCount(prefixLine + midLinePrefix);

        var script =
            $"printf '%s' '{prefixLine}{midLinePrefix}'; " +
            $"touch '{stage1Ready}'; " +
            $"while [ ! -f '{releaseGate}' ]; do sleep 0.05; done; " +
            $"printf '%s\\npost-live-line\\n' '{secretTail}'; exit 0";

        var harness = new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY");
        SandboxHandle handle;
        using (var scope = _fixture.BeginScope())
        {
            var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var svc = scope.Resolve<IAgentRunService>();

            var launched = await runner.LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = ["-c", script], TimeoutSeconds = 60 }, runId.ToString("N"), CancellationToken.None);
            _pidsToKill.Add(launched.ProcessId);
            _spoolDirs.Add(launched.SpoolDirectory);

            var stdoutPath = Path.Combine(launched.SpoolDirectory, "out.log");
            for (var wait = 0; wait < 200 && (!File.Exists(stage1Ready) || !File.Exists(stdoutPath) || new FileInfo(stdoutPath).Length < legacyCheckpointOffset); wait++)
                await Task.Delay(50);

            File.Exists(stage1Ready).ShouldBeTrue("precondition: live producer reached stage 1 pause");
            new FileInfo(stdoutPath).Length.ShouldBe(legacyCheckpointOffset, "precondition: out.log length equals legacy mid-line checkpoint while producer is still alive");
            File.Exists(Path.Combine(launched.SpoolDirectory, "exit")).ShouldBeFalse("precondition: producer is still alive");

            handle = launched with { StdoutOffset = legacyCheckpointOffset, InjectedKeyFingerprint = redactor.Fingerprint };
            await svc.SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);

            // Catch native capture up to legacyCheckpointOffset so liveReplayStartOffset == legacyCheckpointOffset.
            var plane = scope.Resolve<INativeRecordPlane>();
            var pump = await AgentNativeRecordPump.OpenAsync(
                plane,
                new NativeRecordCaptureRequest
                {
                    TeamId = teamId,
                    AgentRunId = runId,
                    HarnessTypeKey = AgentNativeRecordPump.HarnessTypeKeyOf(harness),
                    ModelCallObservationCoverage = AgentNativeRecordPump.ModelCallObservationCoverageOf(harness),
                    RunnerKind = LocalProcessRunner.LocalKind,
                    RunnerLocatorJson = JsonSerializer.Serialize(new { spoolDirectory = launched.SpoolDirectory }, AgentJson.Options),
                    WorkerFenceEpoch = 1,
                    Channel = NativeRecordChannel.Stdout,
                },
                redactor,
                NullLogger.Instance,
                CancellationToken.None);

            var preStream = redactor.CreateFrameStream();
            var preFrames = new List<SandboxOutputFrame>();
            LocalProcessRunner.ReplayFrames(launched.SpoolDirectory, legacyCheckpointOffset, preFrames.Add, CancellationToken.None);
            foreach (var frame in preFrames)
            {
                var redacted = preStream.Redact(frame.Text, frame.IsComplete);
                await pump.CaptureAsync(frame, redacted, harness, CancellationToken.None, parseLine: frame.IsComplete ? null : redacted);
            }
            await pump.FlushAsync(CancellationToken.None);

            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {runId}");
            _reservations[runId] = (await svc.ReserveReattachAsync(runId, CancellationToken.None)).ShouldNotBeNull();
        }

        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using (var scope = _fixture.BeginScope())
        {
            var innerRunner = scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
            var notifyingRunner = new AttachNotifyingRunner(innerRunner);
            var plane = scope.Resolve<INativeRecordPlane>();

            var reattachTask = BuildExecutor(scope, harness, nativeRecords: plane, runners: new SingleRunnerRegistry(notifyingRunner))
                .ReattachAsync(_reservations[runId], bounded.Token);

            // Wait deterministically until prefix replay finished and AttachAsync has started observing at legacyCheckpointOffset.
            var resumedOffset = await notifyingRunner.AttachEntered.WaitAsync(bounded.Token);
            resumedOffset.ShouldBe(legacyCheckpointOffset, "re-attach must resume directly at the legacy mid-line checkpoint");
            new FileInfo(Path.Combine(handle.SpoolDirectory, "out.log")).Length.ShouldBe(legacyCheckpointOffset, "out.log was still exactly at the checkpoint when prefix replay finished");
            File.Exists(Path.Combine(handle.SpoolDirectory, "exit")).ShouldBeFalse("producer was still running when prefix replay finished");

            // Now release the live producer so it appends the second half of the secret + newline + exit 0.
            await File.WriteAllTextAsync(releaseGate, "go", bounded.Token);
            await reattachTask.WaitAsync(bounded.Token);
        }

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var db = scope.Resolve<CodeSpaceDbContext>();
            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, run.Error);

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            var transcript = result.TranscriptArtifactId is { } transcriptId
                ? System.Text.Encoding.UTF8.GetString((await scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>().GetBytesAsync(teamId, transcriptId, CancellationToken.None))!.Bytes)
                : result.Transcript;

            transcript.ShouldContain(SecretRedactor.Placeholder);
            transcript.ShouldContain("post-live-line");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.ShouldContain(e => e.Text == "post-live-line");

            var nativeRecords = await db.WorkflowRunNativeRecord.AsNoTracking()
                .Where(r => r.AgentRunId == runId)
                .OrderBy(r => r.SourceOffsetBytes)
                .ThenBy(r => r.Ordinal)
                .ToListAsync();
            nativeRecords.ShouldNotBeEmpty();
            nativeRecords.ShouldContain(r => (r.InlinePayload ?? "").Contains(SecretRedactor.Placeholder, StringComparison.Ordinal));

            var persistedTexts = new List<string> { transcript, run.ResultJson ?? "" };
            persistedTexts.AddRange(events.Select(e => e.Text ?? ""));
            persistedTexts.AddRange(events.Select(e => e.DataJson ?? ""));
            persistedTexts.AddRange(nativeRecords.Select(r => r.InlinePayload ?? ""));

            foreach (var payload in persistedTexts)
                for (var start = 0; start + 6 <= secret.Length; start++)
                    payload.Contains(secret.Substring(start, 6), StringComparison.Ordinal)
                        .ShouldBeFalse($"no fragment of the split secret ('{secret.Substring(start, 6)}') may leak after live producer resumes past legacy mid-line EOF checkpoint");
        }
    }

    [Theory]
    [InlineData(8 * 1024 * 1024, "")]       // exact 8 MiB JSON without trailing newline (EOF zero-byte completion)
    [InlineData(8 * 1024 * 1024, "\n")]     // exact 8 MiB JSON + LF
    [InlineData(8 * 1024 * 1024, "\r\n")]   // exact 8 MiB JSON + CRLF
    [InlineData(8 * 1024 * 1024 - 1, "\r\n")] // 8 MiB - 1 JSON + CR at chunk boundary, LF in continuation frame
    public async Task Exact_8mib_turn_failed_with_protocol_colliding_secret_matches_across_live_and_reattach_with_exact_provenance(int jsonByteLength, string trailingNewline)
    {
        if (OperatingSystem.IsWindows()) return;

        // Combination boundary regression: a valid Codex turn.failed JSON padded via "pad" right up to the 8 MiB read
        // boundary (with EOF, LF, CRLF, or split CRLF), exit code 0, and workflow secret literally equal to "turn.failed".
        // Both live execution and EOF-checkpoint re-attach must emit Error, conclude Failed, keep exact semantic-event
        // provenance pointing to Frame 1 (the record holding the JSON, not the terminator frame), and redact every
        // persisted artifact (events, offloaded event payload, transcript, native records, ResultJson).
        const int readChunk = 8 * 1024 * 1024;
        const string collidingSecret = "turn.failed";
        const string jsonPrefix = "{\"type\":\"turn.failed\",\"error\":{\"message\":\"provider aborted at turn.failed\"},\"pad\":\"";
        const string jsonSuffix = "\"}";
        var padLength = jsonByteLength - System.Text.Encoding.UTF8.GetByteCount(jsonPrefix) - System.Text.Encoding.UTF8.GetByteCount(jsonSuffix);
        var exactJson = jsonPrefix + new string('p', padLength) + jsonSuffix;
        var spoolBytes = System.Text.Encoding.UTF8.GetBytes(exactJson + trailingNewline);
        System.Text.Encoding.UTF8.GetByteCount(exactJson).ShouldBe(jsonByteLength);

        var payloadDir = NewSpoolDir();
        var payloadPath = Path.Combine(payloadDir, "exact-8mib.json");
        await File.WriteAllBytesAsync(payloadPath, spoolBytes);

        var teamId = await SeedTeamAsync();
        var releasePath = Path.Combine(payloadDir, "release-exact-8mib-eof");
        var hasUnterminatedEof = trailingNewline.Length == 0;
        var harness = new ScriptedCodexHarness(hasUnterminatedEof
            ? $"cat '{payloadPath}'; while [ ! -f '{releasePath}' ]; do sleep 0.01; done; exit 0"
            : $"cat '{payloadPath}'; exit 0");

        // 1. Live execution through ExecuteAsync.
        Guid liveRunId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            liveRunId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = $"live exact 8mib check with {collidingSecret}", Harness = harness.Kind, Model = "gpt-5.4", TimeoutSeconds = 60, WorkflowSecrets = [collidingSecret] },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
        {
            AgentRunExecutor executor;
            AttachNotifyingRunner? notifyingRunner = null;
            if (hasUnterminatedEof)
            {
                var innerRunner = scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
                notifyingRunner = new AttachNotifyingRunner(innerRunner);
                executor = BuildExecutor(scope, harness, nativeRecords: scope.Resolve<INativeRecordPlane>(), sealer: GatedSealer(scope, everyLiveWorkerReadsSealedPayloads: true), runners: new SingleRunnerRegistry(notifyingRunner));
            }
            else
            {
                executor = BuildExecutor(scope, harness, nativeRecords: scope.Resolve<INativeRecordPlane>(), sealer: GatedSealer(scope, everyLiveWorkerReadsSealedPayloads: true));
            }

            var executeTask = executor.ExecuteAsync(liveRunId, CancellationToken.None);
            if (notifyingRunner is not null)
            {
                try
                {
                    var openingFrame = await notifyingRunner.FirstStdoutFrame.WaitAsync(TimeSpan.FromSeconds(30));
                    openingFrame.SourceStartOffsetBytes.ShouldBe(0);
                    openingFrame.SourceEndOffsetBytes.ShouldBe(readChunk);
                    openingFrame.IsComplete.ShouldBeFalse("the live observer must capture the exact 8 MiB bytes while the producer is still held open");
                }
                finally
                {
                    await File.WriteAllTextAsync(releasePath, "go");
                }
            }

            await executeTask;
        }

        // 2. Re-attach execution after the exact same spool was checkpointed at EOF.
        Guid reattachRunId;
        using (var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId))
        {
            reattachRunId = (await scope.Resolve<IAgentRunService>().CreateAsync(
                new AgentTask { Goal = $"reattach exact 8mib check with {collidingSecret}", Harness = harness.Kind, Model = "gpt-5.4", TimeoutSeconds = 60, WorkflowSecrets = [collidingSecret] },
                teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
        }
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(reattachRunId, CancellationToken.None);

        var spoolDir = NewSpoolDir();
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), spoolBytes);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var redactor = new SecretRedactor([collidingSecret]);
        var prePersisted = harness.ParseEvents(exactJson)
            .Select(ev => new AgentEvent
            {
                Kind = ev.Kind,
                Text = redactor.Redact(ev.Text),
                Data = ev.Data is { } d ? JsonDocument.Parse(redactor.Redact(d.GetRawText())).RootElement.Clone() : null,
            })
            .ToList();
        prePersisted.ShouldHaveSingleItem().Kind.ShouldBe(AgentEventKind.Error);

        var reattachHandle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480094,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            StdoutOffset = spoolBytes.Length,
            InjectedKeyFingerprint = redactor.Fingerprint,
        };

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            await svc.AppendEventsAsync(reattachRunId, prePersisted, CancellationToken.None);
            await svc.SetRunnerHandleAsync(reattachRunId, JsonSerializer.Serialize(reattachHandle, AgentJson.Options), CancellationToken.None);
            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {reattachRunId}");
            _reservations[reattachRunId] = (await svc.ReserveReattachAsync(reattachRunId, CancellationToken.None)).ShouldNotBeNull();
        }

        using (var scope = _fixture.BeginScope())
            await BuildExecutor(scope, harness, nativeRecords: scope.Resolve<INativeRecordPlane>(), sealer: GatedSealer(scope, everyLiveWorkerReadsSealedPayloads: true))
                .ReattachAsync(_reservations[reattachRunId], CancellationToken.None);

        // 3. Assert identical Error + Failed verdict, exact provenance onto Frame 1, and full redaction across both paths.
        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var db = scope.Resolve<CodeSpaceDbContext>();
            var artifacts = scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>();

            var liveRun = await svc.GetAsync(liveRunId, CancellationToken.None);
            var reattachRun = await svc.GetAsync(reattachRunId, CancellationToken.None);

            liveRun.Status.ShouldBe(AgentRunStatus.Failed, "live execution must recognize 8 MiB boundary turn.failed as Failed even when turn.failed is a workflow secret");
            reattachRun.Status.ShouldBe(AgentRunStatus.Failed, "re-attach must land on the exact same Failed status");
            liveRun.Error.ShouldBe("provider aborted at ***");
            reattachRun.Error.ShouldBe(liveRun.Error);

            var liveResult = JsonSerializer.Deserialize<AgentRunResult>(liveRun.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            var reattachResult = JsonSerializer.Deserialize<AgentRunResult>(reattachRun.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            liveResult.ExitReason.ShouldBe("harness-reported-failure");
            reattachResult.ExitReason.ShouldBe(liveResult.ExitReason);

            var liveEvents = await svc.GetEventsAsync(liveRunId, teamId, 0, CancellationToken.None);
            var reattachEvents = await svc.GetEventsAsync(reattachRunId, teamId, 0, CancellationToken.None);
            liveEvents.Select(e => (e.Kind, e.Text)).ShouldBe([(AgentEventKind.Error, "provider aborted at ***")]);
            reattachEvents.Select(e => (e.Kind, e.Text)).ShouldBe(liveEvents.Select(e => (e.Kind, e.Text)));

            var liveTranscript = liveResult.TranscriptArtifactId is { } liveTranscriptId
                ? System.Text.Encoding.UTF8.GetString((await artifacts.GetBytesAsync(teamId, liveTranscriptId, CancellationToken.None))!.Bytes)
                : liveResult.Transcript;
            liveTranscript.ShouldContain(SecretRedactor.Placeholder);
            liveTranscript.TrimEnd('\r', '\n').ShouldEndWith("p\"}", Case.Sensitive, "the closing frame must flush the trailing bytes held in carry");

            var liveNative = await db.WorkflowRunNativeRecord.AsNoTracking()
                .Where(r => r.AgentRunId == liveRunId)
                .OrderBy(r => r.Ordinal)
                .ToListAsync();
            liveNative.Count.ShouldBe(2, "an 8 MiB boundary JSON line produces the opening JSON chunk followed by its closing terminator frame");
            liveNative[0].SourceOffsetBytes.ShouldBe(0);
            liveNative[0].SourceEndOffsetBytes.ShouldBe(readChunk);
            liveNative[0].IsFinal.ShouldBeFalse();
            liveNative[0].Normalization.ShouldBe(NativeRecordNormalization.Projected, "Frame 1 holds the JSON and must be normalized directly");
            liveNative[0].Redaction.ShouldBe(NativeRecordRedaction.Masked);

            liveNative[1].SourceOffsetBytes.ShouldBe(readChunk);
            liveNative[1].SourceEndOffsetBytes.ShouldBe(spoolBytes.Length);
            liveNative[1].IsFinal.ShouldBeTrue("the closing frame must finalize the native stream");
            liveNative[1].Normalization.ShouldBe(NativeRecordNormalization.Unrecognized, "the empty/newline terminator frame must not be misattributed the opening JSON's event");

            var liveSemantic = await db.WorkflowRunSemanticEvent.AsNoTracking()
                .Where(e => e.AgentRunId == liveRunId)
                .ToListAsync();
            var errorProjection = liveSemantic.ShouldHaveSingleItem();
            errorProjection.EventType.ShouldBe(AgentNativeRecordPump.EventTypeNamespace + "error");
            errorProjection.ProjectionQuality.ShouldBe(SemanticProjectionQuality.Derived);
            errorProjection.SourceNativeRecordIds.ShouldBe([liveNative[0].Id], "the derived Error projection must cite Frame 1 (holding the JSON), not the terminator frame");

            var persistedPayloads = new List<string> { liveRun.ResultJson ?? "", reattachRun.ResultJson ?? "", liveTranscript, reattachResult.Transcript };
            persistedPayloads.AddRange(liveNative.Select(r => r.InlinePayload ?? ""));
            foreach (var ev in liveEvents.Concat(reattachEvents))
            {
                persistedPayloads.Add(ev.Text ?? "");
                persistedPayloads.Add(ev.DataJson ?? "");
                if (ev.DataArtifactId is { } dataArtifactId)
                    persistedPayloads.Add(System.Text.Encoding.UTF8.GetString((await artifacts.GetBytesAsync(teamId, dataArtifactId, CancellationToken.None))!.Bytes));
            }

            foreach (var payload in persistedPayloads)
                payload.ShouldNotContain(collidingSecret, customMessage: "the protocol-colliding secret must be redacted in all persisted artifacts");
        }
    }

    [Fact]
    public async Task Multi_chunk_split_line_preserves_opening_record_provenance_and_cross_chunk_redaction()
    {
        if (OperatingSystem.IsWindows()) return;

        // Genuine >8 MiB multi-chunk continuation (non-JSON opening chunk + secret straddling the 8 MiB boundary):
        // Both live execution and resumed-tail re-attach must keep Frame 1's own RecordId intact (marking Frame 1
        // Projected and citing Frame 1 in WorkflowRunSemanticEvent.SourceNativeRecordIds) rather than dropping the
        // opening chunk's derived projection, while still redacting the split secret across the chunk boundary.
        const int readChunk = 8 * 1024 * 1024;
        const string secret = "sk-multichunk-provenance-secret-9a4e1c7b2d6f";
        var redactor = new SecretRedactor([secret]);

        var splitLine = new string('x', readChunk - 12) + secret + "\n";
        const string followUpLine = "after-split-line\n";
        var payloadDir = NewSpoolDir();
        var livePayloadPath = Path.Combine(payloadDir, "split-live.log");
        await File.WriteAllBytesAsync(livePayloadPath, System.Text.Encoding.UTF8.GetBytes(splitLine + followUpLine));

        var teamId = await SeedTeamAsync();
        var credId = await SeedModelCredentialAsync(teamId, "scripted-provider", secret);

        // 1. Live execution through ExecuteAsync.
        var liveRunId = await CreateRunWithCredentialAsync(teamId, credId);
        var liveHarness = new ProjectingHarness("scripted-provider", "SCRIPTED_MODEL_KEY", script: $"cat '{livePayloadPath}'; exit 0");
        using (var scope = _fixture.BeginScope())
            await BuildExecutor(scope, liveHarness, nativeRecords: scope.Resolve<INativeRecordPlane>())
                .ExecuteAsync(liveRunId, CancellationToken.None);

        // 2. Resumed tail through ReattachAsync after a clean line-boundary checkpoint ("before-crash\n").
        var reattachRunId = await CreateRunWithCredentialAsync(teamId, credId);
        using (var scope = _fixture.BeginScope())
            await scope.Resolve<IAgentRunService>().MarkRunningAsync(reattachRunId, CancellationToken.None);

        const string preCrashLine = "before-crash\n";
        var checkpointOffset = System.Text.Encoding.UTF8.GetByteCount(preCrashLine);
        var spoolDir = NewSpoolDir();
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), System.Text.Encoding.UTF8.GetBytes(preCrashLine + splitLine + followUpLine));
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var reattachHandle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480095,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            StdoutOffset = checkpointOffset,
            InjectedKeyFingerprint = redactor.Fingerprint,
        };

        using (var scope = _fixture.BeginScope())
        {
            var svc = scope.Resolve<IAgentRunService>();
            var plane = scope.Resolve<INativeRecordPlane>();
            await svc.SetRunnerHandleAsync(reattachRunId, JsonSerializer.Serialize(reattachHandle, AgentJson.Options), CancellationToken.None);

            // Capture the pre-crash line onto the real native plane so ReattachAsync reopens the execution at checkpointOffset.
            var pump = await AgentNativeRecordPump.OpenAsync(
                plane,
                new NativeRecordCaptureRequest
                {
                    TeamId = teamId,
                    AgentRunId = reattachRunId,
                    HarnessTypeKey = AgentNativeRecordPump.HarnessTypeKeyOf(liveHarness),
                    ModelCallObservationCoverage = AgentNativeRecordPump.ModelCallObservationCoverageOf(liveHarness),
                    RunnerKind = LocalProcessRunner.LocalKind,
                    RunnerLocatorJson = JsonSerializer.Serialize(new { spoolDirectory = spoolDir }, AgentJson.Options),
                    WorkerFenceEpoch = 1,
                    Channel = NativeRecordChannel.Stdout,
                },
                redactor,
                NullLogger.Instance,
                CancellationToken.None);

            var preFrames = new List<SandboxOutputFrame>();
            LocalProcessRunner.ReplayFrames(spoolDir, checkpointOffset, preFrames.Add, CancellationToken.None);
            foreach (var frame in preFrames)
            {
                var captured = await pump.CaptureAsync(frame, frame.Text, liveHarness, CancellationToken.None);
                foreach (var ev in captured.Events) pump.Project(captured, ev);
            }
            await pump.FlushAsync(CancellationToken.None);

            await scope.Resolve<CodeSpaceDbContext>().Database.ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = clock_timestamp() - interval '1 hour' WHERE id = {reattachRunId}");
            _reservations[reattachRunId] = (await svc.ReserveReattachAsync(reattachRunId, CancellationToken.None)).ShouldNotBeNull();
        }

        using (var scope = _fixture.BeginScope())
            await BuildExecutor(scope, liveHarness, nativeRecords: scope.Resolve<INativeRecordPlane>())
                .ReattachAsync(_reservations[reattachRunId], CancellationToken.None);

        // 3. Verify opening-chunk provenance and cross-chunk secret redaction for BOTH live and re-attach.
        async Task AssertSplitProvenanceAndRedactionAsync(Guid runId, long splitStartOffset, string label)
        {
            using var scope = _fixture.BeginScope();
            var svc = scope.Resolve<IAgentRunService>();
            var db = scope.Resolve<CodeSpaceDbContext>();
            var artifacts = scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>();

            var run = await svc.GetAsync(runId, CancellationToken.None);
            run.Status.ShouldBe(AgentRunStatus.Succeeded, $"{label}: {run.Error}");

            var nativeRecords = await db.WorkflowRunNativeRecord.AsNoTracking()
                .Where(r => r.AgentRunId == runId)
                .OrderBy(r => r.SourceOffsetBytes)
                .ThenBy(r => r.Ordinal)
                .ToListAsync();
            var openingRecord = nativeRecords.Single(r => r.SourceOffsetBytes == splitStartOffset);
            var continuationRecord = nativeRecords.Single(r => r.SourceOffsetBytes == splitStartOffset + readChunk);

            openingRecord.IsFinal.ShouldBeFalse($"{label}: opening chunk of >8 MiB line is incomplete");
            openingRecord.Normalization.ShouldBe(NativeRecordNormalization.Projected, $"{label}: opening chunk must be normalized immediately, not left Unrecognized");
            continuationRecord.IsFinal.ShouldBeTrue($"{label}: continuation chunk closes the >8 MiB line");
            continuationRecord.Normalization.ShouldBe(NativeRecordNormalization.Projected, $"{label}: continuation chunk must also be normalized");

            var semanticEvents = await db.WorkflowRunSemanticEvent.AsNoTracking()
                .Where(e => e.AgentRunId == runId)
                .ToListAsync();
            semanticEvents.ShouldContain(
                e => e.EventType == AgentNativeRecordPump.EventTypeNamespace + "assistant-message"
                    && e.ProjectionQuality == SemanticProjectionQuality.Derived
                    && e.SourceNativeRecordIds.SequenceEqual(new[] { openingRecord.Id }),
                $"{label}: opening chunk's derived semantic projection must cite Frame 1's RecordId instead of being dropped");
            semanticEvents.ShouldContain(
                e => e.EventType == AgentNativeRecordPump.EventTypeNamespace + "assistant-message"
                    && e.ProjectionQuality == SemanticProjectionQuality.Derived
                    && e.SourceNativeRecordIds.SequenceEqual(new[] { continuationRecord.Id }),
                $"{label}: continuation chunk's derived semantic projection must cite Frame 2's RecordId");

            var result = JsonSerializer.Deserialize<AgentRunResult>(run.ResultJson!, AgentJson.Options).ShouldNotBeNull();
            var transcript = result.TranscriptArtifactId is { } transcriptId
                ? System.Text.Encoding.UTF8.GetString((await artifacts.GetBytesAsync(teamId, transcriptId, CancellationToken.None))!.Bytes)
                : result.Transcript;
            transcript.ShouldContain(SecretRedactor.Placeholder);
            transcript.ShouldContain("after-split-line");

            var events = await svc.GetEventsAsync(runId, teamId, 0, CancellationToken.None);
            events.ShouldContain(e => e.Text == "after-split-line");

            var persistedTexts = new List<string> { transcript, run.ResultJson ?? "" };
            persistedTexts.AddRange(nativeRecords.Select(r => r.InlinePayload ?? ""));
            foreach (var ev in events)
            {
                persistedTexts.Add(ev.Text ?? "");
                persistedTexts.Add(ev.DataJson ?? "");
                if (ev.DataArtifactId is { } dataArtifactId)
                    persistedTexts.Add(System.Text.Encoding.UTF8.GetString((await artifacts.GetBytesAsync(teamId, dataArtifactId, CancellationToken.None))!.Bytes));
            }

            foreach (var payload in persistedTexts)
                for (var start = 0; start + 6 <= secret.Length; start++)
                    payload.Contains(secret.Substring(start, 6), StringComparison.Ordinal)
                        .ShouldBeFalse($"{label}: no fragment of the split secret ('{secret.Substring(start, 6)}') may leak into any persisted artifact");
        }

        await AssertSplitProvenanceAndRedactionAsync(liveRunId, splitStartOffset: 0, label: "live");
        await AssertSplitProvenanceAndRedactionAsync(reattachRunId, splitStartOffset: checkpointOffset, label: "reattach");
    }

    private sealed class SingleRunnerRegistry(ISandboxRunner runner) : ISandboxRunnerRegistry
    {
        public IReadOnlyList<ISandboxRunner> All { get; } = [runner];
        public ISandboxRunner Resolve(string kind) => string.Equals(kind, runner.Kind, StringComparison.Ordinal) ? runner : throw new InvalidOperationException($"Runner '{kind}' is unavailable.");
    }

    private sealed class AttachNotifyingRunner(ISandboxRunner inner) : ISandboxRunner, ISandboxDurableRunner
    {
        private readonly ISandboxDurableRunner _durable = (ISandboxDurableRunner)inner;
        private readonly TaskCompletionSource<long> _attachEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SandboxOutputFrame> _firstStdoutFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<long> AttachEntered => _attachEntered.Task;
        public Task<SandboxOutputFrame> FirstStdoutFrame => _firstStdoutFrame.Task;
        public string Kind => inner.Kind;
        public Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken cancellationToken) => inner.RunAsync(spec, cancellationToken);
        public Task<SandboxHandle> LaunchAsync(SandboxSpec spec, string spoolKey, CancellationToken cancellationToken) => _durable.LaunchAsync(spec, spoolKey, cancellationToken);
        public Task<SandboxProbe> ProbeAsync(SandboxHandle handle, CancellationToken cancellationToken) => _durable.ProbeAsync(handle, cancellationToken);
        public Task<SandboxTerminateResult> TerminateAsync(SandboxHandle handle, CancellationToken cancellationToken) => _durable.TerminateAsync(handle, cancellationToken);

        public Task<SandboxResult> AttachAsync(SandboxHandle handle, Func<SandboxOutputFrame, CancellationToken, Task> onStdoutFrame, CancellationToken cancellationToken, Func<long, CancellationToken, Task>? onCheckpoint = null)
        {
            _attachEntered.TrySetResult(handle.StdoutOffset);
            return _durable.AttachAsync(handle, async (frame, token) =>
            {
                _firstStdoutFrame.TrySetResult(frame);
                await onStdoutFrame(frame, token).ConfigureAwait(false);
            }, cancellationToken, onCheckpoint);
        }
    }

    /// <summary>Runs a scripted shell command while delegating event parsing, run-fact keys, and result folding to the real <see cref="CodexHarness"/>.</summary>
    private sealed class ScriptedCodexHarness(string script) : IAgentHarness, IAgentHarnessRunFactKeys
    {
        private readonly CodexHarness _codex = new();

        public string Kind => _codex.Kind;
        public string Version => _codex.Version;
        public IReadOnlyList<string> Models => _codex.Models;
        public AgentRunFactKeys RunFactKeys => _codex.RunFactKeys;

        public SandboxSpec BuildInvocation(AgentTask task) =>
            new() { Command = "/bin/sh", Args = ["-c", script], WorkingDirectory = task.WorkspaceDirectory, TimeoutSeconds = task.TimeoutSeconds };

        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine) => _codex.ParseEvents(rawLine);
        public IAgentEventFolder CreateFolder() => _codex.CreateFolder();
    }

    private sealed class TagExtractingScriptedHarness : IAgentHarness
    {
        public string Kind => "scripted";
        public string Version => "test";
        public IReadOnlyList<string> Models { get; } = new[] { "test-model" };

        public SandboxSpec BuildInvocation(AgentTask task) =>
            new() { Command = "/bin/sh", Args = new[] { "-c", "true" }, WorkingDirectory = task.WorkspaceDirectory, TimeoutSeconds = task.TimeoutSeconds };

        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) return Array.Empty<AgentEvent>();
            var dash = trimmed.IndexOf('-', 5);
            var tag = dash > 0 ? trimmed[..dash] : trimmed;
            return new[] { new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = tag } };
        }

        public IAgentEventFolder CreateFolder() => ScriptedFolders.Result();
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────

    private async Task LaunchAliveSupervisorAsync(Guid runId)
    {
        // A real detached supervisor that stays alive (sleeping) → ProbeAsync sees Running → the re-attach branch.
        var spec = new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "echo started; sleep 60" }, TimeoutSeconds = 300 };

        using var scope = _fixture.BeginScope();
        var runner = (ISandboxDurableRunner)scope.Resolve<ISandboxRunnerRegistry>().Resolve(LocalProcessRunner.LocalKind);
        var handle = await runner.LaunchAsync(spec, runId.ToString("N"), CancellationToken.None);

        _pidsToKill.Add(handle.ProcessId);
        _spoolDirs.Add(handle.SpoolDirectory);
        await scope.Resolve<IAgentRunService>().SetRunnerHandleAsync(runId, JsonSerializer.Serialize(handle, AgentJson.Options), CancellationToken.None);
    }

    private async Task LapseLeaseAsync(Guid runId)
    {
        using var scope = _fixture.BeginScope();
        await scope.Resolve<CodeSpaceDbContext>().Database
            .ExecuteSqlInterpolatedAsync($"UPDATE agent_run SET lease_expires_at = {DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE id = {runId}");
    }

    private async Task ReattachAsync(Guid runId, IAgentHarness harness, IAgentRunLogCaptureBridge? logCapture = null, CodeSpace.Core.Services.Agents.Credentials.IModelCredentialBroker? credentialBroker = null, WorkflowSensitivePayloadSealer? sealer = null)
    {
        using var scope = _fixture.BeginScope();
        await BuildExecutor(scope, harness, logCapture, credentialBroker: credentialBroker, sealer: sealer).ReattachAsync(_reservations[runId], CancellationToken.None);
    }

    private static AgentRunExecutor BuildExecutor(ILifetimeScope scope, IAgentHarness harness, IAgentRunLogCaptureBridge? logCapture = null, IAgentRunService? runs = null, CodeSpace.Core.Services.Agents.Credentials.IModelCredentialBroker? credentialBroker = null, WorkflowSensitivePayloadSealer? sealer = null, INativeRecordPlane? nativeRecords = null, ISandboxRunnerRegistry? runners = null)
    {
        return new AgentRunExecutor(
            runs ?? scope.Resolve<IAgentRunService>(),
            new AgentHarnessRegistry(new[] { harness }),
            new HarnessModelReconciler(new AgentHarnessRegistry(new[] { harness }), scope.Resolve<IModelPoolSelector>(), scope.Resolve<CodeSpaceDbContext>()),
            runners ?? scope.Resolve<ISandboxRunnerRegistry>(),
            scope.Resolve<IAgentWorkspaceResolver>(),
            scope.Resolve<IModelCredentialResolver>(),
            scope.Resolve<IWorkspaceProviderRegistry>(),
            scope.Resolve<IAgentRunCompletionNotifier>(),
            scope.Resolve<IServiceScopeFactory>(),
            scope.Resolve<CodeSpaceDbContext>(),
            scope.Resolve<CodeSpace.Core.Services.Review.IStructuredCritic>(),
            scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactOffloader>(),
            scope.Resolve<CodeSpace.Core.Services.Workflows.Artifacts.IArtifactStore>(),
            scope.Resolve<CodeSpace.Core.Services.Agents.Publish.IPublishManifestStore>(), scope.Resolve<CodeSpace.Core.Services.Agents.Publish.IArtifactManifestStore>(), scope.Resolve<CodeSpace.Core.Services.Agents.Capture.ICaptureIntentService>(),
            scope.Resolve<IEnumerable<CodeSpace.Core.Services.Agents.Publish.IPublishGuard>>(),
            NullLogger<AgentRunExecutor>.Instance,
            logCapture,
            nativeRecords: nativeRecords,
            credentialBroker: credentialBroker,
            logs: scope.Resolve<CodeSpace.Core.Services.Agents.AgentRunLogging.IAgentRunLogService>(),
            sealer: sealer);
    }

    /// <summary>The production sealer over the fixture's Data Protection keys, with the fleet gate's answer fixed — the one a worker would read off a fleet with (false) or without (true) a previous-version worker in it.</summary>
    private static WorkflowSensitivePayloadSealer GatedSealer(ILifetimeScope scope, bool everyLiveWorkerReadsSealedPayloads) => new(scope.Resolve<IWorkflowSensitivePayloadProtector>(), new FixedFleetGate(everyLiveWorkerReadsSealedPayloads));

    private sealed class FixedFleetGate(bool supported) : IFleetCapabilities
    {
        public bool AllWorkersSupport(string capability) => supported;
        public bool AnyWorkerSupports(string capability) => supported;
    }

    private sealed class RecordingLogCaptureBridge : IAgentRunLogCaptureBridge
    {
        public List<AgentRunLogCaptureOpenRequest> OpenRequests { get; } = [];
        public List<(Guid TeamId, Guid AgentRunId, long WorkerFenceEpoch)> Completions { get; } = [];

        public Task<IAgentRunLogCaptureSession> OpenAsync(AgentRunLogCaptureOpenRequest request, CancellationToken cancellationToken)
        {
            OpenRequests.Add(request);
            return Task.FromResult<IAgentRunLogCaptureSession>(new Session(request.Handle));
        }

        public Task RecordGapAsync(AgentRunLogCaptureGapRequest request, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CompleteRunAsync(Guid teamId, Guid agentRunId, long workerFenceEpoch, CancellationToken cancellationToken)
        {
            Completions.Add((teamId, agentRunId, workerFenceEpoch));
            return Task.CompletedTask;
        }

        private sealed class Session(SandboxHandle handle) : IAgentRunLogCaptureSession
        {
            public SandboxHandle Handle { get; } = handle;
            public Task<SandboxResult> ObserveAsync(Func<SandboxHandle, CancellationToken, Task<SandboxResult>> observer, CancellationToken cancellationToken) => observer(Handle, cancellationToken);
        }
    }

    private string NewSpoolDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cs-reattach-spool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _spoolDirs.Add(dir);
        return dir;
    }

    private async Task<Guid> CreateScriptedRunAsync(Guid teamId)
    {
        using var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId);
        var run = await scope.Resolve<IAgentRunService>().CreateAsync(
            new AgentTask { Goal = "scripted", Harness = "scripted", Model = "test-model", TimeoutSeconds = 1800 },
            teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None);
        return run.Id;
    }

    private async Task<Guid> CreateRunWithCredentialAsync(Guid teamId, Guid modelCredentialId)
    {
        using var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId);
        var run = await scope.Resolve<IAgentRunService>().CreateAsync(
            new AgentTask { Goal = "scripted", Harness = "scripted-projector", Model = "test-model", ModelCredentialId = modelCredentialId },
            teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None);
        return run.Id;
    }

    /// <summary>An auto run (no pinned model) whose goal embeds a workflow secret, staged the way a workflow's agent.run stages it: named, so the store seals it.</summary>
    private async Task<Guid> CreateSealedAutoRunAsync(Guid teamId, Guid modelCredentialId, string secret)
    {
        using var scope = await WorkflowsTestSeed.BeginSeedOperatorScopeAsync(_fixture, teamId);
        var task = new AgentTask { Goal = $"Deploy with {secret}", Harness = "scripted-projector", Model = null, ModelCredentialId = modelCredentialId, TimeoutSeconds = 1800, WorkflowSecrets = [secret] };

        return (await scope.Resolve<IAgentRunService>().CreateAsync(task, teamId, null, null, iterationKey: "", cancellationToken: CancellationToken.None)).Id;
    }

    private async Task SeedDefaultModelAsync(Guid modelCredentialId, string modelId)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        db.ModelCredentialModel.Add(new ModelCredentialModel { Id = Guid.NewGuid(), ModelCredentialId = modelCredentialId, ModelId = modelId, IsDefault = true, Enabled = true });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedModelCredentialAsync(Guid teamId, string provider, string plaintextKey)
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();

        var id = Guid.NewGuid();
        db.ModelCredential.Add(new ModelCredential
        {
            Id = id,
            TeamId = teamId,
            Provider = provider,
            DisplayName = "test cred",
            EncryptedApiKey = scope.Resolve<IPayloadEncryptor>().Encrypt(plaintextKey),
            Status = CredentialStatus.Active,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedTeamAsync()
    {
        using var scope = _fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();

        var userId = Guid.NewGuid();
        db.User.Add(new User { Id = userId, Email = $"agent-{userId:N}@test.local", Name = $"agent-{userId:N}" });

        var teamId = Guid.NewGuid();
        db.Team.Add(new Team { Id = teamId, Slug = $"agent-{teamId:N}", Name = "Agent Team", Kind = TeamKind.Workspace });
        db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = teamId, UserId = userId, Role = TeamRole.Owner });

        await db.SaveChangesAsync();
        return teamId;
    }

    public void Dispose()
    {
        foreach (var pid in _pidsToKill)
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* best-effort */ }

        foreach (var dir in _spoolDirs)
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>CLI-less harness whose ParseEvent wraps each stdout line as an assistant message — for re-attach, only ParseEvent + BuildResult are exercised (no launch).</summary>
    private sealed class ScriptedHarness(string script = "true") : IAgentHarness
    {
        public string Kind => "scripted";
        public string Version => "test";
        public IReadOnlyList<string> Models { get; } = new[] { "test-model" };

        public string? ObservedWorkspace { get; private set; }
        public SandboxSpec BuildInvocation(AgentTask task)
        {
            ObservedWorkspace = task.WorkspaceDirectory;
            return new() { Command = "/bin/sh", Args = ["-c", script], WorkingDirectory = task.WorkspaceDirectory, TimeoutSeconds = task.TimeoutSeconds };
        }

        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine) =>
            string.IsNullOrWhiteSpace(rawLine) ? Array.Empty<AgentEvent>() : new[] { new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = rawLine.Trim() } };

        // Via ScriptedFolders so AgentFolderDoubleFidelityTests actually measures this double. Note the behaviour
        // change that came with it: a non-zero exit now also reports the facts the fold established, where before it
        // reported only the exit code.
        public IAgentEventFolder CreateFolder() => ScriptedFolders.Result();
    }

    /// <summary>A scripted harness that also projects a model credential — so ReattachAsync can RE-RESOLVE the credential (via this projector's provider) purely to rebuild the redactor for the resumed tail.</summary>
    private sealed class ProjectingHarness : IAgentHarness, IModelCredentialProjector
    {
        private readonly string _provider;
        private readonly string _envVar;
        private readonly int _maxLineChars;
        private readonly string _script;

        /// <param name="maxLineChars">A longer line becomes no event, as a production CLI parser drops a line it cannot parse.</param>
        /// <param name="script">What the launched agent runs — only a test that launches through this harness needs more than <c>true</c>.</param>
        public ProjectingHarness(string provider, string envVar, int maxLineChars = int.MaxValue, string script = "true")
        {
            _provider = provider;
            _envVar = envVar;
            _maxLineChars = maxLineChars;
            _script = script;
        }

        public string Kind => "scripted-projector";
        public string Version => "test";
        public IReadOnlyList<string> Models { get; } = new[] { "test-model" };

        public SandboxSpec BuildInvocation(AgentTask task) => new() { Command = "/bin/sh", Args = new[] { "-c", _script }, Environment = task.Environment, TimeoutSeconds = task.TimeoutSeconds };

        public IReadOnlyList<AgentEvent> ParseEvents(string rawLine)
        {
            var line = rawLine.Trim();
            return line.Length == 0 || line.Length > _maxLineChars ? Array.Empty<AgentEvent>() : new[] { new AgentEvent { Kind = AgentEventKind.AssistantMessage, Text = line, Data = JsonSerializer.SerializeToElement(new { line }) } };
        }

        // Via ScriptedFolders, as above. Its exit reason on a non-zero exit becomes "non-zero-exit" rather than
        // "completed" — the shared shape's answer, and the honest one.
        public IAgentEventFolder CreateFolder() => ScriptedFolders.Result();

        public IReadOnlyList<string> SupportedProviders => new[] { _provider };

        public IReadOnlyDictionary<string, string> ProjectToEnv(ResolvedModelCredential credential) =>
            new Dictionary<string, string> { [_envVar] = credential.ApiKey ?? "" };
    }
}
