using CodeSpace.Core.Settings;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using CodeSpace.Core.Services.Agents;
using CodeSpace.Core.Services.Agents.AgentRunLogging;
using CodeSpace.Core.Services.Agents.Mcp;
using CodeSpace.Core.Services.Agents.Sandbox;
using CodeSpace.Core.Services.Agents.Sandbox.Isolation;
using CodeSpace.Core.Services.Agents.Harnesses.Claude;
using CodeSpace.Core.Services.Agents.Harnesses.Codex;
using CodeSpace.Core.Services.Agents.Sandbox.Runners;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.NativeLaunch;
using Shouldly;

namespace CodeSpace.UnitTests.Workflows;

/// <summary>
/// The DURABLE half of <see cref="LocalProcessRunner"/> (<see cref="ISandboxDurableRunner"/>) against REAL
/// OS processes: launch under the /bin/sh spool supervisor, tail the spool, complete by the exit marker.
/// The defining behaviours are (a) cancelling the attach stops observing WITHOUT killing the process — the
/// hinge that lets a restarted backend recover the run — and (b) a fresh attach to an already-exited run
/// still recovers its full output from the spool. POSIX-only (the supervisor is /bin/sh), so each test
/// skips on Windows (Rule 12.1). Spool dirs are GUID-keyed + cleaned up (Rule 12.2/12.3).
/// </summary>
[Trait("Category", "Unit")]
[Collection("LocalProcessIdleWatchdog")]
public sealed class LocalProcessDurableRunnerTests : IDisposable
{
    private readonly LocalProcessRunner _runner = new();
    private readonly List<string> _spoolDirs = new();

    private async Task<SandboxHandle> LaunchAsync(SandboxSpec spec, CancellationToken ct = default)
    {
        var handle = await _runner.LaunchAsync(spec, Guid.NewGuid().ToString("N"), ct);
        _spoolDirs.Add(handle.SpoolDirectory);
        return handle;
    }

    private async Task<(SandboxResult Result, List<string> Lines)> AttachCollectAsync(SandboxHandle handle, CancellationToken ct = default)
    {
        var lines = new List<string>();
        var result = await _runner.AttachAsync(handle, (frame, _) => { lines.Add(frame.Text.Trim()); return Task.CompletedTask; }, ct);
        return (result, lines);
    }

    /// <summary>The prompt a PR-review goal actually carried was ~156 KB — past the 131071-byte argv ceiling, and past any pipe buffer.</summary>
    private static readonly string LargeStandardInput = string.Join('\n', Enumerable.Range(0, 6000).Select(i => $"line {i:D5} — 審查這一行 🚀 {new string('x', 40)}")) + "\n";

    [Fact]
    public async Task A_durable_child_reads_its_standard_input_byte_for_byte()
    {
        if (OperatingSystem.IsWindows()) return;

        var (result, lines) = await AttachCollectAsync(await LaunchAsync(ContractSpecs.EchoStdin(LargeStandardInput)));

        result.Status.ShouldBe(SandboxStatus.Success);
        (string.Join('\n', lines) + "\n").ShouldBe(LargeStandardInput, customMessage: "what the CHILD read is the assertion — not what the runner wrote");
    }

    [Fact]
    public async Task A_durable_child_without_standard_input_reads_EOF_at_once()
    {
        // The guarantee the /dev/null redirect has always given, now expressed as behaviour rather than as a string in
        // the script: with nothing spooled, a stdin reader ends immediately instead of waiting on an inherited stdin.
        if (OperatingSystem.IsWindows()) return;

        var (result, lines) = await AttachCollectAsync(await LaunchAsync(ContractSpecs.EchoStdin(null) with { Args = ["-c", "cat; printf 'done\\n'"], TimeoutSeconds = 20 }));

        result.Status.ShouldBe(SandboxStatus.Success, "a stdin reader with no StandardInput must get EOF, never the worker's stdin");
        lines.ShouldBe(new[] { "done" });
    }

    [Fact]
    public async Task A_CSP_IN_in_the_spec_environment_cannot_choose_the_agent_stdin()
    {
        // The supervisor opens CSP_IN on the HOST, outside bwrap. If a spec's own environment could set it, the agent
        // would read any host file as its stdin — a confinement bypass the other CSP_* paths never had, because the
        // runner always overwrites them. So must this one, including when the spec carries no StandardInput.
        if (OperatingSystem.IsWindows()) return;
        var planted = Path.Combine(Path.GetTempPath(), "cs-planted-stdin-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(planted, "host-secret\n");

        try
        {
            var spec = ContractSpecs.EchoStdin(null) with { Args = ["-c", "cat; printf 'end\\n'"], Environment = new Dictionary<string, string> { ["CSP_IN"] = planted } };

            var (result, lines) = await AttachCollectAsync(await LaunchAsync(spec));

            result.Status.ShouldBe(SandboxStatus.Success);
            lines.ShouldNotContain("host-secret", customMessage: "a spec-supplied CSP_IN reached the host-side redirect");
            lines.ShouldHaveSingleItem().ShouldBe("end");
        }
        finally { File.Delete(planted); }
    }

    [Fact]
    public async Task The_spooled_standard_input_is_owner_only_and_never_named_to_the_child()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.EchoStdin("the prompt") with { Args = ["-c", "cat >/dev/null; printf '%s\\n' \"${CSP_IN-unset}\""] });
        var (_, lines) = await AttachCollectAsync(handle);

        lines.ShouldHaveSingleItem().ShouldBe("unset", customMessage: "the host path of the spooled prompt must not leak into the agent's environment");
        File.GetUnixFileMode(Path.Combine(handle.SpoolDirectory, LocalProcessRunner.StdinFile)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            "the spooled prompt can carry a repository's source — it is owner-only from the moment it exists");
    }

    [Fact]
    public async Task Launches_a_supervised_process_and_records_a_handle()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.Print("hi"));

        handle.Kind.ShouldBe("local");
        handle.ProcessId.ShouldBeGreaterThan(0);
        Directory.Exists(handle.SpoolDirectory).ShouldBeTrue("the spool directory is created at launch");
        handle.Deadline.ShouldBeGreaterThan(DateTimeOffset.UtcNow, "the wall-clock deadline is in the future");
    }

    [Fact]
    public async Task Probe_treats_a_recycled_pid_as_gone_when_the_recorded_start_time_no_longer_matches()
    {
        if (OperatingSystem.IsWindows()) return;

        // The PID-reuse guard: across a restart the OS can hand our old pid to an unrelated process. A handle
        // bearing that pid but a start time that no longer matches the live process is NOT our run.
        var handle = LegacyProbeProjection(await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 }));
        handle.ProcessStartTimeUtc.ShouldNotBeNull();

        (await _runner.ProbeAsync(handle, default)).State.ShouldBe(SandboxRunState.Running, "the live supervisor with its matching start time probes Running");

        var recycled = handle with { ProcessStartTimeUtc = handle.ProcessStartTimeUtc!.Value.AddMinutes(-30) };
        (await _runner.ProbeAsync(recycled, default)).State.ShouldBe(SandboxRunState.Gone, "the same pid with a mismatched recorded start time is a recycled pid, not our run");

        KillTree(handle.ProcessId);
    }

    [Fact]
    public async Task An_older_handle_without_a_recorded_start_time_still_probes_running()
    {
        if (OperatingSystem.IsWindows()) return;

        // Back-compat: a handle persisted before the PID-reuse guard existed has no start time → the guard is
        // skipped and liveness alone decides, so an in-flight run from an older backend is never wrongly abandoned.
        var handle = LegacyProbeProjection(await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 })) with { ProcessStartTimeUtc = null };

        (await _runner.ProbeAsync(handle, default)).State.ShouldBe(SandboxRunState.Running);

        KillTree(handle.ProcessId);
    }

    [Fact]
    public async Task Attach_streams_lines_in_order_then_completes_success_with_an_exit_marker()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.MultiLine("alpha", "beta", "gamma"));

        var (result, lines) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldBe("", "stdout is delivered live via the callback, not accumulated");
        lines.ShouldBe(new[] { "alpha", "beta", "gamma" });
        File.ReadAllText(Path.Combine(handle.SpoolDirectory, "exit")).Trim().ShouldBe("0", "the supervisor records the exit code in the marker");
    }

    [Fact]
    public async Task Nonzero_exit_completes_failed_with_the_code()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.PrintThenExit("partial", 2));

        var (result, lines) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Failed, Why(handle, result));
        result.ExitCode.ShouldBe(2);
        lines.ShouldContain("partial", "what the process printed before exiting is still observed");
    }

    [Fact]
    public async Task Stderr_is_captured_from_the_spool_with_no_stdout_lines()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.PrintToStderr("err-on-spool"));

        var (result, lines) = await AttachCollectAsync(handle);

        result.Stderr.ShouldContain("err-on-spool");
        lines.ShouldBeEmpty();
    }

    /// <summary>A run whose whole output is diagnostics — built here rather than through the shared cross-platform builders, because the tests below are POSIX-guarded and need a shell loop those builders do not express.</summary>
    private static SandboxSpec Diagnostics(string script) => new() { Command = "/bin/sh", Args = new[] { "-c", script }, TimeoutSeconds = 30 };

    /// <summary>Drain a source under the given budget, collecting what it delivers. The byte budget defaults past any fixture here, so a test that does not name one is testing the line budget alone.</summary>
    private async Task<(IReadOnlyList<SandboxDiagnosticLine> Delivered, long Advanced)> DrainAsync(SandboxHandle handle, long fromOffset, int maxLines, int maxBytes = 64 * 1024 * 1024)
    {
        var delivered = new List<SandboxDiagnosticLine>();
        var budget = new SandboxDiagnosticBudget { MaxLines = maxLines, MaxBytes = maxBytes };
        var advanced = await ((ISandboxDurableDiagnosticSource)_runner).DrainDiagnosticsAsync(handle, fromOffset, budget, (line, _) => { delivered.Add(line); return Task.CompletedTask; }, CancellationToken.None);

        return (delivered, advanced);
    }

    /// <summary>Just the text of what a drain delivered, for the cases whose subject is the lines and not their completeness.</summary>
    private static IReadOnlyList<string> Texts(IReadOnlyList<SandboxDiagnosticLine> delivered) => delivered.Select(line => line.Text).ToArray();

    /// <summary>
    /// The diagnostic sibling: the spooled stderr delivered LINE BY LINE. This is what makes a harness's own
    /// diagnostics durable — they used to be read whole into one string on every terminal path and then dropped on the
    /// floor by the executor's mapping, so they survived only as long as the spool did.
    /// </summary>
    [Fact]
    public async Task Diagnostics_are_delivered_line_by_line_from_the_spool()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(Diagnostics("printf 'warn one\\nwarn two\\n' >&2"));
        await AttachCollectAsync(handle);

        var (delivered, advanced) = await DrainAsync(handle, 0, maxLines: 64);

        Texts(delivered).ShouldBe(new[] { "warn one", "warn two" });
        delivered.ShouldAllBe(line => line.IsComplete, "the source terminated both, so neither is a cut the caller has to record as half a frame");
        advanced.ShouldBe(new FileInfo(Path.Combine(handle.SpoolDirectory, "err.log")).Length,
            customMessage: "the drain answers where the next one resumes, so a second drain of the same process delivers nothing rather than everything again");

        var second = await DrainAsync(handle, advanced, maxLines: 64);

        second.Advanced.ShouldBe(advanced);
        second.Delivered.ShouldBeEmpty();
    }

    /// <summary>
    /// The drain is BOUNDED by the caller's budget, and the bound is what keeps a round's completion path a constant
    /// rather than a function of how much stderr the run produced. A hundred-megabyte <c>set -x</c> trace must not be
    /// able to hold a computed-but-unmapped result behind a row-per-line write.
    ///
    /// <para>An exhausted budget is a POSITION, not a loss: the answered offset is where the next drain resumes, and
    /// resuming there delivers exactly the lines the first one stopped short of.</para>
    /// </summary>
    [Fact]
    public async Task The_drain_stops_at_the_callers_budget_and_answers_where_to_resume()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(Diagnostics("i=0; while [ $i -lt 12 ]; do printf 'warn %d\\n' $i >&2; i=$((i+1)); done"));
        await AttachCollectAsync(handle);

        var (first, advanced) = await DrainAsync(handle, 0, maxLines: 5);

        Texts(first).ShouldBe(new[] { "warn 0", "warn 1", "warn 2", "warn 3", "warn 4" },
            customMessage: "the budget is a hard stop, not a hint: without it one line of stderr is one durable row and the drain is as long as the run was chatty");
        advanced.ShouldBe(first.Sum(line => line.Text.Length + 1),
            customMessage: "the answered offset must cover exactly the lines delivered — over-claiming it silently drops the remainder, under-claiming it re-delivers a line the caller already recorded");

        var (rest, _) = await DrainAsync(handle, advanced, maxLines: 64);

        Texts(rest).ShouldBe(Enumerable.Range(5, 7).Select(index => $"warn {index}").ToArray(),
            customMessage: "an exhausted budget parks the remainder at a resumable position rather than losing it");
    }

    /// <summary>
    /// A line longer than one read pass must never be delivered as two. The reader works in
    /// <c>MaxReadChunk</c>-bounded passes, so a line straddling that boundary would otherwise be cut at an arbitrary
    /// byte — two records for one diagnostic, each side of the cut opening or closing on a half-decoded character.
    ///
    /// <para>Written straight into the spool rather than produced by a shell loop: what is under test is the READER's
    /// chunking, and 24 MiB through a pipe would buy nothing but seconds.</para>
    /// </summary>
    [Fact]
    public async Task A_line_straddling_a_read_chunk_is_delivered_whole()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(Diagnostics("printf 'placeholder\\n' >&2"));
        await AttachCollectAsync(handle);

        // Three 5 MiB lines: the second one spans the 8 MiB chunk boundary, and the third starts past it.
        var written = Enumerable.Range(0, 3).Select(index => new string((char)('a' + index), 5 * 1024 * 1024)).ToArray();
        await File.WriteAllTextAsync(Path.Combine(handle.SpoolDirectory, "err.log"), string.Join('\n', written) + "\n");

        var (delivered, advanced) = await DrainAsync(handle, 0, maxLines: 64);

        Texts(delivered).ShouldBe(written, customMessage: "a line cut at the read-chunk boundary arrives as two records, and the split is a raw byte cut");
        delivered.ShouldAllBe(line => line.IsComplete, "every one of these IS terminated in the source — a straddling line is rejoined by the reader, not reported as a cut");
        advanced.ShouldBe(new FileInfo(Path.Combine(handle.SpoolDirectory, "err.log")).Length);
    }

    /// <summary>
    /// The pure boundary rule the chunked reader turns on, pinned directly because its hard cases need megabytes to
    /// reach through the file: a pass that does not reach the end of the source stops at its LAST newline, and one that
    /// holds no newline at all consumes the pass ANYWAY and reports that it did not end a line.
    ///
    /// <para>That last row is the one that matters. Consuming nothing there is not a delay, it is a permanent stop: the
    /// pass can never hold a newline however often it is retried, so the drain answers the same offset, its caller
    /// reads that as a finished stream, and every diagnostic after one over-long line is unreachable while the run
    /// records a clean drain.</para>
    /// </summary>
    [Theory]
    [InlineData("one\ntwo\nthree", 999, false, 8, true)]
    [InlineData("one\ntwo\nthree", 999, true, 13, true)]
    [InlineData("one\ntwo\nthree", 2, false, 8, true)]
    [InlineData("one\ntwo\nthree", 1, false, 4, true)]
    [InlineData("no newline here", 999, true, 15, true)]
    // A line no pass can terminate: the pass is consumed, and the caller is told it holds part of a line.
    [InlineData("no newline here", 999, false, 15, false)]
    public void A_read_pass_consumes_only_whole_lines_unless_it_reaches_the_end(string text, int maxLines, bool reachesEnd, int expectedBytes, bool expectedEndsLine)
    {
        var buffer = Encoding.UTF8.GetBytes(text);

        var (bytes, endsLine) = LocalProcessRunner.DiagnosticBoundary(buffer, buffer.Length, maxLines, reachesEnd);

        bytes.ShouldBe(expectedBytes,
            customMessage: "a pass that consumes past its last newline while the source continues hands the caller half a line, and one that consumes NOTHING ends the drain at that byte for good");
        endsLine.ShouldBe(expectedEndsLine,
            customMessage: "a cut reported as a whole line becomes two durable diagnostics where the harness wrote one");
    }

    /// <summary>
    /// Where a FORCED cut lands, decided in bytes, so the one case that cannot stop at a newline still cannot open or
    /// close on half a character. The mirror of <see cref="LocalProcessRunner.TailStart"/> at the other end of a buffer,
    /// and pinned the same way — reaching it through a real spool costs megabytes for a question about three bytes.
    ///
    /// <para>The rule is deliberately conservative: it also defers a character that ENDS exactly at the cut, because
    /// telling that from a truncated one costs a length table for three bytes the next pass reads anyway. What it may
    /// never do is answer zero, which is why the all-continuation row is here — a binary blob on a diagnostic stream
    /// has no boundary to find, and a reader that stopped there would strand the rest of the file.</para>
    /// </summary>
    [Theory]
    // Ends on ASCII — nothing to defer.
    [InlineData(new byte[] { 0x61, 0x62 }, 2)]
    [InlineData(new byte[] { 0xe2, 0x98, 0x83, 0x61 }, 4)]
    // Ends inside a 3-byte sequence: back off its continuation bytes and its lead byte.
    [InlineData(new byte[] { 0x61, 0xe2, 0x98 }, 1)]
    [InlineData(new byte[] { 0x61, 0xe2 }, 1)]
    // Ends ON a whole character: deferred to the next pass rather than measured.
    [InlineData(new byte[] { 0x61, 0xe2, 0x98, 0x83 }, 1)]
    // No boundary anywhere: take the pass rather than nothing, because progress is the point.
    [InlineData(new byte[] { 0x83, 0x98 }, 2)]
    public void A_forced_cut_lands_on_a_character_boundary_and_never_on_nothing(byte[] pass, int expected)
    {
        var end = LocalProcessRunner.WholeCharacters(pass, pass.Length);

        end.ShouldBe(expected);
        end.ShouldBeGreaterThan(0,
            customMessage: "a forced cut of zero bytes is the dead stop this method exists to prevent");
    }

    /// <summary>
    /// The defect this closes, end to end: ONE diagnostic longer than a read pass used to end the drain at that byte
    /// permanently and silently — the reader answered the same offset, the drain read that as a finished stream, and
    /// every line after it was lost while the run recorded a clean finish. A harness dumping a stack, a payload or a
    /// minified blob is exactly that input.
    ///
    /// <para>What the over-long line becomes is a deliberate choice: a frame the reader says it CUT, plus its
    /// continuation. Splicing it silently into two complete-looking lines would put two diagnostics into the durable
    /// stream where the harness wrote one.</para>
    ///
    /// <para>Written straight into the spool rather than produced by a shell loop, for the same reason the straddling
    /// fixture above is: what is under test is the READER.</para>
    /// </summary>
    [Fact]
    public async Task A_line_longer_than_a_read_pass_is_cut_forward_rather_than_ending_the_drain()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(Diagnostics("printf 'placeholder\\n' >&2"));
        await AttachCollectAsync(handle);

        // 9 MiB with no line break anywhere in it — longer than the 8 MiB read pass, so no pass can terminate it.
        var overlong = new string('x', 9 * 1024 * 1024);
        await File.WriteAllTextAsync(Path.Combine(handle.SpoolDirectory, "err.log"), overlong + "\nafter-the-long-line\n");

        var (delivered, advanced) = await DrainAsync(handle, 0, maxLines: 64);

        Texts(delivered).ShouldContain("after-the-long-line",
            customMessage: $"the drain delivered {delivered.Count} lines and never reached the diagnostic AFTER the over-long one: it stopped at that byte, and because a stopped drain answers the offset it started from, its caller reads the strand as a finished stream");
        advanced.ShouldBe(new FileInfo(Path.Combine(handle.SpoolDirectory, "err.log")).Length,
            customMessage: "an offset short of the source is a drain that parked without a budget saying so");

        delivered[0].IsComplete.ShouldBeFalse(
            customMessage: "the first piece is half a line, and a caller recording it as whole writes a diagnostic the harness never produced");
        delivered[1].IsComplete.ShouldBeTrue(
            customMessage: "the remainder IS terminated in the source, so it completes the frame the cut opened");
        string.Concat(delivered[0].Text, delivered[1].Text).ShouldBe(overlong,
            customMessage: "the two pieces must rejoin into exactly what the harness wrote, with nothing dropped or doubled at the cut");
    }

    /// <summary>
    /// The BYTE half of the drain's budget. A line budget alone bounds only the row count: two thousand lines of a
    /// megabyte each is two thousand rows and two gigabytes of payload, which is the dimension the caller's delay is
    /// actually paid in. So the budget binds in bytes too, and an exhausted byte budget parks at a resumable position
    /// exactly as an exhausted line budget does.
    /// </summary>
    [Fact]
    public async Task The_drain_stops_at_the_callers_byte_budget_and_answers_where_to_resume()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(Diagnostics("i=0; while [ $i -lt 12 ]; do printf 'warn %d\\n' $i >&2; i=$((i+1)); done"));
        await AttachCollectAsync(handle);

        // Two whole lines of "warn N\n" and not a byte more.
        var (first, advanced) = await DrainAsync(handle, 0, maxLines: 64, maxBytes: 14);

        Texts(first).ShouldBe(new[] { "warn 0", "warn 1" },
            customMessage: "without a byte bound the frame ceiling lets a run write megabytes per row, and the round's outcome waits behind all of it");
        advanced.ShouldBe(14);

        var (rest, _) = await DrainAsync(handle, advanced, maxLines: 64);

        Texts(rest).ShouldBe(Enumerable.Range(2, 10).Select(index => $"warn {index}").ToArray(),
            customMessage: "an exhausted byte budget parks the remainder at a resumable position rather than losing it");
    }

    /// <summary>
    /// The retention fix. The terminal read used to be <c>File.ReadAllTextAsync</c> over the whole spooled stderr — an
    /// accumulator that grew with the run, the same shape removed twice before from the transcript and the event
    /// buffer. It is now a bounded tail, and the bound has to actually bind while staying byte-identical below it.
    /// </summary>
    [Fact]
    public async Task The_buffered_stderr_excerpt_is_bounded_and_cut_at_a_line_boundary()
    {
        if (OperatingSystem.IsWindows()) return;

        // 4000 lines of 40 bytes each ≈ 160 KiB, comfortably past the 64 KiB excerpt cap.
        var handle = await LaunchAsync(Diagnostics("i=0; while [ $i -lt 4000 ]; do printf 'diagnostic-line-%034d\\n' $i >&2; i=$((i+1)); done"));

        var (result, _) = await AttachCollectAsync(handle);

        var spooled = new FileInfo(Path.Combine(handle.SpoolDirectory, "err.log")).Length;
        spooled.ShouldBeGreaterThan(result.Stderr.Length,
            customMessage: $"the spool holds {spooled} bytes and the excerpt {result.Stderr.Length}; if they matched, the terminal read is still pulling the whole stream into memory and still grows with the run");
        result.Stderr.Length.ShouldBeLessThanOrEqualTo(64 * 1024);
        result.Stderr.ShouldEndWith("diagnostic-line-" + 3999.ToString("D34") + "\n",
            customMessage: "a diagnostic excerpt that dropped the END would throw away the last thing a failing process managed to say");
        result.Stderr.Split('\n')[0].ShouldStartWith("diagnostic-line-",
            customMessage: "a tail holding newlines opens after one of them, so the excerpt never opens mid-line — and a newline is a byte boundary in UTF-8, so that cut cannot split a character either");
    }

    /// <summary>
    /// Where the over-cap excerpt begins, decided in BYTES. The tail buffer starts at an arbitrary byte of the source,
    /// so the previous rule — decode the buffer, then cut at the first newline — was only safe for a tail that HAD a
    /// newline. One long JSON dump, a minified stack, a progress stream that never terminates a line: those reach the
    /// same branch and used to be returned as the raw byte cut, decoded from a buffer opening mid-character.
    ///
    /// <para>Pinned on the rule rather than through a terminal path: reaching that branch end-to-end needs a spool
    /// whose last 64 KiB holds no newline, which is minutes of shell for a question about six bytes.</para>
    /// </summary>
    [Theory]
    // A newline anywhere wins: the excerpt opens on a whole line, whatever the buffer began mid-way through.
    [InlineData(new byte[] { 0xa9, 0x0a, 0x61, 0x62 }, 2)]
    [InlineData(new byte[] { 0x0a, 0x61 }, 1)]
    // No newline to cut at, so the cut is the nearest CHARACTER boundary: skip the continuation bytes (10xxxxxx).
    [InlineData(new byte[] { 0xa9, 0x61, 0x62 }, 1)]
    [InlineData(new byte[] { 0x9e, 0x98, 0x83, 0x61 }, 3)]
    // Already on a boundary — nothing to skip, and a lead byte must never be mistaken for a continuation one.
    [InlineData(new byte[] { 0x61, 0x62 }, 0)]
    [InlineData(new byte[] { 0xe2, 0x98, 0x83 }, 0)]
    public void The_over_cap_excerpt_opens_on_a_character_boundary_even_with_no_line_to_cut_at(byte[] tail, int expected)
    {
        var start = LocalProcessRunner.TailStart(tail, tail.Length);

        start.ShouldBe(expected);
        Encoding.UTF8.GetString(tail, start, tail.Length - start).ShouldNotContain("�",
            customMessage: "the excerpt opened inside a UTF-8 sequence, so the first thing a reader sees of a run's diagnostics is replacement noise");
    }

    [Fact]
    public async Task Durable_log_source_reads_bounded_raw_stdout_and_stderr_ranges_without_utf8_boundary_assumptions()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "printf '\\377A'; printf '\\376B' >&2" }, TimeoutSeconds = 30 });
        await AttachCollectAsync(handle);
        var source = (ISandboxDurableLogSource)_runner;
        var descriptors = source.DescribeLogs(handle);
        var stdout = descriptors.Single(value => value.StreamKind == AgentRunLogKinds.StandardOutput);
        var stderr = descriptors.Single(value => value.StreamKind == AgentRunLogKinds.StandardError);

        stdout.ContentType.ShouldBe(AgentRunLogRepresentations.PlainTextContentType);
        stdout.ContentEncoding.ShouldBe(AgentRunLogRepresentations.Utf8ContentEncoding);
        stderr.ContentType.ShouldBe(AgentRunLogRepresentations.PlainTextContentType);
        stderr.ContentEncoding.ShouldBe(AgentRunLogRepresentations.Utf8ContentEncoding);

        var stdoutRead = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle, SourceKey = stdout.SourceKey, OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 1, FinalDrain = true }, CancellationToken.None);
        var stderrRead = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle, SourceKey = stderr.SourceKey, OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 2, FinalDrain = true }, CancellationToken.None);
        var unknown = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle, SourceKey = "../out.log", OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 2, FinalDrain = true }, CancellationToken.None);
        var relative = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle with { SpoolDirectory = "relative-spool" }, SourceKey = stdout.SourceKey, OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 2, FinalDrain = true }, CancellationToken.None);
        var stdoutEnd = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle, SourceKey = stdout.SourceKey, OffsetBytes = 2, MinimumBytes = 1, MaximumBytes = 2, FinalDrain = true }, CancellationToken.None);

        stdoutRead.ShouldBeOfType<SandboxDurableLogReadResult.Available>().Bytes.Length.ShouldBe(1, "the source obeys the caller's byte cap rather than decoding a character");
        stderrRead.ShouldBeOfType<SandboxDurableLogReadResult.Available>().Bytes.ToArray().ShouldBe(new byte[] { 0xfe, (byte)'B' });
        unknown.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.UnknownSource, "source keys are an allowlist, never path fragments");
        relative.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.InvalidRequest, "only the persisted absolute spool root is readable");
        stdoutEnd.ShouldBeOfType<SandboxDurableLogReadResult.EndOfSource>("only a dead and quiescent producer yields the explicit final receipt");
    }

    [Fact]
    public async Task Final_drain_never_treats_an_unsealed_quiescent_spool_as_eof_before_a_late_byte()
    {
        if (OperatingSystem.IsWindows()) return;

        var spool = LocalProcessRunner.SpoolDirectoryFor(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(spool);
        _spoolDirs.Add(spool);
        var stdoutPath = Path.Combine(spool, "out.log");
        await File.WriteAllBytesAsync(stdoutPath, []);
        await File.WriteAllBytesAsync(Path.Combine(spool, "err.log"), []);

        using var producer = Process.Start(new ProcessStartInfo { FileName = "/bin/sh", ArgumentList = { "-c", "exit 0" }, UseShellExecute = false })!;
        var producerStart = producer.StartTime.ToUniversalTime();
        await producer.WaitForExitAsync();
        var handle = new SandboxHandle { Kind = LocalProcessRunner.LocalKind, ProcessId = producer.Id, ProcessStartTimeUtc = producerStart, SpoolDirectory = spool, Deadline = DateTimeOffset.MaxValue };
        var source = (ISandboxDurableLogSource)_runner;
        var sourceKey = source.DescribeLogs(handle).Single(value => value.StreamKind == AgentRunLogKinds.StandardOutput).SourceKey;
        var request = new SandboxDurableLogReadRequest { Handle = handle, SourceKey = sourceKey, OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 32, FinalDrain = true };

        var lateWrite = Task.Run(async () =>
        {
            await Task.Delay(750);
            await File.AppendAllTextAsync(stdoutPath, "late");
        });
        var premature = await source.ReadAsync(request, CancellationToken.None);
        await lateWrite;
        var bytes = await source.ReadAsync(request, CancellationToken.None);
        var end = await source.ReadAsync(request with { OffsetBytes = 4 }, CancellationToken.None);

        premature.ShouldBeOfType<SandboxDurableLogReadResult.NoData>("an empty observation whose size changes during the seal window is transient, never EOF");
        bytes.ShouldBeOfType<SandboxDurableLogReadResult.Available>().Bytes.ToArray().ShouldBe("late"u8.ToArray());
        end.ShouldBeOfType<SandboxDurableLogReadResult.NoData>("time-based quiescence cannot mint EOF without the runner's durable seal authority");
    }

    [Fact]
    public async Task Supervisor_seals_logs_only_after_a_background_descendant_closes_its_output_writer()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "(sleep 0.8; printf late)& exit 0" }, TimeoutSeconds = 30 });
        await Task.Delay(300);

        File.Exists(Path.Combine(handle.SpoolDirectory, "logs.sealed")).ShouldBeFalse("a descendant still holds the FIFO writer, so an apparent command exit cannot mint a false EOF receipt");

        var (result, lines) = await AttachCollectAsync(handle);
        var source = (ISandboxDurableLogSource)_runner;
        var sourceKey = source.DescribeLogs(handle).Single(value => value.StreamKind == AgentRunLogKinds.StandardOutput).SourceKey;
        var end = await source.ReadAsync(new SandboxDurableLogReadRequest { Handle = handle, SourceKey = sourceKey, OffsetBytes = 4, MinimumBytes = 1, MaximumBytes = 32, FinalDrain = true }, CancellationToken.None);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        lines.ShouldBe(new[] { "late" });
        File.Exists(Path.Combine(handle.SpoolDirectory, "logs.sealed")).ShouldBeTrue("the seal is written only after both FIFO writers reached EOF");
        end.ShouldBeOfType<SandboxDurableLogReadResult.EndOfSource>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bytes_appended_after_the_empty_range_observation_must_be_read_before_eof(bool stderr)
    {
        if (OperatingSystem.IsWindows()) return;
        var handle = await LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "exit 0" }, TimeoutSeconds = 30 });
        await AttachCollectAsync(handle);
        var source = (ISandboxDurableLogSource)_runner;
        var descriptor = source.DescribeLogs(handle).Single(value => value.StreamKind == (stderr ? AgentRunLogKinds.StandardError : AgentRunLogKinds.StandardOutput));
        var path = Path.Combine(handle.SpoolDirectory, stderr ? "err.log" : "out.log");
        File.Delete(Path.Combine(handle.SpoolDirectory, "logs.sealed"));
        var observedOffset = new FileInfo(path).Length;
        observedOffset.ShouldBe(0);
        var request = new SandboxDurableLogReadRequest { Handle = handle, SourceKey = descriptor.SourceKey, OffsetBytes = observedOffset, MinimumBytes = 1, MaximumBytes = 2, FinalDrain = true };

        // Deterministically pause at the real read path's empty-range boundary. The actual file grows and is then
        // sealed before the observer resumes; no timing probability or fake storage is used to create the race.
        await File.AppendAllTextAsync(path, "late");
        await File.WriteAllTextAsync(Path.Combine(handle.SpoolDirectory, "logs.sealed"), "");
        var stale = await LocalProcessRunner.ReadAtObservedEndAsync(request, path, CancellationToken.None);
        stale.ShouldBeOfType<SandboxDurableLogReadResult.NoData>("a seal at byte 4 cannot certify EOF at the earlier observed byte 0");
        var first = (await source.ReadAsync(request, CancellationToken.None)).ShouldBeOfType<SandboxDurableLogReadResult.Available>();
        first.Bytes.ToArray().ShouldBe("la"u8.ToArray());
        var second = (await source.ReadAsync(request with { OffsetBytes = 2 }, CancellationToken.None)).ShouldBeOfType<SandboxDurableLogReadResult.Available>();
        second.Bytes.ToArray().ShouldBe("te"u8.ToArray());
        (await source.ReadAsync(request with { OffsetBytes = 4 }, CancellationToken.None)).ShouldBeOfType<SandboxDurableLogReadResult.EndOfSource>();
    }

    // ─── Spool size cap: SandboxSpec.MaxFileSizeMb bounds what the FIFO copiers write ─────────────────────────────

    /// <summary>A spec whose command floods stdout with <paramref name="mib"/> MiB (no newlines), then prints a trailing marker and exits with <paramref name="exitCode"/>. Pure shell builtins so it behaves identically under dash and bash.</summary>
    private static SandboxSpec OverflowSpec(int mib, int exitCode) => new()
    {
        Command = "/bin/sh",
        Args = new[] { "-c", $"b=0123456789abcdef; b=$b$b$b$b; b=$b$b$b$b; b=$b$b$b$b; i=0; while [ $i -lt {mib * 1024} ]; do printf %s \"$b\"; i=$((i+1)); done; printf FINALMARKER; exit {exitCode}" },
        TimeoutSeconds = 60,
    };

    [Fact]
    public async Task A_run_flooding_past_the_spool_cap_stops_at_the_cap_and_still_completes_with_its_real_exit_code()
    {
        if (OperatingSystem.IsWindows()) return;

        // The P0: MaxFileSizeMb documented a spool bound that nothing enforced — the FIFO copiers were unbounded
        // `cat`, so a looping agent filled the worker's disk. The copier now stops the file AT the cap while still
        // draining the pipe, so the run terminalizes on its OWN exit code (never TimedOut, never Stalled).
        var handle = await LaunchAsync(OverflowSpec(mib: 4, exitCode: 7) with { MaxFileSizeMb = 1 });

        var (result, _) = await AttachCollectAsync(handle);

        new FileInfo(Path.Combine(handle.SpoolDirectory, "out.log")).Length.ShouldBe(1L * 1024 * 1024,
            "the spool stops AT the cap — 4 MiB of agent chatter must not land 4 MiB on the worker's disk");
        result.Status.ShouldBe(SandboxStatus.Failed, Why(handle, result, "capping the spool never reinterprets the command's own outcome"));
        result.ExitCode.ShouldBe(7, "the exit-code capture path is untouched by the cap — NOT TimedOut, NOT Stalled");
    }

    [Fact]
    public async Task A_run_writing_past_the_spool_cap_is_never_blocked_and_still_seals_its_logs()
    {
        if (OperatingSystem.IsWindows()) return;

        // The hang this design must never cause: a copier that stopped READING at the cap would leave the agent
        // blocked forever writing into a full pipe. The bounded copier drains to EOF and exits normally, so the
        // command reaches its trailing marker, exits 0, `wait` returns, and the host still mints the seal.
        var handle = await LaunchAsync(OverflowSpec(mib: 4, exitCode: 0) with { MaxFileSizeMb = 1 });

        var (result, _) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result, "the command ran past the cap to its final marker and exited 0 — a blocked writer would have timed out instead"));
        result.ExitCode.ShouldBe(0);
        File.ReadAllText(Path.Combine(handle.SpoolDirectory, "logs.copy-status")).Trim().ShouldBe("0:0", "both bounded copiers exit normally, so `wait` still yields a clean copier status");
        File.Exists(Path.Combine(handle.SpoolDirectory, "logs.sealed")).ShouldBeTrue("draining to real EOF keeps the seal authority intact");
    }

    [Fact]
    public async Task A_copier_that_fails_for_any_reason_other_than_the_budget_withholds_the_seal()
    {
        if (OperatingSystem.IsWindows()) return;

        // The cap must not become a laundry for host failures. Reaching the budget is a DELIBERATE truncation the
        // receipt may claim; a full disk, a read-only spool or an I/O error is a capture failure the seal must
        // withhold. Both used to produce the same clean status, which recorded a failure as a success.
        var spool = Directory.CreateTempSubdirectory("csp-copier-fault-").FullName;
        Directory.CreateDirectory(Path.Combine(spool, "out.log"));   // `cat >out.log` now fails EISDIR — never SIGXFSZ

        var exitCode = await RunSupervisorScriptAsync(spool, maxBytes: 1024 * 1024, command: "printf hello; exit 3");

        exitCode.ShouldBe(0, "the supervisor itself completes — a copier fault must never leave the agent blocked on a full pipe");
        File.ReadAllText(Path.Combine(spool, "exit")).Trim().ShouldBe("3", "the command's own outcome is never reinterpreted by a copier fault");
        File.ReadAllText(Path.Combine(spool, "logs.copy-status")).Trim().ShouldNotBe("0:0", "a non-budget write failure keeps its non-zero copier status, so the seal is withheld");
        File.Exists(Path.Combine(spool, "out.log.truncated")).ShouldBeFalse("only reaching the byte budget mints a truncation marker — a host fault must not masquerade as a deliberate head");
    }

    /// <summary>Drive the supervisor script itself, so the copier's status discrimination is tested at the layer that owns it rather than through a runner lifecycle that cannot stage a write fault.</summary>
    private static async Task<int> RunSupervisorScriptAsync(string spoolDirectory, long maxBytes, string command)
    {
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };

        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(LocalProcessRunner.SupervisorScript);
        info.ArgumentList.Add("sh");
        info.ArgumentList.Add("/bin/sh");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);

        info.Environment["CSP_PID"] = Path.Combine(spoolDirectory, "pid");
        info.Environment["CSP_OUT"] = Path.Combine(spoolDirectory, "out.log");
        info.Environment["CSP_ERR"] = Path.Combine(spoolDirectory, "err.log");
        info.Environment["CSP_EXIT"] = Path.Combine(spoolDirectory, "exit");
        info.Environment["CSP_LOG_COPY_STATUS"] = Path.Combine(spoolDirectory, "logs.copy-status");
        info.Environment["CSP_MAX_BYTES"] = maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using var process = Process.Start(info)!;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);   // a blocked copier would hang here — that is the assertion

        return process.ExitCode;
    }

    [Fact]
    public async Task The_spool_and_the_raw_output_logs_it_holds_are_owner_only()
    {
        if (OperatingSystem.IsWindows()) return;   // unix modes (Rule 12.1)

        // SX-16: out.log is the agent's stdout BEFORE redaction — an echoed model key, a broker token, a workflow secret
        // in a tool result — and the spool sat at the default umask: a 0755 directory around a 0644 out.log, readable by
        // every local account on the worker, beside the 0700 agent-home that was already locked down.
        // MUTATION this pins: drop the spool's owner-only create at launch → the directory reads 0755 → red; drop the
        // copiers' umask → out.log/err.log read 0644 → red.
        var handle = await LaunchAsync(ContractSpecs.MultiLine("alpha", "beta"));

        var (result, lines) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        string.Join(",", lines).ShouldBe("alpha,beta", "the run still spools and is still read back — the modes changed, the capture did not");

        File.GetUnixFileMode(handle.SpoolDirectory).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, $"the per-run spool {handle.SpoolDirectory} must be owner-only, as its agent-home is");

        foreach (var log in new[] { "out.log", "err.log" })
            File.GetUnixFileMode(Path.Combine(handle.SpoolDirectory, log)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, $"{log} holds the agent's raw, unredacted output and must be owner-only (0600)");
    }

    [Fact]
    public async Task The_agent_keeps_the_workers_umask_for_the_files_it_writes()
    {
        if (OperatingSystem.IsWindows()) return;

        // The other half of the copiers' owner-only umask: it is THEIRS. The agent's own files — a build artifact, a
        // report a later step or a reviewer reads — keep the mode the worker would give them.
        // MUTATION this pins: set `umask 077` at the top of the supervisor script instead of inside copy_spool → the
        // agent reports 0077 → red.
        var (worker, _) = await RunShellAsync("umask");
        var (result, lines) = await AttachCollectAsync(await LaunchAsync(ContractSpecs.EchoStdin(null) with { Args = ["-c", "umask"], TimeoutSeconds = 20 }));

        result.Status.ShouldBe(SandboxStatus.Success);
        lines.ShouldHaveSingleItem().ShouldBe(worker.Trim(), "the agent runs with the worker's umask, not the copiers' 077");
    }

    private static async Task<(string Stdout, int ExitCode)> RunShellAsync(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var stdout = await process.StandardOutput.ReadToEndAsync();

        await process.WaitForExitAsync();

        return (stdout, process.ExitCode);
    }

    [Fact]
    public async Task A_run_under_the_spool_cap_spools_byte_identical_output()
    {
        if (OperatingSystem.IsWindows()) return;

        // Non-breaking: under the cap the bounded copier must write exactly what an unbounded `cat` wrote.
        var handle = await LaunchAsync(ContractSpecs.MultiLine("alpha", "beta", "gamma"));

        var (result, lines) = await AttachCollectAsync(handle);

        File.ReadAllBytes(Path.Combine(handle.SpoolDirectory, "out.log")).ShouldBe("alpha\nbeta\ngamma\n"u8.ToArray(), "an under-cap spool is byte-identical to the unbounded copier's");
        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        lines.ShouldBe(new[] { "alpha", "beta", "gamma" });
    }

    [Fact]
    public void BuildDurableStartInfo_derives_the_copier_byte_cap_from_the_spec_file_size_knob()
    {
        // The documented knob finally means what it says: MaxFileSizeMb (MiB) becomes the copiers' byte budget.
        var capped = LocalProcessRunner.BuildDurableStartInfo(new SandboxSpec { Command = "mycmd", MaxFileSizeMb = 3 }, "/tmp/spool-cap");
        var uncapped = LocalProcessRunner.BuildDurableStartInfo(new SandboxSpec { Command = "mycmd", MaxFileSizeMb = 0 }, "/tmp/spool-uncap");

        capped.Environment["CSP_MAX_BYTES"].ShouldBe((3L * 1024 * 1024).ToString(), "the copier budget is the spec's MiB knob in bytes");
        uncapped.Environment["CSP_MAX_BYTES"].ShouldBe("0", "0 = unlimited keeps the unbounded copier — byte-identical to before the cap existed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_read_only_spec_keeps_its_workspace_out_of_the_writable_binds_and_the_config_home_in(bool readOnly)
    {
        var spec = new SandboxSpec { Command = "/bin/sh", WorkingDirectory = "/work/ws", ReadOnlyWorkingDirectory = readOnly };

        var plan = LocalProcessRunner.PlanFor(spec, spec.Command, spec.Args, "/spool/agent-home", Array.Empty<string>());

        plan.WorkingDirectoryReadOnly.ShouldBe(readOnly);
        plan.WritablePaths.Contains("/work/ws").ShouldBe(!readOnly, "a read-only run's workspace is never offered as a writable path");
        plan.WritablePaths.ShouldContain("/spool/agent-home", customMessage: "the config home stays writable whatever the workspace is");
        plan.WorkingDirectory.ShouldBe("/work/ws", "the command still starts in its workspace");

        var argv = BubblewrapSandbox.BuildArgs(plan).ToList();
        var boundAs = Enumerable.Range(0, argv.Count - 2).Where(i => argv[i + 1] == "/work/ws" && argv[i + 2] == "/work/ws").Select(i => argv[i]).ToList();

        string.Join(" ", boundAs).ShouldBe(readOnly ? "--ro-bind" : "--bind", "the workspace is mounted exactly once, and only as the spec allows");
    }

    [Fact]
    public void An_mcp_launch_binds_its_socket_directory_read_only_and_the_helper_file_by_file()
    {
        // The helper's directory is the worker's own /app: appsettings.json (the JWT key, the DB password) and every
        // override an operator mounts sit beside it. The sandbox gets the helper's own files and nothing else. The
        // socket's directory is bound read-only: connect() needs no write, and read-only is what stops an agent
        // unlinking the socket or planting a file beside it.
        var spec = new SandboxSpec { Command = "/usr/local/bin/claude", WorkingDirectory = "/work/ws", Mcp = Wiring("/spool/k/mcp/seg/s") };

        var plan = LocalProcessRunner.PlanFor(spec, spec.Command, spec.Args, "/spool/k/agent-home", Array.Empty<string>());
        var argv = BubblewrapSandbox.BuildArgs(plan).ToList();

        plan.WritablePaths.ShouldNotContain("/spool/k/mcp/seg", "the socket's directory is never offered as a writable path");
        BoundAs(argv, "/spool/k/mcp/seg").ShouldBe("--ro-bind-try", "the socket's directory is mounted once, read-only");

        var helper = plan.ReadOnlyExtraPaths.Except(new[] { "/spool/k/mcp/seg" }).ToList();

        helper.ShouldBe(LocalProcessRunner.McpProxyFiles(helper[0]), "the helper is exposed as exactly its own files");
        foreach (var file in helper) BoundAs(argv, file).ShouldBe("--ro-bind-try", $"{file} is bound read-only at its own path");
        BoundAs(argv, Path.GetDirectoryName(helper[0])!).ShouldBeEmpty("the helper's directory, the worker's own /app, is never bound");
    }

    [Theory]
    // The shipped layout: the path every in-flight run's declaration already names.
    [InlineData("/app/codespace-mcp", "/app")]
    // An apphost renamed at a mirror (CODESPACE_MCP_PROXY_PATH) still loads the codespace-mcp.dll baked into it, so its sidecars keep the assembly's name.
    [InlineData("/mirror/bin/cs-proxy", "/mirror/bin")]
    public void The_mcp_helper_is_its_apphost_and_the_three_files_it_starts_from(string proxyPath, string directory) =>
        LocalProcessRunner.McpProxyFiles(proxyPath).ShouldBe(new[] { proxyPath, $"{directory}/codespace-mcp.dll", $"{directory}/codespace-mcp.deps.json", $"{directory}/codespace-mcp.runtimeconfig.json" });

    [Fact]
    public void A_bare_mcp_helper_name_binds_nothing() =>
        LocalProcessRunner.McpProxyFiles("codespace-mcp").ShouldBeEmpty("a name with no directory has no sidecars to find — exactly what the directory bind it replaces bound for it");

    [Fact]
    public void The_mcp_helper_depends_on_nothing_beyond_its_own_files()
    {
        // Drift pin for the file-by-file bind. The sandbox sees only McpProxyFiles, so anything the helper grows a
        // dependency on (a package, a project, a native or satellite asset) is a file beside it the sandbox cannot see:
        // a proxy that dies at startup and a run that silently goes tool-less. This goes red first.
        var files = LocalProcessRunner.McpProxyFiles(Path.Combine(AppContext.BaseDirectory, "codespace-mcp"));

        foreach (var file in files) File.Exists(file).ShouldBeTrue($"the helper's build output has no {file}: the file set the sandbox binds no longer matches what the build produces");

        using var deps = System.Text.Json.JsonDocument.Parse(File.ReadAllText(files.Single(f => f.EndsWith(".deps.json", StringComparison.Ordinal))));

        var libraries = deps.RootElement.GetProperty("libraries").EnumerateObject().Select(l => l.Name).ToList();
        var targets = deps.RootElement.GetProperty("targets").EnumerateObject().SelectMany(t => t.Value.EnumerateObject()).ToList();

        libraries.ShouldHaveSingleItem().ShouldStartWith("codespace-mcp/", customMessage: "the helper references nothing but itself");
        targets.Select(t => t.Name).ShouldBe(libraries, "every target lists the helper alone");
        targets.Single().Value.EnumerateObject().Select(a => a.Name).ShouldBe(new[] { "runtime" }, "no native, resources or runtimeTargets assets beside the helper");
        targets.Single().Value.GetProperty("runtime").EnumerateObject().Select(a => a.Name).ShouldBe(new[] { "codespace-mcp.dll" }, "its one runtime asset is the dll it binds");

        LocalProcessRunner.McpProxyNeedsItsDirectory(files[0]).ShouldBeFalse("the shipped helper names its shared framework, so the runtime comes from /usr and not from files beside it");
    }

    [Theory]
    // A framework-dependent build, the shipped layout: it names its shared framework, which the image installs under /usr.
    [InlineData("codespace-mcp", """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""", false)]
    // An app on several shared frameworks names them as a list, and is framework-dependent all the same.
    [InlineData("codespace-mcp", """{"runtimeOptions":{"frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}""", false)]
    // A single-file publish carries its runtimeconfig inside the apphost, so none sits beside it.
    [InlineData("codespace-mcp", null, false)]
    // A self-contained publish of several files names no framework: its runtime is the libraries beside the apphost, which are never bound.
    [InlineData("codespace-mcp", """{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.8"}]}}""", true)]
    // An apphost renamed at a mirror still starts from the runtimeconfig named for the codespace-mcp assembly baked into it.
    [InlineData("cs-proxy", """{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.8"}]}}""", true)]
    // A runtimeconfig the worker cannot parse, or one that is not an object, is left for the host to report when the helper starts.
    [InlineData("codespace-mcp", "{ not json", false)]
    [InlineData("codespace-mcp", "[]", false)]
    public void Only_a_self_contained_mcp_helper_of_several_files_needs_its_directory(string apphost, string? runtimeConfig, bool needsDirectory)
    {
        // The sandbox binds the helper file by file (McpProxyFiles), so a helper that loads its runtime from files beside
        // it exits inside the sandbox before it connects. This is the host's own test for running an app self-contained.
        var directory = Path.Combine(Path.GetTempPath(), "codespace-mcp-layout-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(directory);
        Directory.CreateDirectory(directory);

        File.WriteAllText(Path.Combine(directory, apphost), "apphost");
        if (runtimeConfig is not null) File.WriteAllText(Path.Combine(directory, "codespace-mcp.runtimeconfig.json"), runtimeConfig);

        LocalProcessRunner.McpProxyNeedsItsDirectory(Path.Combine(directory, apphost)).ShouldBe(needsDirectory);
    }

    /// <summary>The flags that mount <paramref name="path"/> onto itself, joined; empty when nothing does.</summary>
    private static string BoundAs(IReadOnlyList<string> argv, string path) =>
        string.Join(" ", Enumerable.Range(0, argv.Count - 2).Where(i => argv[i + 1] == path && argv[i + 2] == path).Select(i => argv[i]));

    [Fact]
    public void A_spec_with_nothing_to_swap_keeps_its_argv_instance() =>
        LocalProcessRunner.WithRunnerConfinement(CodexArgs, null).ShouldBeSameAs(CodexArgs, "a CLI without an OS sandbox of its own launches with exactly the argv it built");

    [Fact]
    public void The_cli_s_sandbox_fragment_is_swapped_in_place_for_its_stand_down()
    {
        var swapped = LocalProcessRunner.WithRunnerConfinement(CodexArgs, new ArgsSubstitution { Replace = new[] { "--sandbox", "read-only" }, With = new[] { "--sandbox", "danger-full-access" } });

        swapped.ShouldBe(new[] { "exec", "--json", "--model", "gpt-5.4", "--sandbox", "danger-full-access", "-c", "otel.exporter=none", "-" }, "only the declared fragment changes, at its own position, and the stdin `-` stays last");
    }

    [Theory]
    [InlineData("--sandbox workspace-write", false)]   // not carried at all
    [InlineData("--json --sandbox", false)]             // both carried, but not adjacent
    [InlineData("--sandbox read-only", true)]           // carried twice
    public void A_fragment_the_argv_does_not_carry_exactly_once_refuses_the_launch(string replace, bool duplicated)
    {
        // A harness whose argv drifted from what it declared must stop the launch loudly: running with its own sandbox
        // half-replaced, or with a second copy left behind, is exactly the silent drift this seam exists to prevent.
        var args = duplicated ? CodexArgs.Concat(new[] { "--sandbox", "read-only" }).ToList() : CodexArgs;

        Should.Throw<InvalidOperationException>(() => LocalProcessRunner.WithRunnerConfinement(args, new ArgsSubstitution { Replace = replace.Split(' '), With = new[] { "--sandbox", "danger-full-access" } }));
    }

    [Fact]
    public void A_durable_codex_launch_stands_its_sandbox_down_exactly_where_this_host_confines()
    {
        // Honest on either host: where bwrap confines, Codex's nested sandbox (which cannot start inside ours) is
        // stood down; where it does not, Codex keeps its own — full access must never reach an unconfined child.
        var spec = new CodexHarness().BuildInvocation(new AgentTask { Goal = "g", Harness = CodexHarness.HarnessKind, Model = "gpt-5.4", WorkspaceDirectory = TempDir(), Permissions = new AgentPermissions { WriteScope = AgentWriteScope.ReadOnly } });

        var argv = LocalProcessRunner.BuildDurableStartInfo(spec, TempDir()).ArgumentList;
        var confines = BubblewrapSandbox.Available is not null;

        argv.Contains("danger-full-access").ShouldBe(confines, $"the stand-down must follow the one decision that wraps the command (confines={confines})");
        argv.Contains("read-only").ShouldBe(!confines, "and Codex keeps its own read-only sandbox wherever ours is not there to replace it");
    }

    [Theory]
    [InlineData(false, true, false, true, false)]    // network off, relayed under bwrap: the sealed launch — its proxy is unreachable, so it goes
    [InlineData(false, true, false, false, true)]    // network off on a host that does not confine: it shares the worker's network, left as it always was
    [InlineData(false, false, false, true, true)]    // network off with no socket on its lease: not relayed (the admission refuses it) — nothing is stripped
    [InlineData(true, true, true, true, true)]       // an allowlist run relayed inside its namespace: its allowlist may well admit its proxy
    [InlineData(true, true, false, true, true)]      // network on with no allowlist: the worker's own network
    public void A_sealed_launch_carries_no_proxy_its_namespace_cannot_reach(bool allowNetwork, bool socket, bool inNamespace, bool confines, bool keepsProxy)
    {
        var spec = new SandboxSpec { Command = "agent", AllowNetwork = allowNetwork, EgressAllowlist = inNamespace ? ["api.anthropic.com"] : null, ModelBrokerPort = 43121, ModelBrokerSocketPath = socket ? "/spool/k/broker/seg/s" : null };

        LocalProcessRunner.SealedEgress(spec, inNamespace, confines).ShouldBe(!keepsProxy, "only a network-off run the relay carries to its broker is sealed: its one destination is that broker, and a CLI honouring a proxy would send every call it does not exempt where the child cannot reach");
    }

    [Fact]
    public void A_durable_network_off_brokered_launch_drops_its_proxies_exactly_where_this_host_relays_it()
    {
        // Honest on either host: where bwrap confines, the child is severed and relayed, so its proxies go; where it does
        // not, the child shares the worker's network, and its proxies stay exactly as they were.
        var spec = new SandboxSpec { Command = "agent", ModelBrokerPort = 43121, ModelBrokerSocketPath = "/spool/k/broker/seg/s", Environment = new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://proxy.corp:3128", ["http_proxy"] = "http://proxy.corp:3128", ["NO_PROXY"] = "localhost" } };
        var relayed = BubblewrapSandbox.Available is not null;

        var info = LocalProcessRunner.BuildDurableStartInfo(spec, TempDir());

        info.Environment.ContainsKey("HTTPS_PROXY").ShouldBe(!relayed, $"the proxy strip reads the same predicate as the relay (confines={relayed})");
        info.Environment.ContainsKey("http_proxy").ShouldBe(!relayed, "both spellings");
        info.Environment.ContainsKey("NO_PROXY").ShouldBeTrue("NO_PROXY is harmless and left alone");
    }

    [Fact]
    public void An_allowlist_launch_keeps_its_proxy_and_exempts_the_relay_on_its_loopback()
    {
        var spec = new SandboxSpec
        {
            Command = "agent", AllowNetwork = true, EgressAllowlist = ["api.anthropic.com"], ModelBrokerPort = 43121, ModelBrokerSocketPath = "/spool/k/broker/seg/s",
            Environment = new Dictionary<string, string> { ["ANTHROPIC_BASE_URL"] = $"http://{SandboxSpec.ModelBrokerHostToken}:43121/route", ["HTTPS_PROXY"] = "http://proxy.corp:3128", ["NO_PROXY"] = "localhost" },
        };

        var info = LocalProcessRunner.BuildDurableStartInfo(LocalProcessRunner.ResolveModelBrokerHost(spec), TempDir(), ["ip", "netns", "exec", "cs-egr-deadbeef"]);

        info.Environment["HTTPS_PROXY"].ShouldBe("http://proxy.corp:3128", "an allowlist run's network is filtered, not off: its proxy may be exactly what the allowlist admits");
        info.Environment["NO_PROXY"].ShouldNotBeNull().Split(',').ShouldContain("127.0.0.1", "its broker is the relay on its own loopback, which must never be sent through that proxy");
        info.Environment["ANTHROPIC_BASE_URL"].ShouldBe("http://127.0.0.1:43121/route", "the relay answers the CLI's loopback address inside the namespace");
    }

    private static readonly IReadOnlyList<string> CodexArgs = new[] { "exec", "--json", "--model", "gpt-5.4", "--sandbox", "read-only", "-c", "otel.exporter=none", "-" };

    [Fact]
    public void Supervisor_script_bounds_the_copiers_without_leaking_the_budget_to_the_child()
    {
        var info = LocalProcessRunner.BuildDurableStartInfo(new SandboxSpec { Command = "mycmd" }, "/tmp/spool-script");
        var script = info.ArgumentList[info.ArgumentList.IndexOf("-c") + 1];

        script.Contains("unset CSP_PID CSP_OUT CSP_ERR CSP_EXIT CSP_LOG_COPY_STATUS CSP_MAX_BYTES", StringComparison.Ordinal)
            .ShouldBeTrue("the child never inherits the copier budget any more than it inherits the spool paths");
        script.Contains("cat >/dev/null", StringComparison.Ordinal)
            .ShouldBeTrue("the bounded copier must keep draining the FIFO after the cap, or the agent blocks forever on a full pipe");
        script.Contains("ulimit -f", StringComparison.Ordinal)
            .ShouldBeTrue("the cap is the kernel's RLIMIT_FSIZE on a plain `cat`, so the spool still writes through immediately for the live tail");
        script.Contains("head -c", StringComparison.Ordinal)
            .ShouldBeFalse("a byte-counting copier would stdio-buffer its output and starve both the live tail and the stall watchdog");
        script.Contains("spool_block=512", StringComparison.Ordinal)
            .ShouldBeTrue("ulimit counts 512-byte blocks under POSIX shells and 1024 under bash — the enforced ceiling must be the same byte count on every host");
    }

    [Fact]
    public async Task Durable_log_source_reports_truncation_only_when_the_spool_reached_its_cap()
    {
        if (OperatingSystem.IsWindows()) return;

        // Truncation is a RECORDED state, not silence: the durable source's final receipt says whether the bytes it
        // just proved complete are the whole source or only the capped head of it.
        var capped = await LaunchAsync(OverflowSpec(mib: 2, exitCode: 0) with { MaxFileSizeMb = 1 });
        await AttachCollectAsync(capped);
        var whole = await LaunchAsync(ContractSpecs.Print("small"));
        await AttachCollectAsync(whole);

        var source = (ISandboxDurableLogSource)_runner;

        var cappedEnd = await source.ReadAsync(EndRequest(source, capped, 1L * 1024 * 1024), CancellationToken.None);
        var wholeEnd = await source.ReadAsync(EndRequest(source, whole, "small\n".Length), CancellationToken.None);

        cappedEnd.ShouldBeOfType<SandboxDurableLogReadResult.EndOfSource>().Truncated.ShouldBeTrue("a spool that reached its cap lost bytes the agent wrote — the receipt must say so");
        wholeEnd.ShouldBeOfType<SandboxDurableLogReadResult.EndOfSource>().Truncated.ShouldBeFalse("an under-cap spool is complete, so its receipt claims no truncation");
    }

    private static SandboxDurableLogReadRequest EndRequest(ISandboxDurableLogSource source, SandboxHandle handle, long offset) => new()
    {
        Handle = handle,
        SourceKey = source.DescribeLogs(handle).Single(value => value.StreamKind == AgentRunLogKinds.StandardOutput).SourceKey,
        OffsetBytes = offset, MinimumBytes = 1, MaximumBytes = 32, FinalDrain = true,
    };

    [Fact]
    public async Task Durable_log_source_rejects_root_escape_dot_segments_and_symlinked_spools_or_files()
    {
        if (OperatingSystem.IsWindows()) return;

        var source = (ISandboxDurableLogSource)_runner;
        var outside = TempDir();
        var outsideLog = Path.Combine(outside, "outside.log");
        await File.WriteAllTextAsync(outsideLog, "must-not-read");
        var template = await LaunchAsync(ContractSpecs.Print("safe"));
        await AttachCollectAsync(template);
        var sourceKey = source.DescribeLogs(template).Single(value => value.StreamKind == AgentRunLogKinds.StandardOutput).SourceKey;
        var request = new SandboxDurableLogReadRequest { Handle = template, SourceKey = sourceKey, OffsetBytes = 0, MinimumBytes = 1, MaximumBytes = 32, FinalDrain = true };

        var outsideRead = await source.ReadAsync(request with { Handle = template with { SpoolDirectory = outside } }, CancellationToken.None);
        var dotSegment = await source.ReadAsync(request with { Handle = template with { SpoolDirectory = Path.Combine(template.SpoolDirectory, "..", Path.GetFileName(template.SpoolDirectory)) } }, CancellationToken.None);

        var linkedSpool = LocalProcessRunner.SpoolDirectoryFor("linked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(linkedSpool)!);
        Directory.CreateSymbolicLink(linkedSpool, outside);
        SandboxDurableLogReadResult linkedSpoolRead;
        try { linkedSpoolRead = await source.ReadAsync(request with { Handle = template with { SpoolDirectory = linkedSpool } }, CancellationToken.None); }
        finally { Directory.Delete(linkedSpool); }

        var spoolLog = Path.Combine(template.SpoolDirectory, "out.log");
        File.Delete(spoolLog);
        File.CreateSymbolicLink(spoolLog, outsideLog);
        var linkedFileRead = await source.ReadAsync(request, CancellationToken.None);

        outsideRead.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.InvalidRequest, "an absolute path outside the configured spool root is never authorized by a persisted handle");
        dotSegment.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.InvalidRequest, "a non-canonical persisted path cannot smuggle dot segments through the root clamp");
        linkedSpoolRead.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.InvalidRequest, "a direct-child symlink can still escape the root and is rejected");
        linkedFileRead.ShouldBeOfType<SandboxDurableLogReadResult.Unavailable>().Problem.Code.ShouldBe(SandboxDurableLogProblemCode.InvalidRequest, "the fixed filename must itself be a real spool file, not a symlink");
    }

    [Fact]
    public async Task Deadline_elapsing_terminates_the_process_and_reports_timed_out()
    {
        // The deadline counts from the launch request, so the handshake spends it first: three bootstraps started one after
        // another, 0.4 s on an idle host and 2.7 s at worst under deliberate heavy load. A deadline that elapses before the
        // execution is released refuses the launch at the broker's input or guardian-identity stage instead of timing out a
        // run, so it gets 10 s here, with a run that outlives it; the assertion below names any handshake that overran it.
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.Sleep(60) with { TimeoutSeconds = 10 });

        handle.Deadline.ShouldBeGreaterThan(DateTimeOffset.UtcNow, $"the launch must be ready while its deadline is still ahead — one that elapsed before the release is refused there by the exec or stopped by the guardian, not timed out; {ProcessLiveness.DescribeBootstrap(handle.SpoolDirectory)}");

        var (result, _) = await AttachCollectAsync(handle);
        for (var i = 0; i < 100 && ProcessIsAlive(handle.ProcessId); i++) await Task.Delay(50);

        result.Status.ShouldBe(SandboxStatus.TimedOut, Why(handle, result, "the observer enforces the handle's wall-clock deadline"));
        result.ExitCode.ShouldBe(-1);
        ProcessIsAlive(handle.ProcessId).ShouldBeFalse(Why(handle, result, "the deadline kill must leave no live supervisor"));
    }

    [Fact]
    public async Task A_silent_durable_run_is_terminated_as_stalled_well_before_its_deadline()
    {
        // C3 stall watchdog on the DURABLE (real-run) path: no spool output for the idle window → Stalled, killed early,
        // not left to the far-off deadline. Idle 2s; deadline 30s.
        if (OperatingSystem.IsWindows()) return;

        var prior = Environment.GetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, "2");

            var handle = await LaunchAsync(ContractSpecs.Sleep(30) with { TimeoutSeconds = 30 });

            var (result, _) = await AttachCollectAsync(handle);

            result.Status.ShouldBe(SandboxStatus.Stalled, Why(handle, result, "no spool advance for the 2s idle window → stalled, not a 30s timeout"));
            result.ExitCode.ShouldBe(-1);
        }
        finally { Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, prior); }
    }

    [Fact]
    public async Task A_durable_run_emitting_within_the_idle_window_is_not_stalled()
    {
        // The watchdog must not kill an active durable run: spool advances inside every idle window → runs to completion.
        if (OperatingSystem.IsWindows()) return;

        var prior = Environment.GetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, "2");

            var handle = await LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "for i in 1 2 3 4; do echo tick$i; sleep 0.3; done" }, TimeoutSeconds = 30 });

            var (result, lines) = await AttachCollectAsync(handle);

            result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result, "spool advancing within the idle window is never falsely stalled"));
            lines.ShouldContain("tick4");
        }
        finally { Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, prior); }
    }

    [Fact]
    public async Task A_durable_run_emitting_newline_less_progress_is_not_stalled()
    {
        // Regression for the review's major finding on the DURABLE path: the watchdog resets on spool BYTE growth, not
        // only on a delivered line — so a run writing a \r-style progress bar with NO newline keeps the file growing
        // and is alive, not falsely stalled. `printf` (no newline) grows out.log every 0.3s inside the 2s window.
        if (OperatingSystem.IsWindows()) return;

        var prior = Environment.GetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, "2");

            var handle = await LaunchAsync(new SandboxSpec { Command = "/bin/sh", Args = new[] { "-c", "for i in 1 2 3 4 5 6 7 8 9 10; do printf 'tick'; sleep 0.3; done" }, TimeoutSeconds = 30 });

            var (result, _) = await AttachCollectAsync(handle);

            result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result, "newline-less byte growth of the spool within the window is never falsely stalled"));
        }
        finally { Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, prior); }
    }

    [Theory]
    [InlineData(60, true, SandboxStatus.Success)]
    [InlineData(60, false, SandboxStatus.Stalled)]
    [InlineData(null, true, SandboxStatus.Stalled)]
    public async Task A_silent_durable_run_survives_its_no_progress_window_only_while_a_platform_request_renews_a_lease_a_wall_deadline_backs(int? timeoutSeconds, bool renew, SandboxStatus expected)
    {
        // THE BUG THIS LANE EXISTS TO REMOVE (leg 1): a run parked on an authorised human decision emits nothing, and the
        // only progress signal used to be spool bytes — so the watchdog killed it. Here the run is silent for FIVE
        // no-progress windows while an in-flight platform request renews its lease, and it reaches its own exit code.
        //
        // Leg 2 is the falsifier for the signal: identical run, renewal removed, must still reach Stalled.
        //
        // Leg 3 is the falsifier for the BOUND, and it is the one that keeps this lane honest: TimeoutSeconds null is a
        // supported "no wall-clock" choice, and there this watchdog is the run's ONLY bound — nothing else terminates it
        // and the reconciler cannot collect a run whose observer still heartbeats. So the SAME renewal that rescues leg 1
        // must be refused here, or a wedged unbounded run becomes immortal.
        if (OperatingSystem.IsWindows()) return;

        var prior = Environment.GetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar);
        using var renewing = new CancellationTokenSource();
        try
        {
            Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, "1");

            var handle = await LaunchAsync(ContractSpecs.Sleep(5) with { TimeoutSeconds = timeoutSeconds });
            var leaseDirectory = Path.Combine(handle.SpoolDirectory, "progress");
            handle = handle with { ProgressLeaseDirectory = leaseDirectory };

            if (renew) _ = RenewUntilCancelledAsync(new AgentProgressLease(leaseDirectory), renewing.Token);

            var (result, _) = await AttachCollectAsync(handle);

            result.Status.ShouldBe(expected, Why(handle, result, timeoutSeconds is null
                ? "with NO wall deadline the watchdog is the only bound, so a renewal must not defer it — otherwise a wedged unbounded run can never be collected"
                : renew
                    ? "a silent run whose platform request keeps renewing the lease is WORKING — killing it is the failure mode this signal removes"
                    : "with the renewal removed the same silent run must still be judged stalled"));
        }
        finally
        {
            renewing.Cancel();
            Environment.SetEnvironmentVariable(LocalProcessRunner.StdoutIdleTimeoutEnvVar, prior);
        }
    }

    /// <summary>Stand in for the host-side platform endpoint holding the run's lease while a tools/call is parked on a human decision — the same <see cref="AgentProgressLease"/> the real <c>ProgressLeaseRenewingHandler</c> writes.</summary>
    private static async Task RenewUntilCancelledAsync(AgentProgressLease lease, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            lease.Renew(AgentProgressSignal.PlatformRequest);

            try { await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    [Fact]
    public async Task Cancelling_the_attach_stops_observing_WITHOUT_killing_the_process()
    {
        if (OperatingSystem.IsWindows()) return;

        // The durability hinge: a backend shutdown cancels the observer, but the supervised run must keep
        // going so a re-attach (after restart) can finish it. A cancel is NOT a kill.
        var handle = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<OperationCanceledException>(() => AttachCollectAsync(handle, cts.Token));

        File.Exists(Path.Combine(handle.SpoolDirectory, "exit")).ShouldBeFalse("the process has NOT exited — the cancel only stopped observing");
        ProcessIsAlive(handle.ProcessId).ShouldBeTrue("the supervised process survives the observer being torn down");

        KillTree(handle.ProcessId);   // cleanup — the test deliberately left it running
    }

    [Fact]
    public async Task Resuming_from_a_nonzero_StdoutOffset_emits_only_the_lines_after_it()
    {
        if (OperatingSystem.IsWindows()) return;

        // The re-attach foundation: a fresh observer resumes from the dead observer's checkpoint, so the lines
        // already emitted (and already in the append-only event log) are NOT replayed — no duplicate events.
        var handle = await LaunchAsync(ContractSpecs.MultiLine("one", "two", "three"));
        await WaitForExitMarkerAsync(handle);

        var resumed = handle with { StdoutOffset = "one\n".Length };   // 4 bytes — resume past the first line
        var (result, lines) = await AttachCollectAsync(resumed);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        lines.ShouldBe(new[] { "two", "three" });   // only the lines after the checkpoint offset are re-emitted
    }

    [Fact]
    public async Task Attach_checkpoints_the_advancing_offset_as_it_emits()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.MultiLine("a", "b", "c"));

        var lines = new List<string>();
        var checkpoints = new List<long>();
        await _runner.AttachAsync(handle, (frame, _) => { lines.Add(frame.Text.Trim()); return Task.CompletedTask; }, default,
            (offset, _) => { checkpoints.Add(offset); return Task.CompletedTask; });

        lines.ShouldBe(new[] { "a", "b", "c" });
        checkpoints.ShouldNotBeEmpty("the observer checkpoints the advancing offset so a re-attach can resume from it");
        checkpoints.ShouldBe(checkpoints.OrderBy(o => o).ToList(), "checkpoints only ever advance");
        checkpoints[^1].ShouldBe("a\nb\nc\n".Length, "the final checkpoint covers every whole line emitted");
    }

    [Fact]
    public async Task A_fresh_attach_to_an_already_exited_run_recovers_its_full_output()
    {
        if (OperatingSystem.IsWindows()) return;

        // Observation is decoupled from launch: this is the foundation the reconciler stands on — a run that
        // finished while no one was watching is still fully recoverable from its spool + exit marker.
        var handle = await LaunchAsync(ContractSpecs.MultiLine("one", "two", "three"));

        await WaitForExitMarkerAsync(handle);

        var (result, lines) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        lines.ShouldBe(new[] { "one", "two", "three" });   // attaching after the fact replays the whole spool from offset 0
    }

    [Fact]
    public async Task Probe_reports_exited_with_the_code_once_the_marker_is_present()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.PrintThenExit("x", 3));
        await WaitForExitMarkerAsync(handle);

        var probe = await _runner.ProbeAsync(handle, default);

        probe.State.ShouldBe(SandboxRunState.Exited);
        probe.ExitCode.ShouldBe(3);
    }

    [Fact]
    public async Task Probe_reports_running_while_the_supervised_process_is_alive()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });

        var probe = await _runner.ProbeAsync(handle, default);

        probe.State.ShouldBe(SandboxRunState.Running);
        probe.ExitCode.ShouldBeNull();

        KillTree(handle.ProcessId);   // cleanup — still running
    }

    [Fact]
    public async Task Probe_reports_gone_when_the_process_died_without_recording_a_marker()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });

        KillTree(handle.ProcessId);          // killed mid-run → it never writes an exit marker
        await Task.Delay(200);

        var probe = await _runner.ProbeAsync(handle, default);

        probe.State.ShouldBe(SandboxRunState.Gone);
    }

    [Theory]
    [InlineData(false, false, SandboxStatus.Failed)]             // killed while its deadline was still ahead: a vanish, as before
    [InlineData(true, false, SandboxStatus.TimedOut)]            // a native run gone past its deadline with no readable deadline stop
    [InlineData(true, true, SandboxStatus.ResourceExhausted)]    // OOM evidence keeps its verdict even when observed past the deadline
    [InlineData(false, true, SandboxStatus.ResourceExhausted)]   // ...as it always did before the deadline
    public async Task A_killed_supervisor_is_timed_out_only_as_a_plain_failure_observed_past_its_deadline(bool pastDeadline, bool oomKilled, SandboxStatus expected)
    {
        // The observe loop reads the stop file, the marker and the wall deadline, then — after the progress watch — whether
        // the supervisor is gone, and VanishedAsync re-checks after a beat. Nothing signals when the loop is between those
        // reads, so the corpse is made for real and handed to the classification the loop lands on. The handle's Deadline is
        // where the observer reads the clock; the OOM counter is ExitStatusFor's own input, written where a cgroup-capped
        // launch keeps it, because a launch on a host without cgroup v2 carries no cgroup (CgroupResourceLimit.IsSupported).
        if (OperatingSystem.IsWindows()) return;

        var launched = await LaunchAsync(ContractSpecs.Sleep(60) with { TimeoutSeconds = 30 });
        var cgroupRoot = Directory.CreateTempSubdirectory("cs-oom-").FullName;

        try
        {
            KillTree(launched.ProcessId);
            await WaitForSupervisorGoneAsync(launched, deadlineStop: false);

            var key = Path.GetFileName(launched.SpoolDirectory);
            if (oomKilled) WriteOomKillCount(cgroupRoot, key);

            using var cgroup = RuntimeSettings.Override(s => s with { AgentCgroupRoot = cgroupRoot });
            var handle = launched with { Deadline = pastDeadline ? DateTimeOffset.UtcNow.AddSeconds(-1) : launched.Deadline, CgroupRunKey = oomKilled ? key : launched.CgroupRunKey };

            var result = await _runner.VanishedAsync(handle, 0, (_, _) => Task.CompletedTask, CancellationToken.None);

            result.Status.ShouldBe(expected, Why(handle, result, $"a killed supervisor (past its deadline: {pastDeadline}, OOM on the counter: {oomKilled}) is timed out only as a plain failure past its deadline"));
            result.ExitCode.ShouldBe(-1);
        }
        finally { await CleanUpGoneRunAsync(launched, cgroupRoot); }
    }

    [Fact]
    public async Task A_controllers_deadline_stop_is_timed_out_whatever_the_clock_or_the_oom_counter_reads()
    {
        // One real deadline kill — the broker and guardian enforce a 10 s deadline, write their stop record, then kill the
        // session — classified three ways: as observed; after a clock step-back, the handle's Deadline being where the
        // observer reads the clock; and with an earlier child OOM the run survived already on the cumulative counter.
        if (OperatingSystem.IsWindows()) return;

        var launched = await LaunchAsync(ContractSpecs.Sleep(60) with { TimeoutSeconds = 10 });
        var cgroupRoot = Directory.CreateTempSubdirectory("cs-oom-").FullName;

        try
        {
            launched.Deadline.ShouldBeGreaterThan(DateTimeOffset.UtcNow, $"the launch must be ready while its deadline is still ahead; {ProcessLiveness.DescribeBootstrap(launched.SpoolDirectory)}");

            await WaitForSupervisorGoneAsync(launched, deadlineStop: true);

            NativeLaunchFiles.Read<NativeLaunchStop>(NativeLaunchFiles.DirectoryFor(launched.SpoolDirectory), NativeLaunchProtocol.StopFile).Reason.ShouldBe("deadline", $"the stop on record must be the controllers' deadline stop; {ProcessLiveness.DescribeBootstrap(launched.SpoolDirectory)}");

            var key = Path.GetFileName(launched.SpoolDirectory);
            WriteOomKillCount(cgroupRoot, key);

            using var cgroup = RuntimeSettings.Override(s => s with { AgentCgroupRoot = cgroupRoot });
            var views = new[] { ("as observed", launched), ("after a clock step-back", launched with { Deadline = DateTimeOffset.UtcNow.AddMinutes(5) }), ("with an earlier child OOM on the counter", launched with { CgroupRunKey = key }) };

            foreach (var (view, handle) in views)
            {
                var result = await _runner.VanishedAsync(handle, 0, (_, _) => Task.CompletedTask, CancellationToken.None);

                result.Status.ShouldBe(SandboxStatus.TimedOut, Why(handle, result, $"the controllers' deadline stop decides a supervisor found gone {view}"));
            }
        }
        finally { await CleanUpGoneRunAsync(launched, cgroupRoot); }
    }

    [Theory]
    [InlineData(true, SandboxStatus.ResourceExhausted)]   // the OOM killer took the supervisor: the counter says how it died, however late the loop first looked
    [InlineData(false, SandboxStatus.TimedOut)]           // no OOM evidence: a plain failure seen past its deadline is the clock's
    public async Task The_observe_loop_classifies_a_corpse_first_seen_past_its_deadline_by_how_it_died(bool oomKilled, SandboxStatus expected)
    {
        // The same corpse as above, reached through the LOOP rather than handed to VanishedAsync: a re-attach after an outage,
        // or a slow worker, first looks at a run whose supervisor is already gone and whose deadline has already passed. The
        // loop read the clock before asking whether the supervisor was gone, so that corpse never reached VanishedAsync's
        // OOM check and an OOM-killed run read TimedOut, which is retried under the same ceiling.
        if (OperatingSystem.IsWindows()) return;

        var launched = await LaunchAsync(ContractSpecs.Sleep(60) with { TimeoutSeconds = 30 });
        var cgroupRoot = Directory.CreateTempSubdirectory("cs-oom-").FullName;

        try
        {
            KillTree(launched.ProcessId);
            await WaitForSupervisorGoneAsync(launched, deadlineStop: false);

            var key = Path.GetFileName(launched.SpoolDirectory);
            if (oomKilled) WriteOomKillCount(cgroupRoot, key);

            CgroupResourceLimit.OomKillCount(cgroupRoot, key).ShouldBe(oomKilled ? 1 : 0, "fixture check: the counter the loop will read through ExitStatusFor must say what this row stages");

            using var cgroup = RuntimeSettings.Override(s => s with { AgentCgroupRoot = cgroupRoot });
            var handle = launched with { Deadline = DateTimeOffset.UtcNow.AddSeconds(-1), CgroupRunKey = oomKilled ? key : launched.CgroupRunKey };

            var result = await AttachBoundedAsync(handle);

            result.Status.ShouldBe(expected, Why(handle, result, $"a corpse first observed past its deadline (OOM on the counter: {oomKilled}) is classified by how it died"));
            result.ExitCode.ShouldBe(-1);
        }
        finally { await CleanUpGoneRunAsync(launched, cgroupRoot); }
    }

    [Fact]
    public async Task The_observe_loop_still_times_out_and_kills_a_live_supervisor_past_its_deadline()
    {
        // Only a corpse is left to VanishedAsync: the clock stays the authority over a supervisor that is still running. The
        // launch's own deadline is 120 s away, beyond the 60 s this test allows the loop, so no controller's stop record can
        // settle the run in time — only the observer's clock can.
        if (OperatingSystem.IsWindows()) return;

        var launched = await LaunchAsync(ContractSpecs.Sleep(300) with { TimeoutSeconds = 120 });

        try
        {
            ProcessIsAlive(launched.ProcessId).ShouldBeTrue($"fixture check: the supervisor must be running when the loop first looks; {ProcessLiveness.Describe(launched)}");

            var handle = launched with { Deadline = DateTimeOffset.UtcNow.AddSeconds(-1) };
            var result = await AttachBoundedAsync(handle);
            for (var i = 0; i < 100 && ProcessIsAlive(handle.ProcessId); i++) await Task.Delay(50);

            result.Status.ShouldBe(SandboxStatus.TimedOut, Why(handle, result, "a supervisor still running past its deadline is the observer clock's to stop"));
            ProcessIsAlive(handle.ProcessId).ShouldBeFalse(Why(handle, result, "the clock kill must leave no live supervisor"));
        }
        finally { KillTree(launched.ProcessId); }
    }

    /// <summary>The observe loop, bounded: one that never settles the run fails naming it instead of hanging the suite (Rule 12.10).</summary>
    private async Task<SandboxResult> AttachBoundedAsync(SandboxHandle handle)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        try { return (await AttachCollectAsync(handle, bound.Token)).Result; }
        catch (OperationCanceledException) when (bound.IsCancellationRequested) { throw new Xunit.Sdk.XunitException($"the observe loop did not settle the run within 60 s; {ProcessLiveness.Describe(handle)}"); }
    }

    /// <summary>Wait for the supervisor to be gone — and, for a deadline kill, for the controllers' stop record that precedes their kill (RunnerHost Stop writes it first).</summary>
    private static async Task WaitForSupervisorGoneAsync(SandboxHandle handle, bool deadlineStop)
    {
        var stop = Path.Combine(NativeLaunchFiles.DirectoryFor(handle.SpoolDirectory), NativeLaunchProtocol.StopFile);

        for (var i = 0; i < 400 && (ProcessIsAlive(handle.ProcessId) || deadlineStop && !File.Exists(stop)); i++) await Task.Delay(50);

        ProcessIsAlive(handle.ProcessId).ShouldBeFalse($"the supervisor must be gone within 20 s before it is classified; {ProcessLiveness.Describe(handle)}");
        File.Exists(stop).ShouldBe(deadlineStop, $"only the controllers' own deadline stop writes {stop}; {ProcessLiveness.DescribeBootstrap(handle.SpoolDirectory)}");
    }

    /// <summary>The kernel's record of a cgroup OOM kill (<c>memory.events</c>), written where ExitStatusFor reads it for a run capped under <paramref name="cgroupRoot"/>.</summary>
    private static void WriteOomKillCount(string cgroupRoot, string runKey)
    {
        var leaf = Directory.CreateDirectory(CgroupResourcePlan.PathFor(cgroupRoot, runKey)).FullName;
        File.WriteAllText(Path.Combine(leaf, "memory.events"), "low 0\nhigh 0\nmax 1\noom 1\noom_kill 1\n");
    }

    /// <summary>Rule 12.3 on every path: terminate the launch through its own bound handle (a birth-key-checked kill, a no-op for a tree already gone), then drop the stand-in cgroup root.</summary>
    private async Task CleanUpGoneRunAsync(SandboxHandle launched, string cgroupRoot)
    {
        await _runner.TerminateAsync(launched, CancellationToken.None);

        try { Directory.Delete(cgroupRoot, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Probe_refuses_to_answer_liveness_for_a_handle_another_host_minted()
    {
        if (OperatingSystem.IsWindows()) return;

        // The multi-worker loss case: worker B sweeps a run worker A launched. A's supervisor pid is a number in A's
        // process namespace — looked up on B it resolves nothing (a LIVE run read as Gone, then abandoned) or an
        // UNRELATED local process wearing the same number. B must decline the question, not answer it wrongly.
        var handle = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });

        (await _runner.ProbeAsync(handle, default)).State.ShouldBe(SandboxRunState.Running,
            "the same-host path is unchanged: this worker minted the handle, so its pid is still the answer");

        var foreign = handle with { LaunchHost = handle.LaunchHost + "-another-worker" };

        (await _runner.ProbeAsync(foreign, default)).State.ShouldBe(SandboxRunState.Indeterminate,
            "a pid is meaningless outside the host that minted it — this worker must report that it cannot tell, never Gone");

        KillTree(handle.ProcessId);
    }

    [Fact]
    public async Task Probe_still_reports_exited_from_a_foreign_handles_exit_marker()
    {
        if (OperatingSystem.IsWindows()) return;

        // The host refusal covers the PID only. The exit marker is a file, so on a shared spool volume it is
        // authoritative from any host — a finished run's outcome must still be salvageable rather than deferred.
        var handle = await LaunchAsync(ContractSpecs.PrintThenExit("x", 7));
        await WaitForExitMarkerAsync(handle);

        var previousHost = Environment.GetEnvironmentVariable(LocalProcessRunner.SandboxHostEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LocalProcessRunner.SandboxHostEnvVar, "another-worker");
            var probe = await _runner.ProbeAsync(handle, default);
            probe.State.ShouldBe(SandboxRunState.Exited, "a foreign reader can recover the bound marker without changing the host identity that minted it");
            probe.ExitCode.ShouldBe(7);
        }
        finally { Environment.SetEnvironmentVariable(LocalProcessRunner.SandboxHostEnvVar, previousHost); }
    }

    [Theory]
    [InlineData(false)]   // stamped by THIS worker at launch
    [InlineData(true)]    // an older handle persisted before the stamp existed
    public async Task Probe_answers_from_the_pid_for_a_handle_this_host_owns(bool clearTheStamp)
    {
        if (OperatingSystem.IsWindows()) return;

        var launched = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });
        launched.LaunchHost.ShouldNotBeNullOrWhiteSpace("the launch stamps the host whose namespace the pid belongs to");

        var handle = clearTheStamp ? LegacyProbeProjection(launched) with { LaunchHost = null } : launched;

        (await _runner.ProbeAsync(handle, default)).State.ShouldBe(SandboxRunState.Running,
            $"an unstamped handle keeps the pre-stamp behaviour, so upgrading never makes an in-flight run unanswerable. {ProcessLiveness.Describe(launched)}");

        KillTree(launched.ProcessId);
    }

    [Theory]
    // The LEGACY (pre-native-handle) terminate against real processes. The zombie case is the one that used to lie:
    // this path read liveness with Process.HasExited, which for a tree this process did not start reports a killed-
    // but-unreaped corpse as RUNNING — so a dead tree came back TimedOutWaitingReap, a false warning and a false
    // receipt. Both rows must land on a settled outcome.
    [InlineData(false, SandboxTerminateOutcome.Killed)]
    [InlineData(true, SandboxTerminateOutcome.AlreadyGone)]
    public async Task Legacy_terminate_settles_a_live_tree_and_a_tree_that_was_already_dead(bool killItFirst, SandboxTerminateOutcome expected)
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = LegacyProbeProjection(await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 }));

        if (killItFirst)
        {
            KillTree(handle.ProcessId);
            for (var i = 0; i < 100 && ProcessIsAlive(handle.ProcessId); i++) await Task.Delay(50);
        }

        var result = await _runner.TerminateAsync(handle, default);

        result.Outcome.ShouldBe(expected, $"detail was: {result.Detail}");
        result.IsSettled.ShouldBeTrue("the tree is gone either way; only the question of who killed it differs");
        ProcessIsAlive(handle.ProcessId).ShouldBeFalse();
    }

    [Fact]
    public async Task Legacy_terminate_of_a_handle_another_host_minted_is_skipped_as_not_local()
    {
        if (OperatingSystem.IsWindows()) return;

        var handle = LegacyProbeProjection(await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 })) with { LaunchHost = "another-worker" };

        var result = await _runner.TerminateAsync(handle, default);

        result.Outcome.ShouldBe(SandboxTerminateOutcome.SkippedNotLocal);
        result.Detail.ShouldNotBeNull().ShouldContain("another-worker");
        ProcessIsAlive(handle.ProcessId).ShouldBeTrue("a kill aimed at another host's pid must not be issued here");

        KillTree(handle.ProcessId);
    }

    [Fact]
    public async Task Terminate_does_not_kill_a_local_process_for_a_handle_another_host_minted()
    {
        if (OperatingSystem.IsWindows()) return;

        // Worse than a wrong liveness read: killing by a FOREIGN pid reaches whatever local process happens to wear
        // that number (the start-time guard is skipped on any handle with no recorded start time). Refuse outright.
        var handle = await LaunchAsync(ContractSpecs.Sleep(10) with { TimeoutSeconds = 30 });

        await _runner.TerminateAsync(handle with { LaunchHost = "another-worker", ProcessStartTimeUtc = null }, default);

        ProcessIsAlive(handle.ProcessId).ShouldBeTrue(
            "a kill aimed at another host's pid must not be issued here — on this host that number is somebody else's process");

        KillTree(handle.ProcessId);
    }

    [Fact]
    public void Sandbox_host_override_env_var_name_is_pinned()
    {
        // Rule 8: an operator whose topology makes MachineName the wrong identity (workers sharing one pid namespace
        // under different hostnames) pins the host through this name. Renaming it silently splits their fleet into
        // hosts that refuse to answer for each other's runs.
        LocalProcessRunner.SandboxHostEnvVar.ShouldBe("CODESPACE_AGENT_SANDBOX_HOST");
    }

    [Fact]
    public void BuildDurableStartInfo_wraps_the_command_in_a_sh_supervisor_pointing_at_the_spool()
    {
        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", Args = new[] { "--flag", "value" } }, "/tmp/spool-x");

        // On Linux the supervisor is launched under `setsid` (a new session, so it survives a group signal) with
        // /bin/sh as setsid's first arg; on macOS dev there's no setsid binary, so /bin/sh runs directly. Either
        // way the `-c <script> sh <command> <args...>` tail is identical — assert from the shared "-c" anchor.
        if (OperatingSystem.IsLinux())
        {
            info.FileName.ShouldBe("setsid");
            info.ArgumentList[0].ShouldBe("/bin/sh");
        }
        else
        {
            info.FileName.ShouldBe("/bin/sh");
        }

        var c = info.ArgumentList.IndexOf("-c");
        c.ShouldBeGreaterThanOrEqualTo(0, "the supervisor is invoked via sh -c");
        var script = info.ArgumentList[c + 1];
        info.ArgumentList[c + 2].ShouldBe("sh");                       // $0 — the script reads the real command from "$@"
        script.Contains("unset CSP_PID CSP_OUT CSP_ERR CSP_EXIT CSP_LOG_COPY_STATUS", StringComparison.Ordinal).ShouldBeTrue("the child never inherits host spool paths or status-marker authority");
        script.Contains("out_status=$?", StringComparison.Ordinal).ShouldBeTrue("stdout copier success is captured before any host seal can be authorized");
        script.Contains("err_status=$?", StringComparison.Ordinal).ShouldBeTrue("stderr copier success is captured before any host seal can be authorized");
        script.Contains("logs.sealed", StringComparison.Ordinal).ShouldBeFalse("only the host runner, never the child-side script, can mint the final source seal");

        // "$@" is the command, possibly wrapped by prlimit (resource caps, outermost) and/or bwrap (confinement),
        // each terminated by `--`. The REAL command is invariably the trailing tokens, however many wrappers precede.
        var afterDollarZero = info.ArgumentList.Skip(c + 3).ToList();
        // The real command is always the trailing tokens, after any prlimit/bwrap wrappers.
        afterDollarZero.TakeLast(3).ShouldBe(new[] { "mycmd", "--flag", "value" });

        if (BubblewrapSandbox.Available is null && ProcessRlimits.Available is null)
            afterDollarZero.ShouldBe(new[] { "mycmd", "--flag", "value" });   // unconfined + uncapped: command runs directly
        else
            afterDollarZero[0].ShouldNotBe("mycmd", "when this host can sandbox (bwrap) or cap (prlimit), the command is wrapped, not run bare");

        info.Environment["CSP_OUT"].ShouldBe(Path.Combine("/tmp/spool-x", "out.log"));
        info.Environment["CSP_ERR"].ShouldBe(Path.Combine("/tmp/spool-x", "err.log"));
        info.Environment["CSP_EXIT"].ShouldBe(Path.Combine("/tmp/spool-x", "exit"));
        info.Environment["CSP_LOG_COPY_STATUS"].ShouldBe(Path.Combine("/tmp/spool-x", "logs.copy-status"));
        info.Environment["CSP_PID"].ShouldBe(Path.Combine("/tmp/spool-x", "pid"));
    }

    [Fact]
    public void BuildDurableStartInfo_with_resource_caps_disabled_carries_no_prlimit_wrapper()
    {
        // The fix for the live-brain whole-loop false-red: a TRUSTED-fake lane sets MaxProcesses=0 + MaxFileSizeMb=0
        // (via CODESPACE_AGENT_MAX_PROCESSES / _MAX_FILE_MB) so ProcessRlimits.Wrap returns the command UNCHANGED — NO
        // prlimit wrapper. RLIMIT_NPROC is per-UID; on a plain unprivileged shared host it counts the runner's whole
        // process table, so under the supervisor's CONCURRENT multi-agent fan-out a 4096 cap starves the agents' fork()s
        // → signal-kills (Status=Failed) and fork-starved git captures (Succeeded with realPatches=0). Disabling the
        // caps removes that wrapper entirely; this pins that wiring so a future default can't silently re-arm it.
        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", Args = new[] { "--flag", "value" }, MaxProcesses = 0, MaxFileSizeMb = 0 }, "/tmp/spool-caps");

        info.ArgumentList.Any(a => a.Contains("prlimit")).ShouldBeFalse(
            "with both resource caps disabled the durable command must carry NO prlimit wrapper (else a per-UID rlimit can signal-kill or fork-starve a trusted fake on a shared host)");

        // The real command still trails (bwrap may still wrap it when confinement is available; only prlimit is gone).
        info.ArgumentList.TakeLast(3).ShouldBe(new[] { "mycmd", "--flag", "value" });
    }

    [Fact]
    public void BuildDurableStartInfo_runs_the_chain_inside_the_cgroup_self_add_OUTERMOST_before_egress()
    {
        // B4 wiring: the cgroup self-add prefix must wrap the WHOLE chain — outermost, BEFORE the egress netns prefix —
        // so the cgroup.procs write happens on the host before entering the netns and the entire subtree is capped.
        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", Args = new[] { "value" } }, "/tmp/spool-cg",
            egressExecPrefix: new[] { "EGRESS", "y" },
            cgroupExecPrefix: new[] { "CGSELF", "x" });

        var c = info.ArgumentList.IndexOf("-c");
        var afterDollarZero = info.ArgumentList.Skip(c + 3).ToList();   // after `-c <script> sh`

        afterDollarZero.Take(4).ShouldBe(new[] { "CGSELF", "x", "EGRESS", "y" }, "cgroup self-add is OUTERMOST, then the egress netns prefix");
        afterDollarZero.TakeLast(2).ShouldBe(new[] { "mycmd", "value" }, "the real command still trails the wrappers");
    }

    [Fact]
    public void BuildDurableStartInfo_with_no_cgroup_prefix_is_byte_identical_to_before_the_knob()
    {
        // Non-breaking: an absent/empty cgroup prefix (the default — no cap requested / no delegated root) produces the
        // EXACT same argv as a call that never passed the parameter.
        var spec = new SandboxSpec { Command = "mycmd", Args = new[] { "value" } };

        var before = LocalProcessRunner.BuildDurableStartInfo(spec, "/tmp/spool-bi");
        var withEmptyCgroup = LocalProcessRunner.BuildDurableStartInfo(spec, "/tmp/spool-bi", null, Array.Empty<string>());

        withEmptyCgroup.ArgumentList.ShouldBe(before.ArgumentList);
    }


    [Fact]
    public void BuildDurableStartInfo_keeps_the_spool_env_vars_through_a_scrub()
    {
        // The spool paths are added AFTER ApplyEnvironment, so a scrub's Clear() can't drop them — otherwise a
        // scrubbed run would have nowhere to write its output.
        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd" }, "/tmp/spool-y");

        info.Environment.ShouldContainKey("CSP_OUT");
        info.Environment.ShouldContainKey("CSP_ERR");
        info.Environment.ShouldContainKey("CSP_EXIT");
        info.Environment.ShouldContainKey("CSP_LOG_COPY_STATUS");
        info.Environment.ShouldContainKey("CSP_PID");
    }

    [Fact]
    public void BuildDurableStartInfo_keeps_the_non_interactive_defaults_through_the_scrub()
    {
        // C1 is injected at the SHARED ApplyEnvironment choke point, so the durable/bwrap path must carry the
        // non-interactive defaults too (the bwrap argv has no --clearenv → the confined child inherits this env).
        // Guards the durable half of the "one choke point covers both paths" claim against a future reorder of the
        // post-Clear() env assembly — mirrors the spool-env precedent above.
        var info = LocalProcessRunner.BuildDurableStartInfo(new SandboxSpec { Command = "mycmd" }, "/tmp/spool-noninteractive");

        foreach (var (key, value) in NonInteractiveEnv.Defaults)
            info.Environment[key].ShouldBe(value, $"{key} must survive the durable assembly so the bwrap child auto-defaults a prompt");
    }

    [Fact]
    public void BuildDurableStartInfo_points_config_home_env_vars_at_one_fresh_isolated_dir_under_the_spool()
    {
        // A config-isolating harness (Claude Code / Codex) asks for its config-dir var to be redirected so a
        // shelled-out CLI never reads the operator's ~/.claude / ~/.codex. The runner points every requested
        // name at ONE fresh dir under the spool (created here, reaped with the spool dir).
        var spool = Path.Combine(Path.GetTempPath(), "codespace-cfg-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(spool);

        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR", "CODEX_HOME" } }, spool);

        var expected = Path.Combine(spool, "agent-home");
        info.Environment["CLAUDE_CONFIG_DIR"].ShouldBe(expected);
        info.Environment["CODEX_HOME"].ShouldBe(expected, "every requested name points at the single isolated home");
        Directory.Exists(expected).ShouldBeTrue("the home is created so the CLI initializes a clean config there");
    }

    [Fact]
    public void BuildDurableStartInfo_adds_no_config_home_when_a_harness_requests_none()
    {
        var info = LocalProcessRunner.BuildDurableStartInfo(new SandboxSpec { Command = "mycmd" }, "/tmp/spool-noconfig");

        info.Environment.ShouldNotContainKey("CLAUDE_CONFIG_DIR");
        Directory.Exists(Path.Combine("/tmp/spool-noconfig", "agent-home")).ShouldBeFalse("no isolation requested → no per-run config home");
    }

    // ─── MCP wiring: the runner writes the declaration 0600 into config-home + binds the socket (Slice 4) ────

    // The harness renders the Content (FIX 3 — runner writes dumb bytes); here we bake a representative .mcp.json so the
    // write/bind tests have realistic content carrying the socket + token.
    private static McpServerWiring Wiring(string socketPath) => new()
    {
        RelativeFileName = ".mcp.json",
        Content = McpDeclarationWriter.RenderClaudeJson(new McpDeclarationContext { ProxyCommand = "/abs/codespace-mcp", SocketPath = socketPath, Token = "tok-xyz", ServerName = "codespace" }),
        SocketPath = socketPath,
    };

    /// <summary>A spec carrying only what the declaration writer reads: the wiring, and whether the harness is POINTED at its declaration (Claude Code's --mcp-config) — which is what decides whether the file's name may be randomised.</summary>
    private static SandboxSpec SpecWith(McpServerWiring? wiring, bool pointedAtDeclaration = false) => new()
    {
        Command = "agent",
        Mcp = wiring,
        McpDeclarationArgs = pointedAtDeclaration ? new[] { "--mcp-config", SandboxSpec.McpDeclarationPathToken } : Array.Empty<string>(),
    };

    [Fact]
    public void WriteMcpDeclaration_writes_the_rendered_server_into_the_config_home()
    {
        var configHome = TempDir();

        LocalProcessRunner.WriteMcpDeclaration(SpecWith(Wiring("/tmp/cs/mcp.sock")), configHome);

        var path = Path.Combine(configHome, ".mcp.json");
        File.Exists(path).ShouldBeTrue("the declaration is written at its config-home-relative path");

        var json = File.ReadAllText(path);
        json.ShouldContain("codespace-mcp");
        json.ShouldContain("/tmp/cs/mcp.sock");
        json.ShouldContain("tok-xyz", customMessage: "the run token rides the declaration so the proxy authenticates");
    }

    [Fact]
    public void The_claude_argv_loads_the_declaration_at_exactly_the_path_the_runner_wrote_it_to()
    {
        // The drift guard for the fix: ONE value — WriteMcpDeclaration's return — is both where the bytes landed and
        // what the CLI is told to load. A future change to the config-home layout moves both together or reds here.
        var configHome = TempDir();
        var task = new AgentTask
        {
            Goal = "Fix the failing billing tests",
            Harness = ClaudeCodeHarness.HarnessKind,
            WorkspaceDirectory = "/tmp/ws",
            Permissions = new AgentPermissions(),
            TimeoutSeconds = 900,
        };
        var spec = new ClaudeCodeHarness().BuildInvocation(task) with { Mcp = Wiring("/tmp/cs/mcp.sock") };

        var written = LocalProcessRunner.WriteMcpDeclaration(spec, configHome);
        var argv = LocalProcessRunner.ArgsWithMcpDeclaration(spec, written);

        Path.GetDirectoryName(written).ShouldBe(configHome, "the declaration still lands in the per-run config-home");
        written.ShouldNotBe(Path.Combine(configHome, ".mcp.json"), "a harness POINTED at its declaration gets an unguessable name — a fixed one inside a run-id-derived directory is a location anything holding the run id can name");

        var at = argv.ToList().IndexOf("--mcp-config");
        at.ShouldBeGreaterThanOrEqualTo(0, "the claude CLI never discovers a declaration inside CLAUDE_CONFIG_DIR — it has to be pointed at it");
        argv[at + 1].ShouldBe(written, "the argv names EXACTLY the file the runner wrote — not a second, independently-computed path");
        File.Exists(argv[at + 1]).ShouldBeTrue("a --mcp-config path that does not exist is a hard CLI startup error");
        argv[at + 2].ShouldBe("--strict-mcp-config", "terminates the variadic --mcp-config AND shuts out the target repo's own untrusted .mcp.json");

        // Position: ahead of the harness's own args, which follow unchanged and end on a flag — the prompt is on stdin,
        // so there is no trailing positional for the variadic value list to swallow as a config path.
        argv[0].ShouldBe("--mcp-config");
        argv[3].ShouldBe("--print", "the harness's own argv follows, unchanged");
        argv[^2].ShouldBe("--permission-mode", "the harness's argv ends on its last flag");
        argv.ShouldNotContain("Fix the failing billing tests", "the goal rides stdin, never the argv");
    }

    [Fact]
    public void A_launch_that_writes_no_declaration_carries_no_mcp_config_flag_at_all()
    {
        // A --mcp-config pointing at a missing file is a HARD startup error, so a fabric-less run (no wiring, or a
        // deployment whose proxy binary is absent) must carry NO flag — its honest degradation is tool-less, not dead.
        var configHome = TempDir();
        var task = new AgentTask
        {
            Goal = "Fix the failing billing tests",
            Harness = ClaudeCodeHarness.HarnessKind,
            WorkspaceDirectory = "/tmp/ws",
            Permissions = new AgentPermissions(),
            TimeoutSeconds = 900,
        };
        var spec = new ClaudeCodeHarness().BuildInvocation(task);

        var argv = LocalProcessRunner.ArgsWithMcpDeclaration(spec, LocalProcessRunner.WriteMcpDeclaration(spec, configHome));

        argv.ShouldBe(spec.Args, "no declaration written ⇒ argv byte-identical to the harness's own");
    }

    [Fact]
    public void The_codex_argv_is_untouched_because_that_cli_reads_its_declaration_out_of_its_config_home()
    {
        var configHome = TempDir();
        var task = new AgentTask
        {
            Goal = "Fix the failing billing tests",
            Harness = CodexHarness.HarnessKind,
            WorkspaceDirectory = "/tmp/ws",
            Permissions = new AgentPermissions(),
            TimeoutSeconds = 900,
        };
        var wiring = new McpServerWiring
        {
            RelativeFileName = "config.toml",
            Content = McpDeclarationWriter.RenderCodexToml(new McpDeclarationContext { ProxyCommand = "/abs/codespace-mcp", SocketPath = "/tmp/cs/mcp.sock", Token = "tok-xyz", ServerName = "codespace" }),
            SocketPath = "/tmp/cs/mcp.sock",
        };
        var spec = new CodexHarness().BuildInvocation(task) with { Mcp = wiring };

        spec.McpDeclarationArgs.ShouldBeEmpty("Codex loads CODEX_HOME/config.toml natively — pointing at it would be a second, driftable source");

        var written = LocalProcessRunner.WriteMcpDeclaration(spec, configHome);
        var argv = LocalProcessRunner.ArgsWithMcpDeclaration(spec, written);

        written.ShouldBe(Path.Combine(configHome, "config.toml"), "a harness that DISCOVERS its declaration by a fixed name owns that name — randomising it would simply hide the file from the CLI");
        argv.ShouldBe(spec.Args, "the codex invocation is byte-identical — this fix touches only the harness that must be pointed at its declaration");
    }

    [Fact]
    public void WriteMcpDeclaration_writes_the_declaration_owner_only_0600()
    {
        if (OperatingSystem.IsWindows()) return;   // unix file modes don't apply

        var configHome = TempDir();

        LocalProcessRunner.WriteMcpDeclaration(SpecWith(Wiring("/tmp/cs/mcp.sock")), configHome);

        // The token lives in this file, so it must NOT be group/other-readable.
        var mode = File.GetUnixFileMode(Path.Combine(configHome, ".mcp.json"));
        mode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, customMessage: "the token-bearing declaration must be 0600");
    }

    [Fact]
    public void WriteMcpDeclaration_is_a_no_op_when_there_is_no_wiring_or_no_config_home()
    {
        var configHome = TempDir();

        // No wiring → nothing written (a run without the tool fabric).
        LocalProcessRunner.WriteMcpDeclaration(SpecWith(null), configHome);
        File.Exists(Path.Combine(configHome, ".mcp.json")).ShouldBeFalse("no wiring → no declaration");

        // No config-home → nowhere harness-isolated to put it → no-op (must not throw).
        Should.NotThrow(() => LocalProcessRunner.WriteMcpDeclaration(SpecWith(Wiring("/tmp/cs/mcp.sock")), null));
    }

    [Fact]
    public void A_pointed_at_declaration_gets_an_unguessable_name_a_second_launch_never_repeats()
    {
        // The declaration carries the run's LIVE capability token. Its directory is derived from the run id — which is
        // not a secret (it travels in URLs, events and artifacts) — so a fixed name inside it is a path anything holding
        // the id can name and read. Two launches into the SAME config-home must therefore produce two different names,
        // and neither may be the harness's own literal.
        var configHome = TempDir();

        var first = LocalProcessRunner.WriteMcpDeclaration(SpecWith(Wiring("/tmp/cs/a"), pointedAtDeclaration: true), configHome);
        var second = LocalProcessRunner.WriteMcpDeclaration(SpecWith(Wiring("/tmp/cs/b"), pointedAtDeclaration: true), configHome);

        first.ShouldNotBe(second, "a name that repeats across launches is a name that can be predicted from a previous one");
        Path.GetFileName(first).ShouldNotBe(".mcp.json", "the harness's literal name is exactly the predictable one this replaces");
        Path.GetExtension(first).ShouldBe(".json", "the extension is preserved — the CLI is handed a real path either way");
        File.Exists(first!).ShouldBeTrue();
        File.Exists(second!).ShouldBeTrue();
    }

    [Fact]
    public void WriteConfigHomeFiles_writes_each_file_at_its_relative_path()
    {
        var configHome = TempDir();

        LocalProcessRunner.WriteConfigHomeFiles(new[]
        {
            new ConfigHomeFile { RelativePath = "skills/tdd/SKILL.md", Content = "tdd body" },
            new ConfigHomeFile { RelativePath = "skills/debug/SKILL.md", Content = "debug body" },
        }, configHome);

        File.ReadAllText(Path.Combine(configHome, "skills", "tdd", "SKILL.md")).ShouldBe("tdd body");
        File.ReadAllText(Path.Combine(configHome, "skills", "debug", "SKILL.md")).ShouldBe("debug body");
    }

    [Fact]
    public void WriteConfigHomeFiles_skips_a_path_that_escapes_the_config_home()
    {
        var configHome = TempDir();

        LocalProcessRunner.WriteConfigHomeFiles(new[] { new ConfigHomeFile { RelativePath = "../escape/SKILL.md", Content = "x" } }, configHome);

        File.Exists(Path.Combine(Path.GetDirectoryName(configHome)!, "escape", "SKILL.md"))
            .ShouldBeFalse("a config-home-escaping relative path is skipped — the runner is the last gate before a write");
    }

    [Fact]
    public void WriteConfigHomeFiles_marks_an_executable_file_executable_and_leaves_others_read_write()
    {
        if (OperatingSystem.IsWindows()) return;

        var configHome = TempDir();

        LocalProcessRunner.WriteConfigHomeFiles(new[]
        {
            new ConfigHomeFile { RelativePath = "hooks/stop-acceptance-check.sh", Content = "#!/bin/sh\nexit 0\n", IsExecutable = true },
            new ConfigHomeFile { RelativePath = "settings.json", Content = "{}" },
        }, configHome);

        var scriptMode = File.GetUnixFileMode(Path.Combine(configHome, "hooks", "stop-acceptance-check.sh"));
        scriptMode.HasFlag(UnixFileMode.UserExecute).ShouldBeTrue(
            "both CLIs invoke the hook by direct command path (\"$CONFIG_DIR\"/hooks/…), which execs the file itself — without +x the shell exits 126 and the hook silently never runs");

        var settingsMode = File.GetUnixFileMode(Path.Combine(configHome, "settings.json"));
        settingsMode.HasFlag(UnixFileMode.UserExecute).ShouldBeFalse("a plain config file stays non-executable — the flag rides per-file, never blanket");
    }

    [Fact]
    public void WriteConfigHomeFiles_is_a_no_op_without_files_or_config_home()
    {
        var configHome = TempDir();

        Should.NotThrow(() => LocalProcessRunner.WriteConfigHomeFiles(Array.Empty<ConfigHomeFile>(), configHome));
        Should.NotThrow(() => LocalProcessRunner.WriteConfigHomeFiles(new[] { new ConfigHomeFile { RelativePath = "skills/x/SKILL.md", Content = "y" } }, null));
    }

    [Fact]
    public void BuildDurableStartInfo_writes_the_mcp_declaration_into_the_config_home_when_wired()
    {
        var spool = Path.Combine(Path.GetTempPath(), "codespace-mcp-decl-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(spool);

        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "claude", ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR" }, Mcp = Wiring("/tmp/cs/mcp.sock") }, spool);

        // The declaration lands in the SAME per-run home the config-dir env var points at. This spec declares no
        // McpDeclarationArgs, so the harness DISCOVERS its declaration by name and keeps the literal one — only a
        // harness that is POINTED at the file gets the unguessable name.
        var home = info.Environment["CLAUDE_CONFIG_DIR"];
        File.Exists(Path.Combine(home!, ".mcp.json")).ShouldBeTrue("the runner writes the declaration into the per-run config-home before launch");
    }

    [Fact]
    public void BuildDurableStartInfo_creates_the_per_run_config_home_owner_only_0700()
    {
        if (OperatingSystem.IsWindows()) return;   // unix file modes don't apply

        // The config-home holds the MCP declaration, which carries the run's live capability token. Leaving the
        // DIRECTORY at whatever the umask happened to be made that token reachable by every other local user on the
        // host — the file's own 0600 does not help if the directory above it is world-readable and the name is known.
        var spool = Path.Combine(Path.GetTempPath(), "codespace-home-mode-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(spool);

        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "claude", ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR" }, Mcp = Wiring("/tmp/cs/mcp.sock") }, spool);

        File.GetUnixFileMode(info.Environment["CLAUDE_CONFIG_DIR"]!)
            .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, customMessage: "the token-bearing config-home must be 0700, exactly as the non-durable command path already makes its own");
    }

    [Fact]
    public void BuildDurableStartInfo_with_no_mcp_wiring_is_byte_identical_to_a_run_without_the_tool_fabric()
    {
        // Flag-OFF byte-identical guarantee: a spec with Mcp=null must produce the EXACT same argv + spool env as the
        // SAME spec built again — no socket bind, no proxy ro-bind, no declaration write. Two builds of the identical
        // Mcp-less spec must match token-for-token (the only source of divergence would be MCP wiring leaking in).
        var spool = Path.Combine(Path.GetTempPath(), "codespace-mcp-off-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(spool);

        SandboxSpec Spec() => new() { Command = "claude", WorkingDirectory = spool, ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR" } };

        var a = LocalProcessRunner.BuildDurableStartInfo(Spec(), spool);
        var b = LocalProcessRunner.BuildDurableStartInfo(Spec(), spool);

        a.ArgumentList.ToList().ShouldBe(b.ArgumentList.ToList(), "Mcp=null must add no socket bind / ro-bind — byte-identical argv");

        // And concretely: nothing references the dedicated socket subdir or a proxy bind.
        a.ArgumentList.ShouldNotContain(Path.Combine(spool, "mcp"), customMessage: "Mcp=null must not bind the socket dir");
        Directory.Exists(Path.Combine(spool, "agent-home")).ShouldBeTrue("the config-home itself is still created for a fabric-less run");
        Directory.EnumerateFiles(Path.Combine(spool, "agent-home")).ShouldBeEmpty("Mcp=null must write no declaration");
    }

    // ─── B3.2b: the filtered-egress netns prefix wraps the whole supervisor chain ────────────────────────────────

    [Fact]
    public void BuildDurableStartInfo_runs_the_whole_chain_inside_the_egress_netns_prefix_when_one_is_set()
    {
        // When the durable launch sets up a filtered-egress netns it passes the `ip netns exec <ns>` prefix; the
        // supervisor must run the WHOLE chain (prlimit → bwrap → agent) behind it, so its only egress is the netns filter.
        var prefix = new[] { "ip", "netns", "exec", "cs-egr-deadbeef" };

        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", Args = new[] { "--flag", "value" } }, "/tmp/spool-egr", prefix);

        var c = info.ArgumentList.IndexOf("-c");
        info.ArgumentList[c + 2].ShouldBe("sh");                       // $0 — the script reads the real command from "$@"
        var afterDollarZero = info.ArgumentList.Skip(c + 3).ToList();

        afterDollarZero.Take(4).ShouldBe(prefix, "the netns prefix is OUTERMOST — ahead of any prlimit/bwrap wrapper");
        afterDollarZero.TakeLast(3).ShouldBe(new[] { "mycmd", "--flag", "value" }, "the real command still trails every wrapper");

        if (BubblewrapSandbox.Available is not null)
            info.ArgumentList.ShouldNotContain("--unshare-net", customMessage: "inside a filtered netns bwrap SHARES it (inherits the allowlist filter) — it must never --unshare-net the namespace it was placed in");
    }

    [Fact]
    public void BuildDurableStartInfo_without_an_egress_prefix_preserves_today_network_behaviour()
    {
        // No prefix (null) ⇒ no `ip netns exec`, and a network-OFF run still --unshare-nets under bwrap — today's
        // behaviour preserved byte-for-byte. The netns wiring is inert until an enforceable allowlist sets a prefix.
        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "mycmd", AllowNetwork = false }, "/tmp/spool-noegr");

        info.ArgumentList.ShouldNotContain("netns", customMessage: "no enforceable allowlist ⇒ no netns prefix");

        if (BubblewrapSandbox.Available is not null)
            info.ArgumentList.ShouldContain("--unshare-net", customMessage: "network-off without a netns still severs egress via --unshare-net");
    }

    [Fact]
    public async Task ResolveAllowedIpsBounded_propagates_a_real_cancellation_rather_than_masking_it_as_a_timeout()
    {
        // The bounded resolver converts a TIMEOUT (a black-holed DNS) into a fail-closed setup abort, but a GENUINE run
        // cancellation must propagate as OperationCanceledException (handled as transient by the executor), never be
        // reclassified. A pre-cancelled token + a name (forces the DNS path) exercises the distinction deterministically.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => LocalProcessRunner.ResolveAllowedIpsBoundedAsync(new[] { "example.com" }, cts.Token));
    }

    [Fact]
    public void AppendChildCommand_binds_a_dedicated_socket_dir_NOT_the_spool_dir_so_no_spool_artifacts_leak()
    {
        if (BubblewrapSandbox.Available is null) return;   // bwrap-only: the binds only exist under confinement

        var spool = Path.Combine(Path.GetTempPath(), "codespace-mcp-bind-" + Guid.NewGuid().ToString("N"));
        _spoolDirs.Add(spool);

        // The socket lives in the DEDICATED <spool>/mcp/ subdir (FIX 1) — its parent is that subdir, never the spool dir
        // (which holds out.log/err.log/exit/pid the agent must not read or forge — design §3b / Attack 4). The workspace
        // is its own dir, as in production: a workspace AT the spool would be bound writable over all of it.
        var socketPath = Path.Combine(spool, "mcp", "mcp.sock");
        var workspace = Path.Combine(Path.GetTempPath(), "codespace-mcp-bind-ws-" + Guid.NewGuid().ToString("N"));

        var info = LocalProcessRunner.BuildDurableStartInfo(
            new SandboxSpec { Command = "claude", WorkingDirectory = workspace, ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR" }, Mcp = Wiring(socketPath) }, spool);

        var args = info.ArgumentList.ToList();

        var boundSocketDir = Path.GetDirectoryName(socketPath)!;

        // (a) the socket's dir is mounted exactly once and READ-ONLY (the proxy connects; the agent cannot unlink the
        //     socket or plant a file beside it), and the spool dir is not mounted at all.
        BoundAs(args, boundSocketDir).ShouldBe("--ro-bind-try", "the dedicated MCP socket dir is mounted once, read-only, and never by a writable --bind");
        BoundAs(args, spool).ShouldBeEmpty("the spool dir itself must NOT be bound — that would expose out.log/err.log/exit/pid to the agent");

        // (b) none of the spool artifacts live under the bound dir.
        foreach (var artifact in new[] { "out.log", "err.log", "exit", "pid" })
            File.Exists(Path.Combine(boundSocketDir, artifact)).ShouldBeFalse($"the bound socket dir must not contain the spool artifact {artifact}");
    }

    [Fact]
    public async Task A_launched_process_sees_its_config_home_env_var_pointing_at_an_isolated_spool_dir()
    {
        if (OperatingSystem.IsWindows()) return;

        // End-to-end on a REAL process: the child a config-isolating harness drives must actually SEE its
        // config-dir var set to a fresh per-run dir under the spool — so Claude Code / Codex read only the
        // config we inject, never the operator's personal ~/.claude / ~/.codex.
        var handle = await LaunchAsync(new SandboxSpec
        {
            Command = "/bin/sh",
            Args = new[] { "-c", "printf '%s' \"$CLAUDE_CONFIG_DIR\"" },
            ConfigHomeEnvVars = new[] { "CLAUDE_CONFIG_DIR" },
        });

        var (result, lines) = await AttachCollectAsync(handle);

        result.Status.ShouldBe(SandboxStatus.Success, Why(handle, result));
        var expected = Path.Combine(handle.SpoolDirectory, "agent-home");
        // The child read CLAUDE_CONFIG_DIR set to the isolated per-run home under the spool (not the operator's ~/.claude).
        lines.ShouldBe(new[] { expected });
        Directory.Exists(expected).ShouldBeTrue("the isolated config home exists for the CLI to initialize into");
    }

    [Theory]
    [InlineData("alpha\nbeta\n", "alpha|beta")]       // trailing newline → the empty remainder is dropped
    [InlineData("alpha\nbeta", "alpha|beta")]         // trailing partial (no newline) → kept
    [InlineData("a\r\nb\r\n", "a|b")]                 // CRLF → the CR is trimmed
    [InlineData("solo", "solo")]
    [InlineData("", "")]
    public void SplitLines_splits_drops_trailing_empty_and_trims_cr(string text, string expectedJoined)
    {
        var expected = expectedJoined.Length == 0 ? Array.Empty<string>() : expectedJoined.Split('|');

        LocalProcessRunner.SplitLines(text).ShouldBe(expected);
    }

    [Fact]
    public void ReadNewLines_emits_whole_lines_holds_a_partial_then_drains_it()
    {
        var path = Path.Combine(TempDir(), "out.log");
        File.WriteAllText(path, "a\nb\npar");

        var (lines, offset) = LocalProcessRunner.ReadNewLines(path, 0, drainPartial: false);
        lines.ShouldBe(new[] { "a", "b" });
        offset.ShouldBe(4, "consumed up to the last newline (\"a\\nb\\n\"); the partial \"par\" is held back");

        var (none, held) = LocalProcessRunner.ReadNewLines(path, offset, drainPartial: false);
        none.ShouldBeEmpty("no further whole line yet");
        held.ShouldBe(offset);

        var (drained, end) = LocalProcessRunner.ReadNewLines(path, offset, drainPartial: true);
        drained.ShouldBe(new[] { "par" });   // the final drain emits the trailing partial
        end.ShouldBe(7);
    }

    [Fact]
    public void ReadNewFrames_preserves_the_exact_source_range_of_lf_crlf_and_an_unterminated_tail()
    {
        var path = Path.Combine(TempDir(), "out.log");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("a\r\n你\nlast"));

        var (terminated, offset) = LocalProcessRunner.ReadNewFrames(path, 0, drainPartial: false);

        terminated.Select(frame => (frame.Text, frame.SourceStartOffsetBytes, frame.SourceEndOffsetBytes, frame.IsComplete)).ShouldBe(new[]
        {
            ("a", 0L, 3L, true),
            ("你", 3L, 7L, true),
        });
        offset.ShouldBe(7);

        var (tail, end) = LocalProcessRunner.ReadNewFrames(path, offset, drainPartial: true);

        tail.Select(frame => (frame.Text, frame.SourceStartOffsetBytes, frame.SourceEndOffsetBytes, frame.IsComplete)).ShouldBe(new[]
        {
            ("last", 7L, 11L, true),
        });
        end.ShouldBe(11);
    }

    [Fact]
    public void ReadNewFrames_holds_a_multi_poll_partial_tail_then_keeps_its_original_start()
    {
        var path = Path.Combine(TempDir(), "partial.log");
        File.WriteAllText(path, "par");

        var (none, held) = LocalProcessRunner.ReadNewFrames(path, 0, drainPartial: false);
        none.ShouldBeEmpty();
        held.ShouldBe(0);

        File.AppendAllText(path, "t\r\n");
        var (frame, end) = LocalProcessRunner.ReadNewFrames(path, held, drainPartial: false);

        frame.ShouldHaveSingleItem().ShouldBe(new SandboxOutputFrame("part", 0, 6, true));
        end.ShouldBe(6);
    }

    [Fact]
    public void ReadNewFrames_never_splits_a_utf8_character_at_the_bounded_read_cut()
    {
        const int readChunk = 8 * 1024 * 1024;
        var prefix = new string('x', readChunk - 2);
        var path = Path.Combine(TempDir(), "utf8-boundary.log");
        File.WriteAllText(path, prefix + "你\n");

        var (first, offset) = LocalProcessRunner.ReadNewFrames(path, 0, drainPartial: false);

        first.ShouldHaveSingleItem().ShouldBe(new SandboxOutputFrame(prefix, 0, readChunk - 2, false));
        offset.ShouldBe(readChunk - 2);

        var (continuation, end) = LocalProcessRunner.ReadNewFrames(path, offset, drainPartial: false);
        continuation.ShouldHaveSingleItem().ShouldBe(new SandboxOutputFrame("你", readChunk - 2, readChunk + 2, true));
        continuation[0].Text.ShouldNotContain("�", customMessage: "neither side of a bounded read may decode half a UTF-8 character");
        end.ShouldBe(readChunk + 2);
    }

    [Fact]
    public async Task DrainAllFramesAsync_drains_multi_chunk_output_marking_bounded_cut_incomplete()
    {
        const int readChunk = 8 * 1024 * 1024;
        var prefix = new string('x', readChunk - 2);
        var path = Path.Combine(TempDir(), "multi-chunk-drain.log");
        var bytes = Encoding.UTF8.GetBytes(prefix + "你tail\nshort line\nfinal-partial");
        File.WriteAllBytes(path, bytes);

        var frames = new List<SandboxOutputFrame>();
        var end = await LocalProcessRunner.DrainAllFramesAsync(path, 0, (frame, _) => { frames.Add(frame); return Task.CompletedTask; }, CancellationToken.None);

        end.ShouldBe(bytes.Length);
        frames.Count.ShouldBe(4);
        frames[0].ShouldBe(new SandboxOutputFrame(prefix, 0, readChunk - 2, false));
        frames[1].ShouldBe(new SandboxOutputFrame("你tail", readChunk - 2, readChunk + 6, true));
        frames[2].ShouldBe(new SandboxOutputFrame("short line", readChunk + 6, readChunk + 17, true));
        frames[3].ShouldBe(new SandboxOutputFrame("final-partial", readChunk + 17, bytes.Length, true));
    }

    [Fact]
    public async Task DrainAllFramesAsync_stops_immediately_when_callback_cancels_token_without_throwing()
    {
        var path = Path.Combine(TempDir(), "cancel-drain.log");
        File.WriteAllText(path, "line-0\nline-1\nline-2\nline-3\n");

        using var cts = new CancellationTokenSource();
        var delivered = new List<string>();
        var checkpoints = new List<long>();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            LocalProcessRunner.DrainAllFramesAsync(
                path,
                0,
                (frame, _) =>
                {
                    delivered.Add(frame.Text);
                    cts.Cancel(); // Return normally after cancelling token.
                    return Task.CompletedTask;
                },
                cts.Token,
                (offset, _) =>
                {
                    checkpoints.Add(offset);
                    return Task.CompletedTask;
                }));

        delivered.ShouldBe(["line-0"], "frames after cancellation must never be delivered");
        checkpoints.ShouldBeEmpty("cancelled batch must not advance checkpoint");
    }

    [Fact]
    public async Task DrainAllFramesAsync_stops_and_skips_checkpoint_when_callback_cancels_on_last_frame()
    {
        var path = Path.Combine(TempDir(), "cancel-last-frame.log");
        File.WriteAllText(path, "only-line\n");

        using var cts = new CancellationTokenSource();
        var delivered = new List<string>();
        var checkpoints = new List<long>();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            LocalProcessRunner.DrainAllFramesAsync(
                path,
                0,
                (frame, _) =>
                {
                    delivered.Add(frame.Text);
                    cts.Cancel(); // Cancel on the final frame without throwing.
                    return Task.CompletedTask;
                },
                cts.Token,
                (offset, _) =>
                {
                    checkpoints.Add(offset);
                    return Task.CompletedTask;
                }));

        delivered.ShouldBe(["only-line"]);
        checkpoints.ShouldBeEmpty("cancelling on the last frame must not checkpoint or return normally");
    }

    [Fact]
    public async Task DrainAllFramesAsync_checkpoints_each_complete_batch_and_defers_across_mid_line_cut()
    {
        const int readChunk = 8 * 1024 * 1024;
        var path = Path.Combine(TempDir(), "checkpoint-drain.log");
        // Batch 1 (complete lines ending at ~5 MiB) + Batch 2 (long > 8 MiB line cut mid-line) + Batch 3 (continuation + tail).
        var part1 = new string('a', 5 * 1024 * 1024) + "\n";
        var part2 = new string('b', readChunk + 16) + "\n";
        var part3 = "tail-line\n";
        var bytes = Encoding.UTF8.GetBytes(part1 + part2 + part3);
        File.WriteAllBytes(path, bytes);

        var frames = new List<SandboxOutputFrame>();
        var checkpoints = new List<long>();

        var end = await LocalProcessRunner.DrainAllFramesAsync(
            path,
            0,
            (frame, _) =>
            {
                frames.Add(frame);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (offset, _) =>
            {
                checkpoints.Add(offset);
                return Task.CompletedTask;
            });

        end.ShouldBe(bytes.Length);
        // Checkpoint 1 landed right after part1 (complete line), NOT mid-cut of part2, then final checkpoint at EOF.
        checkpoints.Count.ShouldBe(2);
        checkpoints[0].ShouldBe(Encoding.UTF8.GetByteCount(part1));
        checkpoints[1].ShouldBe(bytes.Length);
        frames.Count(f => !f.IsComplete).ShouldBe(1);
    }

    [Fact]
    public async Task DrainAllFramesAsync_throws_when_final_checkpoint_cancels_token_without_throwing()
    {
        var path = Path.Combine(TempDir(), "cancel-final-checkpoint.log");
        var bytes = Encoding.UTF8.GetBytes("only-line\n");
        File.WriteAllBytes(path, bytes);

        using var cts = new CancellationTokenSource();
        var delivered = new List<string>();
        var checkpoints = new List<long>();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            LocalProcessRunner.DrainAllFramesAsync(
                path,
                0,
                (frame, _) =>
                {
                    delivered.Add(frame.Text);
                    return Task.CompletedTask;
                },
                cts.Token,
                (offset, _) =>
                {
                    checkpoints.Add(offset);
                    cts.Cancel(); // Cancel inside the final EOF checkpoint and return normally.
                    return Task.CompletedTask;
                }));

        delivered.ShouldBe(["only-line"]);
        checkpoints.ShouldBe([bytes.Length]);
    }

    [Fact]
    public async Task AttachAsync_throws_when_checkpoint_cancels_token_without_throwing_on_exited_spool()
    {
        if (OperatingSystem.IsWindows()) return;

        var spoolDir = TempDir();
        var bytes = Encoding.UTF8.GetBytes("only-line\n");
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), bytes);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480098,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        using var cts = new CancellationTokenSource();
        var checkpoints = new List<long>();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            _runner.AttachAsync(
                handle,
                (_, _) => Task.CompletedTask,
                cts.Token,
                (offset, _) =>
                {
                    checkpoints.Add(offset);
                    cts.Cancel(); // Cancel inside live checkpoint and return normally before exit completion runs.
                    return Task.CompletedTask;
                }));

        checkpoints.ShouldBe([bytes.Length]);
    }

    [Fact]
    public async Task AttachAsync_defers_checkpoint_on_partial_first_line_and_redacts_split_secret_after_reattach()
    {
        if (OperatingSystem.IsWindows()) return;

        const int readChunk = 8 * 1024 * 1024;
        const string secret = "sk-attach-split-boundary-9f2a7c4e1b8d6035";
        var redactor = new SecretRedactor([secret]);

        // First line exceeds 8 MiB with the secret straddling the first read-chunk boundary (12 chars before the cut).
        var spoolDir = TempDir();
        var line1Prefix = new string('x', readChunk - 12);
        var content = line1Prefix + secret + "\npost-line\n";
        var bytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), bytes);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480099,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        // Observer 1 enters through real AttachAsync:
        //   - Frame 0 is the partial first chunk (IsComplete = false). Processing it returns normally so the live
        //     loop reaches its checkpoint decision immediately afterward — which MUST skip checkpointing mid-line.
        //   - Frame 1 simulates a worker interruption right before the continuation is processed.
        using var interruptCts = new CancellationTokenSource();
        var firstStream = redactor.CreateFrameStream();
        var firstRedacted = new List<string>();
        var firstCheckpoints = new List<long>();
        var observedFrames = 0;

        await Should.ThrowAsync<OperationCanceledException>(() =>
            _runner.AttachAsync(
                handle,
                (frame, _) =>
                {
                    observedFrames++;
                    if (observedFrames == 1)
                    {
                        frame.IsComplete.ShouldBeFalse("first >8 MiB chunk ends mid-line");
                        firstRedacted.Add(firstStream.Redact(frame.Text, frame.IsComplete));
                        return Task.CompletedTask;
                    }

                    interruptCts.Cancel();
                    throw new OperationCanceledException(interruptCts.Token);
                },
                interruptCts.Token,
                (offset, _) =>
                {
                    firstCheckpoints.Add(offset);
                    return Task.CompletedTask;
                }));

        firstCheckpoints.ShouldBeEmpty("AttachAsync must not persist a mid-line checkpoint when the batch ends incomplete");
        var persistedOffset = firstCheckpoints.LastOrDefault();
        persistedOffset.ShouldBe(0);

        // Observer 2 re-attaches from the persisted offset (0) with a fresh redaction stream (empty carry).
        var secondStream = redactor.CreateFrameStream();
        var secondRedacted = new List<string>();
        var secondCheckpoints = new List<long>();

        var result = await _runner.AttachAsync(
            handle with { StdoutOffset = persistedOffset },
            (frame, _) =>
            {
                secondRedacted.Add(secondStream.Redact(frame.Text, frame.IsComplete));
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (offset, _) =>
            {
                secondCheckpoints.Add(offset);
                return Task.CompletedTask;
            });

        result.Status.ShouldBe(SandboxStatus.Success);
        secondCheckpoints.ShouldBe([bytes.Length], "checkpoint advances only once the complete-line boundary is reached");
        secondRedacted.Count.ShouldBe(3);
        string.Concat(secondRedacted[0], secondRedacted[1]).ShouldBe(line1Prefix + SecretRedactor.Placeholder);
        secondRedacted[2].ShouldBe("post-line");

        foreach (var emitted in firstRedacted.Concat(secondRedacted))
            for (var start = 0; start + 6 <= secret.Length; start++)
                emitted.Contains(secret.Substring(start, 6), StringComparison.Ordinal)
                    .ShouldBeFalse($"no fragment of the split secret ('{secret.Substring(start, 6)}') may leak across restart");
    }

    [Fact]
    public void ReplayFrames_replays_exact_bounded_prefix_including_multi_chunk_and_unterminated_eof()
    {
        const int readChunk = 8 * 1024 * 1024;
        var spoolDir = TempDir();
        var part1 = new string('a', readChunk + 16) + "\n";
        var part2 = "before-head\n";
        var tail = "after-head\n";
        var prefixLength = Encoding.UTF8.GetByteCount(part1 + part2);
        File.WriteAllBytes(Path.Combine(spoolDir, "out.log"), Encoding.UTF8.GetBytes(part1 + part2 + tail));

        var replayed = new List<SandboxOutputFrame>();
        var fullResult = LocalProcessRunner.ReplayFrames(spoolDir, prefixLength, replayed.Add, CancellationToken.None);

        fullResult.ShouldBe(new LocalProcessRunner.SpoolReplayResult(prefixLength, true));
        replayed.Count.ShouldBe(3);
        replayed[0].IsComplete.ShouldBeFalse();
        replayed[1].IsComplete.ShouldBeTrue();
        string.Concat(replayed[0].Text, replayed[1].Text).ShouldBe(new string('a', readChunk + 16));
        replayed[2].Text.ShouldBe("before-head");
        replayed[2].IsComplete.ShouldBeTrue();
        replayed[^1].SourceEndOffsetBytes.ShouldBe(prefixLength);

        // Unterminated trailing line at current EOF stays IsComplete=false during prefix replay because the producer
        // may still be running and append more bytes; redactor carry must remain intact until AttachAsync observes exit.
        var eofSpool = TempDir();
        var eofBytes = Encoding.UTF8.GetBytes("{\"type\":\"turn.failed\"}");
        File.WriteAllBytes(Path.Combine(eofSpool, "out.log"), eofBytes);
        var eofFrames = new List<SandboxOutputFrame>();
        var eofResult = LocalProcessRunner.ReplayFrames(eofSpool, eofBytes.Length, eofFrames.Add, CancellationToken.None);
        eofResult.ShouldBe(new LocalProcessRunner.SpoolReplayResult(eofBytes.Length, true));
        eofFrames.ShouldHaveSingleItem().ShouldBe(new SandboxOutputFrame("{\"type\":\"turn.failed\"}", 0, eofBytes.Length, false));

        // Legacy mid-line cap strictly before EOF keeps IsComplete=false so frame redaction holds its carry.
        var partialSpool = TempDir();
        File.WriteAllBytes(Path.Combine(partialSpool, "out.log"), Encoding.UTF8.GetBytes("head-secret-tail\n"));
        var partialFrames = new List<SandboxOutputFrame>();
        var partialResult = LocalProcessRunner.ReplayFrames(partialSpool, 11, partialFrames.Add, CancellationToken.None);
        partialResult.ShouldBe(new LocalProcessRunner.SpoolReplayResult(11, true));
        partialFrames.ShouldHaveSingleItem().ShouldBe(new SandboxOutputFrame("head-secret", 0, 11, false));

        // Missing spool file reports incomplete replay at byte 0.
        var missingSpool = TempDir();
        var missingFrames = new List<SandboxOutputFrame>();
        LocalProcessRunner.ReplayFrames(missingSpool, 64, missingFrames.Add, CancellationToken.None)
            .ShouldBe(new LocalProcessRunner.SpoolReplayResult(0, false));
        missingFrames.ShouldBeEmpty();

        // Truncated spool shorter than target checkpoint reports the actual reached byte and ReachedTarget=false.
        var truncatedSpool = TempDir();
        var truncatedBytes = Encoding.UTF8.GetBytes("line-1\n");
        File.WriteAllBytes(Path.Combine(truncatedSpool, "out.log"), truncatedBytes);
        var truncatedFrames = new List<SandboxOutputFrame>();
        LocalProcessRunner.ReplayFrames(truncatedSpool, 128, truncatedFrames.Add, CancellationToken.None)
            .ShouldBe(new LocalProcessRunner.SpoolReplayResult(truncatedBytes.Length, false));
        truncatedFrames.ShouldHaveSingleItem().Text.ShouldBe("line-1");
    }

    [Fact]
    public async Task AttachAsync_completes_exact_8mib_unterminated_line_flushes_redactor_carry_and_checkpoints_eof()
    {
        if (OperatingSystem.IsWindows()) return;

        const int readChunk = 8 * 1024 * 1024;
        const string secret = "sk-exact-chunk-secret-value-9a7b5c3d";
        var partialSecretPrefix = secret[..14];
        var redactor = new SecretRedactor([secret]);

        // Exact 8 MiB ASCII line with NO trailing newline, ending with a partial prefix of the configured secret.
        // The live pass consumes all 8 MiB with IsComplete=false and leaves the redactor holding the partial prefix
        // in its carry; once the exit marker is confirmed, AttachAsync must complete the frame, flush that held-back
        // suffix intact, and advance the durable checkpoint to exact EOF.
        var spoolDir = TempDir();
        var fullLine = new string('a', readChunk - partialSecretPrefix.Length) + partialSecretPrefix;
        var bytes = Encoding.UTF8.GetBytes(fullLine);
        bytes.Length.ShouldBe(readChunk);
        await File.WriteAllBytesAsync(Path.Combine(spoolDir, "out.log"), bytes);
        await File.WriteAllTextAsync(Path.Combine(spoolDir, "exit"), "0");

        var handle = new SandboxHandle
        {
            Kind = LocalProcessRunner.LocalKind,
            ProcessId = 2147480097,
            SpoolDirectory = spoolDir,
            Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        var stream = redactor.CreateFrameStream();
        var frames = new List<SandboxOutputFrame>();
        var redactedChunks = new List<string>();
        var checkpoints = new List<long>();

        var result = await _runner.AttachAsync(
            handle,
            (frame, _) =>
            {
                frames.Add(frame);
                redactedChunks.Add(stream.Redact(frame.Text, frame.IsComplete));
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (offset, _) =>
            {
                checkpoints.Add(offset);
                return Task.CompletedTask;
            });

        result.Status.ShouldBe(SandboxStatus.Success);
        frames.Count.ShouldBe(2);
        frames[0].IsComplete.ShouldBeFalse("live read cannot yet know whether more bytes follow the 8 MiB chunk");
        frames[1].ShouldBe(new SandboxOutputFrame(string.Empty, readChunk, readChunk, true));
        redactedChunks[0].Length.ShouldBeLessThan(readChunk, "precondition: the redactor held back the trailing partial secret prefix while the frame was incomplete");
        redactedChunks[1].ShouldNotBeEmpty("the terminal completion frame must flush the held-back partial prefix");
        string.Concat(redactedChunks).ShouldBe(fullLine, "the full 8 MiB line including the trailing partial prefix must survive intact");
        checkpoints.ShouldBe([readChunk], "final checkpoint must advance to exact EOF once the trailing frame is completed");
    }

    /// <summary>
    /// The source positions handed to capture are the reader's own byte ranges, not a reconstruction from decoded text.
    /// CRLF is therefore two source bytes even though the delivered text trims CR, and the accumulated head remains a
    /// true file position that a re-attach can compare without manufacturing a torn gap.
    /// </summary>
    [Theory]
    [InlineData("a\r\n", 3)]
    [InlineData("a\r\nbb\r\n", 7)]
    public void Every_delivered_frame_ends_at_the_readers_true_byte_offset(string spool, long expectedReaderOffset)
    {
        var path = Path.Combine(TempDir(), "crlf.log");
        File.WriteAllText(path, spool);

        var (frames, readerOffset) = LocalProcessRunner.ReadNewFrames(path, 0, drainPartial: false);

        readerOffset.ShouldBe(expectedReaderOffset, "the reader answers a true file position");
        frames[^1].SourceEndOffsetBytes.ShouldBe(readerOffset,
            customMessage: "the last frame's exclusive end is the checkpoint; deriving it from text would lose one byte per CRLF");
    }

    [Theory]
    [InlineData("0", true, 0)]
    [InlineData("127", true, 127)]
    [InlineData("  42 ", true, 42)]   // surrounding whitespace tolerated
    [InlineData("abc", false, 0)]     // a non-numeric / mid-write marker is "not ready yet"
    public void TryReadExitCode_parses_a_present_numeric_marker(string contents, bool expectedFound, int expectedCode)
    {
        var path = Path.Combine(TempDir(), "exit");
        File.WriteAllText(path, contents);

        LocalProcessRunner.TryReadExitCode(path, out var code).ShouldBe(expectedFound);
        if (expectedFound) code.ShouldBe(expectedCode);
    }

    [Fact]
    public void TryReadExitCode_is_false_when_the_marker_is_absent() =>
        LocalProcessRunner.TryReadExitCode(Path.Combine(TempDir(), "no-such-exit"), out _).ShouldBeFalse();


    [Fact]
    public void Mcp_socket_path_constants_are_pinned()
    {
        // The executor's listener and the runner/proxy connect path agree on these literals — a rename silently breaks
        // the link. One character, because every byte the socket's file name costs comes out of the AF_UNIX path budget
        // the run's unguessable directory segment now also spends.
        LocalProcessRunner.McpSocketFile.ShouldBe("s");

        // The dedicated socket-only subdir (FIX 1): a rename re-exposes the spool artifacts to the bwrap bind.
        LocalProcessRunner.McpSocketDir.ShouldBe("mcp");

        // The proxy-path override (Rule 8): a rename breaks an operator who pinned a custom codespace-mcp path.
        LocalProcessRunner.McpProxyPathEnvVar.ShouldBe("CODESPACE_MCP_PROXY_PATH");

        // The usable AF_UNIX path maximum: 103 on macOS/BSD, 107 on Linux. The LOWER cap so the short-path fallback
        // fires on every host that would overflow either — a CRITICAL guard against Bind overflowing on this darwin
        // host (empirically .NET binds at length 103 and throws at 104 here).
        LocalProcessRunner.UnixSocketPathCap.ShouldBe(103);
    }

    [Fact]
    public void Mcp_socket_path_is_under_the_spool_dir_for_a_short_root()
    {
        using var settings = RuntimeSettings.Override(s => s with { AgentRunSpoolDirectory = "/tmp/cs" });

        var key = Guid.NewGuid().ToString("N");
        var socketId = McpRunToken.MintPathId();
        var path = LocalProcessRunner.McpSocketPathFor(key, socketId);

        // FIX 1: the socket lives in the DEDICATED <spool>/mcp/ subdir, not directly in the spool dir. Its own leaf is
        // the run's unguessable socket id, so the bwrap bind of the socket's parent still exposes only the socket.
        path.ShouldBe(Path.Combine("/tmp/cs", key, "mcp", socketId, "s"));
        path.Length.ShouldBeLessThanOrEqualTo(LocalProcessRunner.UnixSocketPathCap);
    }

    [Fact]
    public void Mcp_socket_path_cannot_be_reached_from_the_run_key_alone()
    {
        // The defect this pins: the address used to be a pure function of the run id, so anything holding that id — a
        // URL, an event, an artifact — could compute another run's listener address, leaving only the token between it
        // and that run's team-scoped tools. On a host where bubblewrap is unavailable (the posture
        // Sandbox:RequireConfinement leaves permitted) a sibling process could then reach the socket directly. The id
        // now decides nothing: the same run key with two socket ids yields two unrelated paths.
        using var settings = RuntimeSettings.Override(s => s with { AgentRunSpoolDirectory = "/tmp/cs" });

        var key = Guid.NewGuid().ToString("N");

        LocalProcessRunner.McpSocketPathFor(key, McpRunToken.MintPathId())
            .ShouldNotBe(LocalProcessRunner.McpSocketPathFor(key, McpRunToken.MintPathId()), "the run key alone must not determine the address");

        // …and the socket id is what carries the difference, so the same pair is stable — a re-attach reading the id
        // off the run's handle lands on exactly the address the launch bound.
        var socketId = McpRunToken.MintPathId();

        LocalProcessRunner.McpSocketPathFor(key, socketId).ShouldBe(LocalProcessRunner.McpSocketPathFor(key, socketId), "the (key, socketId) pair is the address — a re-attach must reproduce it exactly");
    }

    [Fact]
    public void Mcp_socket_path_falls_back_to_a_short_unique_path_when_the_canonical_path_overflows_the_cap()
    {
        using var settings = RuntimeSettings.Override(s => s with { AgentRunSpoolDirectory = "/" + new string('x', 120) });

        var key = Guid.NewGuid().ToString("N");
        var socketId = McpRunToken.MintPathId();
        var path = LocalProcessRunner.McpSocketPathFor(key, socketId);

        path.Length.ShouldBeLessThanOrEqualTo(LocalProcessRunner.UnixSocketPathCap, customMessage: "an overflowing canonical path must fall back to a short path that fits the sun_path cap");
        path.ShouldContain(socketId, customMessage: "the fallback must stay per-run AND unguessable via the socket id (matching the canonical path)");
        path.ShouldNotContain(key, customMessage: "and it must not fall back to a run-key-derived path — that is the derivability this replaced");
    }

    [Fact]
    public void Model_broker_socket_layout_names_are_pinned()
    {
        // The per-run socket layout gives a lease's socket its own root beside MCP's, not a share of it: the two sockets
        // are opened and closed on different lifetimes. The socket endpoint restricts a directory to 0700 only when it
        // bears one of these names, so a rename is a decision about which directory lists every run's unguessable
        // socket segment — pinned here so it cannot happen as a refactor.
        LocalProcessRunner.ModelBrokerSocketDir.ShouldBe("broker");
        LocalProcessRunner.ModelBrokerShortSocketRoot.ShouldBe("cs-broker");
    }

    [Theory]
    [InlineData(false)]   // a short spool root: the canonical path under the run's spool directory
    [InlineData(true)]    // a spool root long enough to overflow the AF_UNIX cap: the short temp fallback
    public void A_broker_socket_takes_the_mcp_layout_under_its_own_directory_names(bool overflow)
    {
        var spoolRoot = overflow ? "/" + new string('x', 120) : "/tmp/cs";
        using var settings = RuntimeSettings.Override(s => s with { AgentRunSpoolDirectory = spoolRoot });

        var key = Guid.NewGuid().ToString("N");
        var socketId = McpRunToken.MintPathId();
        var (mcpRoot, brokerRoot) = overflow ? (Path.Combine(Path.GetTempPath(), "cs-mcp"), Path.Combine(Path.GetTempPath(), "cs-broker")) : (Path.Combine(spoolRoot, key, "mcp"), Path.Combine(spoolRoot, key, "broker"));

        // The two share one layout rule; this pins that sharing it changed nothing about MCP's address, which every
        // in-flight run's handle and declaration file already name.
        LocalProcessRunner.McpSocketPathFor(key, socketId).ShouldBe(Path.Combine(mcpRoot, socketId, "s"), "the MCP socket's address must be byte-identical to what it always was");
        LocalProcessRunner.ModelBrokerSocketPathFor(key, socketId).ShouldBe(Path.Combine(brokerRoot, socketId, "s"),
            customMessage: "a lease's socket sits in a directory of its own that holds only the socket — so a sandbox's bind of that directory exposes nothing else — named by the unguessable id, under the broker's own root");
        LocalProcessRunner.ModelBrokerSocketPathFor(key, socketId).Length.ShouldBeLessThanOrEqualTo(LocalProcessRunner.UnixSocketPathCap);
    }

    [Fact]
    public void Mcp_socket_path_cap_admits_a_bindable_path_and_one_byte_over_overflows()
    {
        if (!Socket.OSSupportsUnixDomainSockets) return;

        // The off-by-one regression test: a path of EXACTLY the admitted cap MUST bind, and one byte over MUST throw.
        // Build the parent dir under temp, then pad the filename so the FULL path hits the exact target length.
        var parent = TempDir();
        var prefix = parent + Path.DirectorySeparatorChar;

        var atCap = prefix + new string('a', LocalProcessRunner.UnixSocketPathCap - prefix.Length);
        atCap.Length.ShouldBe(LocalProcessRunner.UnixSocketPathCap);

        using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            Should.NotThrow(() => s.Bind(new UnixDomainSocketEndPoint(atCap)), "a path of exactly UnixSocketPathCap must be bindable");
        }
        try { File.Delete(atCap); } catch { /* best-effort */ }

        // A path well over BOTH platform sun_path ceilings (104 macOS / 108 Linux) MUST be rejected. UnixSocketPathCap+1
        // is NOT a portable overflow probe: it's the macOS usable max + 1, but Linux binds happily up to 107 — so use a
        // generous margin that overflows on every host. The cross-platform guard against the value drifting up is the
        // UnixSocketPathCap.ShouldBe(103) pin; this bind check proves the host actually rejects an over-length path.
        const int clearlyOverAnyCap = 130;

        var overCap = prefix + new string('a', clearlyOverAnyCap - prefix.Length);
        overCap.Length.ShouldBe(clearlyOverAnyCap);

        using var over = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Should.Throw<Exception>(() =>
        {
            var ep = new UnixDomainSocketEndPoint(overCap);   // the UDS endpoint ctor (or Bind) rejects an over-length sun_path
            over.Bind(ep);
        }).ShouldBeAssignableTo<ArgumentException>("a path well over the AF_UNIX sun_path cap must overflow on every host");
    }

    [Fact]
    public async Task Mcp_socket_path_fallback_is_genuinely_bindable_and_round_trips_a_byte()
    {
        if (!Socket.OSSupportsUnixDomainSockets) return;

        // The fallback branch (sun_path overflow) must yield a path that BINDS, not merely a short string. Force the
        // fallback with a long spool root, then bind a real listener, connect a client, and round-trip one byte.
        using var settings = RuntimeSettings.Override(s => s with { AgentRunSpoolDirectory = "/" + new string('x', 120) });

        var key = Guid.NewGuid().ToString("N");
        var path = LocalProcessRunner.McpSocketPathFor(key, McpRunToken.MintPathId());
        path.Length.ShouldBeLessThanOrEqualTo(LocalProcessRunner.UnixSocketPathCap, "the fallback must fit the sun_path cap");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(backlog: 1);

            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(path));

            using var server = await listener.AcceptAsync();

            await client.SendAsync(new byte[] { 0x42 }, SocketFlags.None);
            var buf = new byte[1];
            var n = await server.ReceiveAsync(buf, SocketFlags.None);

            n.ShouldBe(1, "the fallback socket carried the byte");
            buf[0].ShouldBe((byte)0x42, "the byte round-tripped over the genuinely-bound fallback socket");
        }
        finally { try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { /* best-effort */ } }
    }

    // These tests exercise the historical HANDLE reader against a real process. Clearing one field on a new
    // receipt-backed handle represents a corrupt modern projection, not a legacy record; use an actual legacy
    // locator with no native metadata instead. This helper does not claim to run a historical launch binary.
    /// <summary>
    /// Why a real launched run ended the way it did. A bare "should be Success but was Failed" is the shape this
    /// suite keeps going red in on Linux CI, and it names neither of the two things that decide it: what the run
    /// itself reported, and whether its supervised pid is alive, a corpse, or a launch that never started. Both are
    /// unrecoverable by the time anyone reads the log.
    /// </summary>
    /// <para>Built EAGERLY, and it has to be: Shouldly 4.3.0 declares eighteen <c>ShouldBe</c> overloads and every
    /// one of them takes a <c>string</c> — the assembly contains no <c>Func&lt;string?&gt; customMessage</c> parameter
    /// at all (checked by reflection over <c>Shouldly.dll</c>; a lambda, an explicit <c>Func&lt;string?&gt;</c> local
    /// and an explicit cast each fail to bind). Deferring it needs a Shouldly upgrade, not a different call shape.
    /// The cost is one <c>/proc</c> read and one bounded file read per assertion.</para>
    private static string Why(SandboxHandle handle, SandboxResult result, string because = "the launched run did not end the way this test requires") =>
        $"{because} — the run reported {result.Status} (exit {result.ExitCode}) saying: {(string.IsNullOrWhiteSpace(result.Stderr) ? "(nothing)" : result.Stderr.Trim())}. {ProcessLiveness.Describe(handle)}";

    private SandboxHandle LegacyProbeProjection(SandboxHandle handle) => handle with { NativeLaunch = null, SpoolDirectory = TempDir() };

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cs-spool-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _spoolDirs.Add(dir);
        return dir;
    }

    private async Task WaitForExitMarkerAsync(SandboxHandle handle)
    {
        var marker = Path.Combine(handle.SpoolDirectory, "exit");
        for (var i = 0; i < 100 && !File.Exists(marker); i++) await Task.Delay(50);
        File.Exists(marker).ShouldBeTrue("the quick command should have finished + recorded its exit marker within ~5s");
    }

    /// <summary>The PRODUCT's liveness oracle, called directly (this project references it; the integration suite has to mirror it). Process.HasExited on a non-child reports a killed-but-unreaped tree as still running, which is not what the runner believes.</summary>
    private static bool ProcessIsAlive(int pid) => NativeProcess.IsRunning(pid);

    private static void KillTree(int pid)
    {
        try { using var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* best-effort */ }
    }

    public void Dispose()
    {
        foreach (var dir in _spoolDirs)
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
    }
}
