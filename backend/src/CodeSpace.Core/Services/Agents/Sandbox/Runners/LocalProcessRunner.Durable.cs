using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.Services.Agents.AgentRunLogging;
using CodeSpace.Core.Services.Agents.Mcp;
using CodeSpace.Core.Services.Agents.Sandbox.Exceptions;
using CodeSpace.Core.Services.Agents.Sandbox.Isolation;
using CodeSpace.Messages.Agents;
using CodeSpace.NativeLaunch;

namespace CodeSpace.Core.Services.Agents.Sandbox.Runners;

/// <summary>
/// Durable log observation and confinement command construction. LaunchOrDiscover delegates process admission to
/// the bundled native broker: an immutable request and create-only start commitment precede its exact-PID exec
/// bootstrap. Broker/guardian lifetimes are independent of API observers; the existing shell owns bounded spool
/// copiers and exit markers. Legacy handles remain observable, but an unreceipted legacy spool cannot start again.
/// </summary>
public sealed partial class LocalProcessRunner
{
    private const string StdoutFile = "out.log";
    private const string StderrFile = "err.log";
    private const string ExitMarkerFile = "exit";
    private const string LogSealMarkerFile = "logs.sealed";
    private const string LogCopyStatusFile = "logs.copy-status";

    /// <summary>Sibling marker a bounded copier writes next to its spool file (<c>out.log.truncated</c>) when the file hit the run's byte budget — the durable record that the capture is a head, not a whole.</summary>
    private const string TruncationMarkerSuffix = ".truncated";

    private const string PidFile = "pid";

    /// <summary>The spooled <see cref="SandboxSpec.StandardInput"/> the supervisor redirects the agent's stdin from. Owner-only: a goal can carry a repository's source.</summary>
    internal const string StdinFile = "stdin";
    private const string StdoutSourceKey = "stdout";
    private const string StderrSourceKey = "stderr";
    private const int MaximumDurableLogReadBytes = 4 * 1024 * 1024;

    /// <summary>How much of a run's diagnostics rides back in memory on <see cref="SandboxResult.Stderr"/>. A ceiling rather than the whole file, so the terminal read stops growing with the run. The excerpt is the END, which is where a failing process says why; the whole spooled stream stays on disk for the run's spool life either way, and a caller that wants more of it than this reads it through <see cref="DrainDiagnosticsAsync"/>.</summary>
    private const int MaximumBufferedDiagnosticBytes = 64 * 1024;
    private static readonly TimeSpan ProducerExitWait = TimeSpan.FromSeconds(2);
    private const int SourceQuiescenceChecks = 2;

    /// <summary>The per-run MCP listener socket file — a single character, because every byte it costs comes out of the <c>AF_UNIX</c> path budget the run's unguessable directory segment now also spends. The NAME carries no secret; the directory holding it does.</summary>
    internal const string McpSocketFile = "s";

    /// <summary>A DEDICATED socket-only subdir under the spool dir (<c>&lt;spool&gt;/mcp/</c>) whose per-run child holds ONLY the socket. The bwrap bind binds THAT child, never the spool dir itself — so the agent never sees the spool's <c>out.log</c> / <c>err.log</c> / <c>exit</c> / <c>pid</c> artifacts (it could otherwise read its own transcript or forge the <c>exit</c> marker — design §3b / Attack 4).</summary>
    internal const string McpSocketDir = "mcp";

    /// <summary>The short-path fallback's socket root under the system temp dir. Shared by every run that overflows the canonical path, so — like <see cref="McpSocketDir"/> — it is the directory that LISTS the per-run segments and the one the endpoint restricts to the owner.</summary>
    internal const string McpShortSocketRoot = "cs-mcp";

    /// <summary>The socket-only subdir holding each model-broker lease's own socket directory (<c>&lt;spool&gt;/&lt;key&gt;/broker/&lt;id&gt;/s</c>) — a sibling of <see cref="McpSocketDir"/> rather than a share of it, because the two sockets open and close on different lifetimes. Like it, it LISTS per-run segments, so the socket endpoint restricts it to the owner.</summary>
    internal const string ModelBrokerSocketDir = "broker";

    /// <summary>The short-path fallback's root for model-broker sockets under the system temp dir — <see cref="McpShortSocketRoot"/>'s sibling, for the same reason <see cref="ModelBrokerSocketDir"/> is <see cref="McpSocketDir"/>'s.</summary>
    internal const string ModelBrokerShortSocketRoot = "cs-broker";

    /// <summary>The usable <c>AF_UNIX</c> path maximum — 103 on macOS/BSD, 107 on Linux; use the LOWER so the short-path fallback fires on every host that would overflow either. Pinned by a test: a spool path longer than this would overflow <c>Bind</c> (empirically, .NET's <c>UnixDomainSocketEndPoint</c> binds at length 103 and throws at 104 on macOS), so <see cref="McpSocketPathFor"/> falls back to a short temp path.</summary>
    internal const int UnixSocketPathCap = 103;

    /// <summary>Per-run isolated config home (under the spool dir) that <see cref="SandboxSpec.ConfigHomeEnvVars"/> point at — keeps a shelled-out CLI off the operator's personal dotfiles. Reaped with the spool dir.</summary>
    private const string AgentConfigHomeDir = "agent-home";

    /// <summary>The per-run config-home directory for a handle's <paramref name="spoolDirectory"/> — where the CLI wrote its dotfiles (incl. the resumable session transcript). The executor reads the session file here BEFORE the spool is reaped (P3); encapsulates <see cref="AgentConfigHomeDir"/> so the layout stays the runner's.</summary>
    public static string ConfigHomePath(string spoolDirectory) => Path.Combine(spoolDirectory, AgentConfigHomeDir);

    /// <summary>
    /// Create a per-run directory restricted to the owner (0700), or narrow it to that when it already exists. Two
    /// callers, both holding a secret at rest. The SPOOL holds <c>out.log</c>/<c>err.log</c>, the agent's output BEFORE
    /// redaction — an echoed key, a broker token, a workflow secret in a tool result. The CONFIG HOME (the same treatment
    /// the non-durable command path already gives its own) holds the MCP declaration, which carries the run's live
    /// capability token. Left at whatever the umask happened to be, either was readable to every other local user on the
    /// host. A no-op without a directory, and on Windows where unix modes don't apply.
    /// </summary>
    private static void CreateOwnerOnlyDirectory(string? directory)
    {
        if (directory is null) return;

        Directory.CreateDirectory(directory);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Operator override for the <c>codespace-mcp</c> proxy binary's ABSOLUTE path (e.g. an air-gapped mirror). Default:
    /// <c>codespace-mcp</c> next to the running assembly (<see cref="AppContext.BaseDirectory"/>). Pinned by a test
    /// (Rule 8) — renaming it silently breaks an operator who pinned a custom proxy path.
    ///
    /// <para>The sandbox binds the proxy file by file (<see cref="McpProxyFiles"/>), so the override must be a
    /// framework-dependent build output (the apphost beside its <c>.dll</c>, <c>.deps.json</c> and
    /// <c>.runtimeconfig.json</c>) or a single-file publish. A self-contained publish of several files cannot start
    /// inside the sandbox, and the executor refuses it with a Warning (<see cref="McpProxyNeedsItsDirectory"/>).</para>
    ///
    /// <para>It must also be a build of this release. A brokered run whose network is its own starts its CLI behind
    /// the helper's relay verb (<see cref="ModelBrokerRelay"/>), which a build from before it does not have; the
    /// admission asks the helper and refuses such a run before it spends (<see cref="RelayHelperProblem"/>).</para>
    /// </summary>
    public const string McpProxyPathEnvVar = "CODESPACE_MCP_PROXY_PATH";

    /// <summary>The published <c>codespace-mcp</c> binary file name (its <c>AssemblyName</c>) used to build the default path under <see cref="AppContext.BaseDirectory"/>.</summary>
    private const string McpProxyFile = "codespace-mcp";

    /// <summary>
    /// Operator override for THIS worker's host identity — the value stamped onto
    /// <see cref="SandboxHandle.LaunchHost"/> at launch and compared against before any pid-derived answer. Default:
    /// <see cref="Environment.MachineName"/>, which is the machine on bare metal and the pod name in Kubernetes; both
    /// are exactly the process-namespace boundary a pid lives inside. Pinned by a test (Rule 8).
    ///
    /// <para>It is an IDENTITY, not a switch: the only reason to set it is a topology where the default disagrees with
    /// the real namespace boundary (workers that DO share a pid namespace but report different hostnames). Setting the
    /// same value on workers that do NOT share a namespace re-enables exactly the cross-host misread
    /// <see cref="PidAnswerableHere"/> exists to prevent.</para>
    /// </summary>
    public const string SandboxHostEnvVar = "CODESPACE_AGENT_SANDBOX_HOST";

    /// <summary>This worker's host identity — the operator's <see cref="SandboxHostEnvVar"/> when set to a non-blank value, else <see cref="Environment.MachineName"/>.</summary>
    internal static string CurrentHost =>
        Environment.GetEnvironmentVariable(SandboxHostEnvVar)?.Trim() is { Length: > 0 } configured ? configured : Environment.MachineName;

    /// <summary>
    /// Whether this worker may answer a pid-derived question about <paramref name="handle"/> at all: true when the
    /// handle was minted HERE (or carries no host stamp — an older handle, which keeps the pre-stamp behaviour rather
    /// than becoming unanswerable on upgrade), false when some other host minted it. Hostnames are compared
    /// case-insensitively because that is how hosts name themselves.
    /// </summary>
    internal static bool PidAnswerableHere(SandboxHandle handle) =>
        handle.LaunchHost is not { Length: > 0 } minted || string.Equals(minted, CurrentHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Tail cadence — how often the observer re-reads the spool for new lines / checks the exit marker.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Per-poll read cap so a burst can't allocate unbounded; the next poll continues from the new offset.</summary>
    private const int MaxReadChunk = 8 * 1024 * 1024;

    /// <summary>PID-reuse guard tolerance: a live process whose start time is within this many seconds of the recorded one is "the same supervisor"; beyond it, the pid was recycled.</summary>
    private const int StartTimeToleranceSeconds = 2;

    /// <summary>
    /// The supervisor script first records its own pid (<c>$$</c>). It then routes stdout/stderr through two FIFO
    /// copier children rather than letting the command open the spool files directly. The supervisor waits for both
    /// FIFO readers to reach real writer EOF before writing the exit marker and both copier statuses. A background
    /// descendant can therefore keep the supervisor alive, but can never write a late byte after copier EOF. The child
    /// never receives the host spool paths: the script snapshots and unsets them before invocation. Only the host writes
    /// the log-seal marker after producer exit, successful copiers and spool quiescence; forced stops use the same host
    /// authority after a bounded whole-tree kill.
    ///
    /// <para>stdin is NEVER inherited from the worker. It is redirected from the spooled <see cref="SandboxSpec.StandardInput"/>
    /// file when the spec carries one (<c>CSP_IN</c>, snapshotted and unset like every other host path) and from
    /// <c>/dev/null</c> otherwise — either way a regular file, so a stdin-reading harness reaches EOF. Inheriting it
    /// would let a harness that reads stdin (<c>codex exec</c> appends a piped stdin to its prompt) BLOCK FOREVER when
    /// the worker was launched with an open, never-closing stdin (e.g. a supervising process's pipe) — a hung run with
    /// zero output. The prompt rides stdin rather than argv because the kernel refuses any single argv string past
    /// <c>MAX_ARG_STRLEN</c>, which a goal carrying a pull request's diff exceeds. Pinned by a test.</para>
    ///
    /// <para>Each copier is BOUNDED by <c>CSP_MAX_BYTES</c> (<see cref="SpoolCapBytes"/>, from the documented
    /// <see cref="SandboxSpec.MaxFileSizeMb"/> knob), so a chatty or looping agent cannot fill the worker's disk. The
    /// copier stays a plain <c>cat</c> — the ONLY shape that writes through immediately, which the live tail and the
    /// stall watchdog both depend on (<c>head -c</c> is byte-exact but stdio-buffers its output, so a run emitting less
    /// than a buffer would show NOTHING until it exited) — and the bound is the kernel's own <c>RLIMIT_FSIZE</c>, set
    /// per copier subshell via <c>ulimit -f</c>. At the budget the writing <c>cat</c> takes SIGXFSZ and dies, the copier
    /// records a per-file <c>.truncated</c> marker, and a second <c>cat</c> keeps draining the FIFO to
    /// <c>/dev/null</c>. That drain is LOAD-BEARING: a copier that stopped reading would leave the agent blocked forever
    /// on a full pipe, and one that closed the read end would SIGPIPE it. Because it drains to real EOF and exits
    /// normally, the <c>wait</c> / exit-marker structure is untouched — <c>0</c> is still the copier status a seal
    /// requires. ONLY a SIGXFSZ death (status 153) is read as reaching the budget: any OTHER write failure — a full
    /// disk, a read-only spool, an I/O error — keeps its non-zero copier status, so <see cref="IsDurableSourceSealedAsync"/>
    /// withholds the seal instead of relabelling a host failure as a deliberate truncation. A budget of 0 (unlimited)
    /// keeps the plain unbounded <c>cat</c>, byte-identical to before the cap
    /// existed. <c>ulimit -f</c> counts 512-byte blocks under POSIX shells but 1024-byte blocks under bash (which is
    /// <c>/bin/sh</c> on macOS and RHEL), so the block size is chosen from <c>$BASH_VERSION</c> and the enforced
    /// ceiling is the SAME byte count on every host. prlimit cannot do this job at all: it wraps only the agent chain
    /// inside <c>"$@"</c>, never this supervisor, and RLIMIT_FSIZE does not apply to pipe writes.</para>
    ///
    /// <para>The spool files a copier writes are the agent's output BEFORE redaction, so each copier sets
    /// <c>umask 077</c> and creates them owner-only (0600), and the FIFOs feeding them are made 0600 too. The umask is
    /// the copier's own: each runs as a background subshell, so the agent in <c>"$@"</c> keeps the worker's umask for
    /// every file it writes.</para>
    /// </summary>
    internal const string SupervisorScript = "pid_path=\"$CSP_PID\"; out_path=\"$CSP_OUT\"; err_path=\"$CSP_ERR\"; exit_path=\"$CSP_EXIT\"; copy_status_path=\"$CSP_LOG_COPY_STATUS\"; max_bytes=\"${CSP_MAX_BYTES:-0}\"; in_path=\"${CSP_IN:-/dev/null}\"; unset CSP_PID CSP_OUT CSP_ERR CSP_EXIT CSP_LOG_COPY_STATUS CSP_MAX_BYTES CSP_IN; spool_block=512; [ -n \"$BASH_VERSION\" ] && spool_block=1024; copy_spool() { umask 077; if [ \"$max_bytes\" -le 0 ]; then cat >\"$1\"; return 0; fi; ulimit -c 0; ulimit -f $((max_bytes/spool_block)) 2>/dev/null; { cat >\"$1\"; } 2>/dev/null; copy_status=$?; if [ \"$copy_status\" -eq 153 ]; then : >\"$1.truncated\"; copy_status=0; fi; cat >/dev/null; return \"$copy_status\"; }; printf '%s' \"$$\" >\"$pid_path\"; out_pipe=\"${out_path}.pipe\"; err_pipe=\"${err_path}.pipe\"; rm -f \"$out_pipe\" \"$err_pipe\"; mkfifo -m 600 \"$out_pipe\" \"$err_pipe\" || exit 125; copy_spool \"$out_path\" <\"$out_pipe\" & out_cat=$!; copy_spool \"$err_path\" <\"$err_pipe\" & err_cat=$!; \"$@\" >\"$out_pipe\" 2>\"$err_pipe\" <\"$in_path\"; code=$?; wait \"$out_cat\"; out_status=$?; wait \"$err_cat\"; err_status=$?; rm -f \"$out_pipe\" \"$err_pipe\"; printf '%s' \"$code\" >\"$exit_path\"; printf '%s:%s' \"$out_status\" \"$err_status\" >\"$copy_status_path\"";

    /// <summary>
    /// The per-spool-file byte budget for this run's FIFO copiers: the documented <see cref="SandboxSpec.MaxFileSizeMb"/>
    /// knob resolved to bytes, through the SAME operator override prlimit already honours — so one knob governs both the
    /// kernel's RLIMIT_FSIZE on the agent chain and the supervisor's spool copiers, and disabling it disables both.
    /// <c>0</c> ⇒ unlimited (the unbounded copier, byte-identical to before the cap existed).
    /// </summary>
    internal static long SpoolCapBytes(SandboxSpec spec) => Math.Max(0, ProcessRlimits.EffectiveMaxFileSizeMb(spec.MaxFileSizeMb)) * 1024L * 1024L;

    /// <summary>How long the filtered-egress netns setup may take before the launch fails closed — the ip/nft/sysctl commands are sub-second, so a slow setup is a host problem, not a long-running run.</summary>
    private const int EgressSetupTimeoutSeconds = 20;

    public IReadOnlyList<SandboxDurableLogDescriptor> DescribeLogs(SandboxHandle handle) =>
    [
        new(StdoutSourceKey, AgentRunLogKinds.StandardOutput, AgentRunLogRepresentations.PlainTextContentType, AgentRunLogRepresentations.Utf8ContentEncoding, "local-process-spool/v1"),
        new(StderrSourceKey, AgentRunLogKinds.StandardError, AgentRunLogRepresentations.PlainTextContentType, AgentRunLogRepresentations.Utf8ContentEncoding, "local-process-spool/v1"),
    ];

    public async Task<SandboxDurableLogReadResult> ReadAsync(SandboxDurableLogReadRequest request, CancellationToken cancellationToken)
    {
        if (!ValidLogRead(request)) return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.InvalidRequest));
        var fileName = request.SourceKey switch
        {
            StdoutSourceKey => StdoutFile,
            StderrSourceKey => StderrFile,
            _ => null,
        };
        if (fileName is null) return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.UnknownSource));
        if (!TryResolveDurableLogPath(request.Handle, fileName, out var path))
            return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.InvalidRequest));

        try
        {
            if (!File.Exists(path)) return request.FinalDrain
                ? new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.SourceMissing))
                : new SandboxDurableLogReadResult.NoData();
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length < request.OffsetBytes) return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.SourceReset));
            var available = stream.Length - request.OffsetBytes;
            if (available == 0)
                return await ReadAtObservedEndAsync(request, path, cancellationToken).ConfigureAwait(false);
            if (!request.FinalDrain && available < request.MinimumBytes) return new SandboxDurableLogReadResult.NoData();
            var length = (int)Math.Min(available, request.MaximumBytes);
            var bytes = new byte[length];
            stream.Seek(request.OffsetBytes, SeekOrigin.Begin);
            var read = 0;
            while (read < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(read), cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                read += count;
            }
            if (read == 0) return new SandboxDurableLogReadResult.NoData();
            return new SandboxDurableLogReadResult.Available(read == bytes.Length ? bytes : bytes.AsMemory(0, read).ToArray());
        }
        catch (UnauthorizedAccessException)
        {
            return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.AccessDenied));
        }
        catch (IOException)
        {
            return new SandboxDurableLogReadResult.Unavailable(new SandboxDurableLogProblem(SandboxDurableLogProblemCode.IoUnavailable, true));
        }
    }

    /// <summary>Resolve an observed empty range after its initial length read. A producer may append before seal inspection begins.</summary>
    internal static async Task<SandboxDurableLogReadResult> ReadAtObservedEndAsync(SandboxDurableLogReadRequest request, string path, CancellationToken cancellationToken)
    {
        if (request.FinalDrain && await IsDurableSourceSealedAsync(request.Handle, path, request.OffsetBytes, cancellationToken).ConfigureAwait(false))
            return new SandboxDurableLogReadResult.EndOfSource(IsSourceTruncated(path));
        return new SandboxDurableLogReadResult.NoData();
    }

    /// <summary>
    /// True when the copier that owned this spool file recorded hitting its byte budget — the file is the head of a
    /// longer output whose tail was drained away. Read from the copier's own sibling marker rather than inferred from a
    /// size comparison, so it stays correct for a re-attaching observer on another worker (which never saw the budget)
    /// and never mislabels a run that merely happened to stop on the boundary. Absent marker ⇒ the capture is whole.
    /// </summary>
    private static bool IsSourceTruncated(string path) => File.Exists(path + TruncationMarkerSuffix);

    private static bool ValidLogRead(SandboxDurableLogReadRequest request) => request.Handle.Kind == LocalKind && Path.IsPathFullyQualified(request.Handle.SpoolDirectory) && request.OffsetBytes >= 0 && request.MinimumBytes > 0 && request.MaximumBytes >= request.MinimumBytes && request.MaximumBytes <= MaximumDurableLogReadBytes;

    private static bool TryResolveDurableLogPath(SandboxHandle handle, string fileName, out string path)
    {
        path = "";
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SpoolRoot()));
            var suppliedSpool = Path.TrimEndingDirectorySeparator(handle.SpoolDirectory);
            var spool = Path.TrimEndingDirectorySeparator(Path.GetFullPath(suppliedSpool));
            if (!string.Equals(suppliedSpool, spool, comparison)) return false;
            if (!string.Equals(Directory.GetParent(spool)?.FullName, root, comparison)) return false;

            var spoolInfo = new DirectoryInfo(spool);
            if (IsLinkOrReparsePoint(spoolInfo)) return false;
            var candidate = Path.Combine(spool, fileName);
            if (IsLinkOrReparsePoint(new FileInfo(candidate))) return false;
            path = candidate;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsLinkOrReparsePoint(FileSystemInfo entry)
    {
        try
        {
            if (entry.LinkTarget != null) return true;
            return entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }
    }

    private static async Task<bool> IsDurableSourceSealedAsync(SandboxHandle handle, string path, long expectedLength, CancellationToken cancellationToken)
    {
        var seal = new FileInfo(Path.Combine(handle.SpoolDirectory, LogSealMarkerFile));
        // "Not PROVABLY gone" withholds the seal, so a worker that cannot resolve the pid never certifies EOF on a
        // source another host's producer may still be appending to.
        if (!seal.Exists || IsLinkOrReparsePoint(seal) || !IsSupervisorGone(handle) || !TryFileLength(path, out var stableLength)) return false;
        // The initial empty-range read may precede the producer's final append and seal. A stable later length
        // proves nothing about EOF at that earlier offset: the caller must consume the remaining bytes first.
        if (stableLength != expectedLength) return false;

        for (var observation = 0; observation < SourceQuiescenceChecks; observation++)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            if (!IsSupervisorGone(handle) || !TryFileLength(path, out var observedLength) || observedLength != stableLength)
                return false;
            stableLength = observedLength;
        }

        return true;
    }

    private static bool TryFileLength(string path, out long length)
    {
        try
        {
            length = new FileInfo(path).Length;
            return true;
        }
        catch
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// Derive this run's egress posture and, when it is an enforceable Filtered allowlist, set up the per-run netns and
    /// return the <c>ip netns exec</c> prefix the supervisor chain runs behind plus the teardown key. None/Full need no
    /// netns (empty prefix, null key). Fail-closed: an allowlist requested on a confining runner that cannot filter it
    /// (<see cref="FiltersAllowlist"/>) degrades to None (no netns) via <see cref="SandboxEgressPolicy"/>, where
    /// bubblewrap severs it; on a runner where nothing confines, it is planned Filtered wherever the binaries are, and a
    /// netns whose setup fails throws. A child with no netns reaches its broker, if it has one, through the relay
    /// (<see cref="RelaysModelBroker"/>).
    /// </summary>
    private static async Task<(IReadOnlyList<string> ExecPrefix, string? Key)> SetupEgressNetnsAsync(SandboxSpec spec, string spoolKey, CancellationToken ct)
    {
        var policy = EgressPolicyFor(spec, HostFiltersAllowlist(BubblewrapSandbox.Available is not null));

        if (policy.Mode != SandboxEgressMode.Filtered) return (Array.Empty<string>(), null);

        // The allowlist carries host NAMES (+ IP literals); the IPv4-only netns pins IPs, so resolve at setup on the
        // host that builds the namespace. Best-effort/fail-closed: an unresolvable host is dropped (the resulting set,
        // even empty, only ever narrows egress — never widens it). BOUNDED: a black-holed resolver can't hang the launch
        // — the resolution shares the setup budget and a timeout aborts the launch fail-closed (not a silent stall).
        var allowedIps = await ResolveAllowedIpsBoundedAsync(policy.AllowedHosts, ct).ConfigureAwait(false);

        var setup = await FilteredEgressNetns.SetupAsync(spoolKey, allowedIps, EgressSetupTimeoutSeconds, ct).ConfigureAwait(false);

        if (!setup.SetupOk)
            throw new InvalidOperationException($"Filtered-egress netns setup failed (fail-closed — run aborted rather than launched unfiltered): {setup.SetupError}");

        return (setup.ExecPrefix, spoolKey);
    }

    /// <summary>
    /// Refuse, before anything is spent, a brokered run whose child would run in a network of its own on this host but
    /// could not be carried to its broker: its lease came back without the socket, or the <c>codespace-mcp</c> helper
    /// at <see cref="McpProxyBinaryPath"/> cannot run the relay there (<see cref="RelayHelperProblem"/>). A spec with no
    /// broker port, or a child that shares the worker's network (an unconfined host, a network-granting run with no
    /// allowlist), is admitted untouched: nothing about its launch changes. The admission reads the same
    /// <see cref="ChildNetworkIsPrivate"/> the launch does, with the namespace predicted rather than built — from the
    /// same host fact the launch derives it from (<see cref="HostFiltersAllowlist"/>), so a confining worker's
    /// allowlist it cannot filter is admitted as the severed run it will be, never as a namespace its setup would then
    /// refuse.
    /// </summary>
    public void EnsureEgressAdmissible(SandboxSpec spec)
    {
        var confines = BubblewrapSandbox.Available is not null;

        EnsureEgressAdmissible(spec, confines, HostFiltersAllowlist(confines), McpProxyBinaryPath());
    }

    /// <summary><see cref="EnsureEgressAdmissible(SandboxSpec)"/> over whether this host <paramref name="confines"/>, whether it plans an allowlist into a filtered namespace (<paramref name="filtersAllowlist"/>, <see cref="FiltersAllowlist"/>), and where it keeps the relay's helper, so a test can stand in for any host on any host.</summary>
    internal static void EnsureEgressAdmissible(SandboxSpec spec, bool confines, bool filtersAllowlist, string helperPath)
    {
        if (RelayRefusal(spec, ChildNetworkIsPrivate(spec, WouldFilterEgress(spec, filtersAllowlist), confines), helperPath) is { } cause)
            throw new SealedEgressUnavailableException(cause);
    }

    /// <inheritdoc />
    public SandboxEgressMode EnforcedEgress(SandboxSpec spec)
    {
        var confines = BubblewrapSandbox.Available is not null;

        return EnforcedEgress(spec, confines, HostFiltersAllowlist(confines));
    }

    /// <summary>
    /// <see cref="EnforcedEgress(SandboxSpec)"/> over whether this host <paramref name="confines"/> and whether it plans
    /// an allowlist into a filtered namespace (<paramref name="filtersAllowlist"/>), so the table is pinned on any host.
    /// The same <see cref="EgressPolicyFor"/> derivation the launch reads, with the one thing it leaves implicit made
    /// explicit: a severed policy is enforced only by bubblewrap's fresh namespace, so where nothing confines the child
    /// keeps the worker's network. A filtered namespace is built with or without bubblewrap.
    /// </summary>
    internal static SandboxEgressMode EnforcedEgress(SandboxSpec spec, bool confines, bool filtersAllowlist) => EgressPolicyFor(spec, filtersAllowlist).Mode switch
    {
        SandboxEgressMode.None when !confines => SandboxEgressMode.Full,
        var mode => mode,
    };

    /// <summary>
    /// Why a brokered child with a network of its own could not reach its broker from this host, or null when it can
    /// or needs nothing: no broker port, a network it shares with the worker, or both halves of the relay in place.
    /// Pure over the host's facts, so every cause is testable on a host that has none of them.
    /// </summary>
    internal static string? RelayRefusal(SandboxSpec spec, bool childNetworkIsPrivate, string helperPath)
    {
        if (spec.ModelBrokerPort is null || !childNetworkIsPrivate) return null;

        if (spec.ModelBrokerSocketPath is not { Length: > 0 }) return SealedEgressUnavailableException.CauseBrokerSocketUnavailable;

        return RelayHelperProblem(helperPath) is { } problem ? $"{SealedEgressUnavailableException.CauseRelayMissing} ({problem})" : null;
    }

    /// <summary>
    /// What stops the helper at <paramref name="helperPath"/> from running the relay inside a sandbox, or null when
    /// nothing does: it is not there; it is a self-contained publish, which cannot start from the files the sandbox
    /// binds (<see cref="McpProxyNeedsItsDirectory"/>); or, asked, it does not answer as the relay
    /// (<see cref="ModelBrokerRelay.HelperRunsRelay"/>) — a build from before the relay, which the
    /// <see cref="McpProxyPathEnvVar"/> override can name, or a file that cannot start.
    /// </summary>
    private static string? RelayHelperProblem(string helperPath)
    {
        if (!File.Exists(helperPath)) return $"looked for {helperPath}";

        if (McpProxyNeedsItsDirectory(helperPath)) return $"{helperPath} is a self-contained publish of several files, which cannot start from the files the sandbox binds";

        return ModelBrokerRelay.HelperRunsRelay(helperPath) ? null : $"{helperPath} did not answer as the relay: it predates it, or cannot start";
    }

    /// <summary>Whether a host that plans an allowlist into a filtered namespace (<paramref name="filtersAllowlist"/>) launches <paramref name="spec"/> inside one — the prefix <see cref="SetupEgressNetnsAsync"/> builds, predicted for the admission that runs before any of it exists.</summary>
    private static bool WouldFilterEgress(SandboxSpec spec, bool filtersAllowlist) => EgressPolicyFor(spec, filtersAllowlist).Mode == SandboxEgressMode.Filtered;

    /// <summary>
    /// The egress policy a host that plans an allowlist into a filtered namespace (<paramref name="filtersAllowlist"/>,
    /// <see cref="FiltersAllowlist"/>) gives <paramref name="spec"/>: Filtered there, and otherwise None — severed,
    /// never Full. The ONE derivation the launch and the admission read, so the admission cannot admit a run as the
    /// namespace its setup would refuse.
    /// </summary>
    internal static SandboxEgressPolicy EgressPolicyFor(SandboxSpec spec, bool filtersAllowlist) => SandboxEgressPolicy.Derive(spec.AllowNetwork, spec.EgressAllowlist, filtersAllowlist);

    /// <summary>
    /// Whether a host plans an allowlist run into a filtered namespace. Where bubblewrap <paramref name="confines"/>, only
    /// once every step of the setup is proven (<paramref name="canFilter"/>, <see cref="FilteredEgressNetns.CanFilter"/>):
    /// bubblewrap severs the run it cannot filter, which still reaches its broker through the relay, where a setup it
    /// then refused would abort the run after its spend was admitted. Where nothing confines, wherever the binaries are
    /// (<paramref name="toolsPresent"/>, <see cref="FilteredEgressNetns.IsSupported"/>), as it always was: nothing there
    /// would enforce None, so its setup filters the run or aborts its launch, and it is never launched on the worker's
    /// network.
    /// </summary>
    internal static bool FiltersAllowlist(bool confines, bool canFilter, bool toolsPresent) => confines ? canFilter : toolsPresent;

    /// <summary><see cref="FiltersAllowlist"/> over this host's probes — the ONE host fact the launch and the admission read. The filter probe is asked only where bubblewrap confines, the one posture it decides.</summary>
    private static bool HostFiltersAllowlist(bool confines) => FiltersAllowlist(confines, confines && FilteredEgressNetns.CanFilter, FilteredEgressNetns.IsSupported);

    /// <summary>
    /// Create this run's cgroup-v2 resource-cap leaf (B4) when a memory/cpu cap is requested AND the operator delegated
    /// a root (<see cref="CgroupResourceLimit.CgroupRoot"/>) on a cgroup-v2 host — returning the self-add prefix the
    /// supervisor chain runs OUTERMOST behind (so the whole chain is capped) plus the teardown key. No cap / no
    /// delegated root / no cgroup-v2 ⇒ empty prefix + null key (byte-identical to a run without a cap). Only the memory
    /// + cpu ceilings prlimit can't give are applied here; the process cap stays on prlimit's RLIMIT_NPROC, so pids is
    /// never double-capped. Fail-closed: a setup failure throws (the run lands Failed rather than launching uncapped),
    /// with the partial cgroup already reaped.
    /// </summary>
    private static async Task<(IReadOnlyList<string> ExecPrefix, string? Key)> SetupCgroupAsync(SandboxSpec spec, string spoolKey, CancellationToken ct)
    {
        if (CgroupResourceLimit.CgroupRoot is not { } root || !CgroupResourceLimit.IsSupported) return (Array.Empty<string>(), null);

        var plan = CgroupResourcePlan.Build(root, spoolKey, spec.MaxMemoryMb, spec.MaxCpuPercent, maxPids: 0);

        if (plan is null) return (Array.Empty<string>(), null);

        var setup = await CgroupResourceLimit.SetupAsync(plan, ct).ConfigureAwait(false);

        if (!setup.SetupOk)
            throw new InvalidOperationException($"cgroup resource-cap setup failed (fail-closed — run aborted rather than launched uncapped): {setup.SetupError}");

        return (setup.ExecPrefix, spoolKey);
    }

    /// <summary>
    /// Resolve the allowlist hosts to IPs under a bounded budget (the same <see cref="EgressSetupTimeoutSeconds"/> the
    /// ip/nft commands get) — a slow / black-holed DNS server can't hang the durable launch indefinitely. A genuine run
    /// cancellation (<paramref name="ct"/>) propagates as-is; only the TIMEOUT is converted to a fail-closed setup abort
    /// so the run lands a clean Failed rather than stalling on resolution.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ResolveAllowedIpsBoundedAsync(IReadOnlyList<string> hosts, CancellationToken ct)
    {
        using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dnsCts.CancelAfter(TimeSpan.FromSeconds(EgressSetupTimeoutSeconds));

        try
        {
            return await EgressHostResolver.ResolveIpv4Async(hosts, dnsCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Filtered-egress host resolution exceeded {EgressSetupTimeoutSeconds}s (run aborted fail-closed rather than stalling on a black-holed resolver).");
        }
    }

    public async Task<SandboxResult> AttachAsync(SandboxHandle handle, Func<SandboxOutputFrame, CancellationToken, Task> onStdoutFrame, CancellationToken cancellationToken, Func<long, CancellationToken, Task>? onCheckpoint = null)
    {
        var stdoutPath = Path.Combine(handle.SpoolDirectory, StdoutFile);
        var exitPath = Path.Combine(handle.SpoolDirectory, ExitMarkerFile);

        // Resume from the handle's checkpoint (0 on a first attach / an older handle) so a re-attach after a
        // restart picks up where the dead observer stopped instead of re-emitting the whole spool.
        var offset = handle.StdoutOffset;

        // The NO-PROGRESS watchdog (C3, now progress-lease based): a run that shows no EVIDENCE OF WORKING for the
        // whole window is stalled (e.g. blocked at a nested interactive prompt) and is terminated early as Stalled.
        // Evidence is every AgentProgressSignal the watch can reach — spool bytes, plus an in-flight platform request
        // (the parked-on-a-human-approval case) — NOT stdout alone, which is what used to kill quiet-but-working runs.
        // The lease is honoured only while the run HAS a wall deadline; without one the watch is spool bytes only (see
        // ProgressWatch.LeaseFor). Re-attach restarts the window (a fresh observation), which is correct: it never fires
        // on a run that is still showing evidence. Null window ⇒ the operator opted out.
        var window = NoProgressWindow();
        var progress = window is { } configured ? new ProgressWatch(handle, configured) : null;

        var hasIncompleteFrame = false;

        while (true)
        {
            var (advanced, endsComplete) = await EmitNewFramesAsync(stdoutPath, offset, onStdoutFrame, drainPartial: false, cancellationToken).ConfigureAwait(false);

            if (advanced != offset)
            {
                hasIncompleteFrame = !endsComplete;

                // Checkpoint AFTER the batch's lines were delivered, only when it advanced AND ended on a complete-line
                // boundary — so the persisted offset never runs ahead of the events and never splits a mid-line
                // secret-redaction carry across a crash/re-attach. The in-memory cursor still advances so the next pass
                // reads the continuation rather than re-emitting the partial frame.
                if (endsComplete && onCheckpoint is not null)
                {
                    await onCheckpoint(advanced, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                offset = advanced;
            }

            if (NativeDeadlineExpired(handle)) return await TimeoutAsync(handle, offset, onStdoutFrame, cancellationToken, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

            if (TryReadExitCode(exitPath, out var code))
                return await CompleteFromSpoolAsync(handle, offset, code, onStdoutFrame, cancellationToken, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

            // The execution wall deadline is checked BEFORE the lease and nothing can renew past it. It is not the whole
            // safety argument though — it is optional (TimeoutSeconds ≤0 ⇒ MaxValue), and a run without one refuses the
            // lease outright so this watchdog keeps its pre-lease bound. A supervisor already gone is not the clock's to
            // stop: VanishedAsync classifies that corpse by how it died, where OOM evidence keeps its own verdict and only
            // a plain failure past the deadline becomes a timeout. A pid this worker cannot resolve is not provably gone.
            if (DateTimeOffset.UtcNow >= handle.Deadline && !IsSupervisorGone(handle))
                return await TimeoutAsync(handle, offset, onStdoutFrame, cancellationToken, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

            if (progress is not null)
            {
                progress.Observe();

                if (progress.NoProgress)
                    return await StalledAsync(handle, offset, onStdoutFrame, cancellationToken, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);
            }

            // Only a pid THIS worker can resolve may end the observation as vanished. A re-attach dispatched onto a
            // worker on another host (the Hangfire queue is fleet-wide) keeps tailing instead, so it completes from the
            // exit marker on a shared spool — and otherwise lands on the deadline / no-progress bound rather than
            // reporting a live run as failed.
            if (IsSupervisorGone(handle))
                return await VanishedAsync(handle, offset, onStdoutFrame, cancellationToken, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SandboxTerminateResult> TerminateAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        if (!TryResolveNativeHandle(handle, out var native, out var refusal))
            return SandboxTerminateResult.Skipped(SandboxTerminateOutcome.SkippedUnresolvableHandle, refusal);

        if (native is not null) return await TerminateNativeHandleAsync(handle, native, cancellationToken).ConfigureAwait(false);

        // Historical handles without native metadata retain the legacy observer behavior.
        var before = ObserveLegacyProcess(handle);

        await KillByIdAndWaitAsync(handle, cancellationToken).ConfigureAwait(false);

        await TearDownIsolationAsync(handle).ConfigureAwait(false);

        return ObserveLegacyTermination(handle, before);
    }

    /// <summary>
    /// What the LEGACY (pre-native-handle) kill achieved. <see cref="KillByIdAndWaitAsync"/>'s own bool cannot answer
    /// it: that value means "the log seal was written", which is false for a spool that never went quiescent even when
    /// the tree died. So the process is observed once more instead, and <paramref name="before"/> — the observation
    /// taken BEFORE the signal — is what separates a kill this call made from a tree that was already gone.
    /// </summary>
    private static SandboxTerminateResult ObserveLegacyTermination(SandboxHandle handle, SandboxRunState before) => LegacyTerminationOutcome(handle, before, ObserveLegacyProcess(handle));

    /// <summary>
    /// The legacy kill's VERDICT, separated from the two observations that feed it so every branch is decidable
    /// without staging an OS state two of them cannot be staged in: a tree that survives SIGKILL, and a <c>/proc</c>
    /// this process is refused. <paramref name="before"/> is the observation taken before the signal — the only thing
    /// that separates a kill this call made from a tree that was already gone — and <paramref name="after"/> the one
    /// taken once the bounded wait returned.
    /// </summary>
    internal static SandboxTerminateResult LegacyTerminationOutcome(SandboxHandle handle, SandboxRunState before, SandboxRunState after)
    {
        if (!PidAnswerableHere(handle)) return SandboxTerminateResult.Skipped(SandboxTerminateOutcome.SkippedNotLocal, $"legacy handle minted on host '{handle.LaunchHost}'; this worker is '{CurrentHost}', where pid {handle.ProcessId} names nothing of ours");

        if (after == SandboxRunState.Indeterminate) return SandboxTerminateResult.Skipped(SandboxTerminateOutcome.SkippedIndeterminate, $"liveness of legacy pid {handle.ProcessId} could not be observed after the kill");

        if (after == SandboxRunState.Running) return SandboxTerminateResult.Skipped(SandboxTerminateOutcome.TimedOutWaitingReap, $"legacy pid {handle.ProcessId} was still alive after the bounded producer-exit wait ({ProducerExitWait.TotalSeconds:0.###}s)");

        return before == SandboxRunState.Running ? SandboxTerminateResult.Killed : SandboxTerminateResult.AlreadyGone;
    }

    /// <summary>
    /// Tri-state liveness for a legacy handle, read with the PRODUCT's oracle (<see cref="NativeProcess.IsRunning"/>,
    /// for which a killed-but-unreaped tree is GONE) plus the recorded-start-time PID-reuse guard. An observation that
    /// cannot be made at all is reported as such rather than folded into "still running", which would have turned
    /// every unreadable <c>/proc</c> into a false <see cref="SandboxTerminateOutcome.TimedOutWaitingReap"/>.
    /// </summary>
    private static SandboxRunState ObserveLegacyProcess(SandboxHandle handle)
    {
        if (!PidAnswerableHere(handle)) return SandboxRunState.Indeterminate;

        try { return IsProcessRunning(handle.ProcessId, handle.ProcessStartTimeUtc) ? SandboxRunState.Running : SandboxRunState.Gone; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { return SandboxRunState.Indeterminate; }
    }

    /// <summary>
    /// Tear down the run's filtered-egress netns at reap (B3.2b) — a NO-OP when the run had none
    /// (<see cref="SandboxHandle.EgressNetnsKey"/> null). Best-effort + idempotent, reconstructed PURELY from the key,
    /// so it is safe to call from EVERY terminal path (and from a DIFFERENT worker after a restart re-attaches and
    /// reaches a terminal state). A path that misses this (e.g. a re-attach that can only complete from the exit marker
    /// at the executor layer, never re-entering these helpers) is backstopped by <see cref="AgentRunSpoolReaper"/>,
    /// which tears the netns down from the persisted handle before clearing it.
    /// </summary>
    /// <summary>Tear down BOTH per-run isolation resources at a terminal path — the filtered-egress netns (B3.2b) and the cgroup-v2 resource cap (B4). Called from every terminal teardown site so neither is ever missed; each inner call is a no-op when the run had none.</summary>
    private static async Task TearDownIsolationAsync(SandboxHandle handle)
    {
        await TearDownEgressNetnsAsync(handle).ConfigureAwait(false);
        await TearDownCgroupAsync(handle).ConfigureAwait(false);
    }

    private static async Task TearDownEgressNetnsAsync(SandboxHandle handle)
    {
        if (handle.EgressNetnsKey is { Length: > 0 } key)
            await FilteredEgressNetns.TeardownAsync(key, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Tear down the run's cgroup-v2 resource-cap leaf at reap (B4) — a NO-OP when the run had none
    /// (<see cref="SandboxHandle.CgroupRunKey"/> null) or the operator root is no longer configured. Best-effort +
    /// idempotent, the leaf path reconstructed PURELY from the key + the configured root, so it is safe from EVERY
    /// terminal path (and a DIFFERENT worker after a restart). Backstopped by <see cref="AgentRunSpoolReaper"/> +
    /// <see cref="AgentRunReconcilerService"/>, which reap it from the persisted handle / the runId. NOTE: the operator
    /// root must stay STABLE across a run's lifetime — unsetting <c>CODESPACE_AGENT_CGROUP_ROOT</c> mid-run makes every
    /// teardown no-op and leaks the leaf (an out-of-scope deployment misconfiguration; a leaked empty cgroup is cheap).
    /// </summary>
    private static async Task TearDownCgroupAsync(SandboxHandle handle)
    {
        if (handle.CgroupRunKey is { Length: > 0 } key && CgroupResourceLimit.CgroupRoot is { } root)
            await CgroupResourceLimit.TeardownAsync(root, key, CancellationToken.None).ConfigureAwait(false);
    }

    public Task<SandboxProbe> ProbeAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        if (!TryResolveNativeHandle(handle, out var native, out _)) return Task.FromResult(new SandboxProbe { State = SandboxRunState.Indeterminate });
        if (native is not null) return Task.FromResult(ProbeNativeHandle(handle, native));

        // Legacy marker first: it's written BEFORE the supervisor exits, so its presence authoritatively means "finished".
        // It is a FILE, so it stays authoritative from any host that can see the spool — which is why the host gate
        // below sits after it: a finished run's outcome is still salvageable off a shared spool volume.
        if (TryReadExitCode(Path.Combine(handle.SpoolDirectory, ExitMarkerFile), out var code))
            return Task.FromResult(new SandboxProbe { State = SandboxRunState.Exited, ExitCode = code });

        // No marker, so the only remaining evidence is the pid — a number inside the launching host's process
        // namespace. Answering it from anywhere else is a guess in both directions, so say so instead.
        if (!PidAnswerableHere(handle))
            return Task.FromResult(new SandboxProbe { State = SandboxRunState.Indeterminate });

        var state = IsProcessAlive(handle.ProcessId, handle.ProcessStartTimeUtc) ? SandboxRunState.Running : SandboxRunState.Gone;

        return Task.FromResult(new SandboxProbe { State = state });
    }

    /// <summary>Final drain (incl. a trailing partial line) + the bounded stderr excerpt, mapped to Success / Failed / ResourceExhausted by the exit code and the run's cgroup OOM evidence.</summary>
    private async Task<SandboxResult> CompleteFromSpoolAsync(SandboxHandle handle, long offset, int exitCode, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, CancellationToken ct, Func<long, CancellationToken, Task>? onCheckpoint = null, bool hasIncompleteFrame = false)
    {
        var producerExited = await WaitForProducerExitAsync(handle, ct).ConfigureAwait(false);
        if (producerExited && SuccessfulLogCopiers(handle) && await WaitForSpoolsQuiescentAsync(handle, ct).ConfigureAwait(false))
            await TryWriteLogSealAsync(handle, ct).ConfigureAwait(false);

        // The cgroup counter must be read while the leaf still exists — teardown removes it on the next line.
        var status = ExitStatusFor(handle, exitCode);

        await TearDownIsolationAsync(handle).ConfigureAwait(false);

        await DrainAllFramesAsync(Path.Combine(handle.SpoolDirectory, StdoutFile), offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        var stderr = await ReadDiagnosticTailAsync(Path.Combine(handle.SpoolDirectory, StderrFile)).ConfigureAwait(false);

        return new SandboxResult { Status = status, ExitCode = exitCode, Stdout = "", Stderr = stderr };
    }

    /// <summary>
    /// Success on 0; otherwise <see cref="SandboxStatus.ResourceExhausted"/> when the kernel OOM-killed something in
    /// THIS run's cgroup leaf (B4's <c>memory.max</c> was hit), else the plain <see cref="SandboxStatus.Failed"/>. Only
    /// a NON-ZERO exit is a candidate: a run whose over-allocating child was reaped while the agent recovered and
    /// finished cleanly did succeed, and must not be failed for surviving. A run with no cgroup (no cap requested, no
    /// delegated root, not cgroup-v2 — every macOS run) has no counter to read and keeps today's mapping exactly.
    ///
    /// <para>Reached from BOTH non-zero terminals a capped run can land on: the exit marker's own code (the usual case —
    /// the OOM killer took the agent, the supervisor survived to record 128+SIGKILL) and the vanished-with-no-marker
    /// sentinel (<c>-1</c> — the OOM killer took the supervisor too). It is NOT reached from the timeout / stall
    /// terminals: those are kills THIS side made on a timer, and our own verdict about why we killed a run outranks the
    /// cgroup's note that the run was also over its memory.</para>
    /// </summary>
    private static SandboxStatus ExitStatusFor(SandboxHandle handle, int exitCode)
    {
        if (exitCode == 0) return SandboxStatus.Success;

        if (handle.CgroupRunKey is not { Length: > 0 } key || CgroupResourceLimit.CgroupRoot is not { } root) return SandboxStatus.Failed;

        return CgroupResourceLimit.OomKillCount(root, key) > 0 ? SandboxStatus.ResourceExhausted : SandboxStatus.Failed;
    }

    /// <summary>Deadline elapsed: terminate the process tree, drain what landed, return TimedOut.</summary>
    private async Task<SandboxResult> TimeoutAsync(SandboxHandle handle, long offset, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, CancellationToken ct, Func<long, CancellationToken, Task>? onCheckpoint = null, bool hasIncompleteFrame = false)
    {
        await KillByIdAndWaitAsync(handle, ct).ConfigureAwait(false);

        await TearDownIsolationAsync(handle).ConfigureAwait(false);

        await DrainAllFramesAsync(Path.Combine(handle.SpoolDirectory, StdoutFile), offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        var stderr = await ReadDiagnosticTailAsync(Path.Combine(handle.SpoolDirectory, StderrFile)).ConfigureAwait(false);

        return new SandboxResult { Status = SandboxStatus.TimedOut, ExitCode = -1, Stdout = "", Stderr = stderr };
    }

    /// <summary>The no-progress watchdog tripped (no progress signal of any kind for the whole window): terminate the process tree, drain what landed, return Stalled — the SAME terminal it has always resolved to; only WHEN it is reached changed.</summary>
    private async Task<SandboxResult> StalledAsync(SandboxHandle handle, long offset, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, CancellationToken ct, Func<long, CancellationToken, Task>? onCheckpoint = null, bool hasIncompleteFrame = false)
    {
        await KillByIdAndWaitAsync(handle, ct).ConfigureAwait(false);

        await TearDownIsolationAsync(handle).ConfigureAwait(false);

        await DrainAllFramesAsync(Path.Combine(handle.SpoolDirectory, StdoutFile), offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        var stderr = await ReadDiagnosticTailAsync(Path.Combine(handle.SpoolDirectory, StderrFile)).ConfigureAwait(false);

        return new SandboxResult { Status = SandboxStatus.Stalled, ExitCode = -1, Stdout = "", Stderr = stderr };
    }

    /// <summary>Supervisor disappeared: it writes the marker before exiting, so re-check after a beat — a true "gone with no marker" was a kill. It is TimedOut when a controller's deadline stop is on record, or when it is a plain failure observed after its deadline, including the re-check delay; OOM evidence keeps its own verdict. Internal so a test can hand it that corpse: the loop has no signal for the gap it falls into.</summary>
    internal async Task<SandboxResult> VanishedAsync(SandboxHandle handle, long offset, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, CancellationToken ct, Func<long, CancellationToken, Task>? onCheckpoint = null, bool hasIncompleteFrame = false)
    {
        await Task.Delay(PollInterval, ct).ConfigureAwait(false);

        // The marker re-check delegates to CompleteFromSpoolAsync (which itself tears the netns down), so tear down only
        // on the genuine "gone with no marker" branch below — idempotence makes a double-call harmless either way.
        if (TryReadExitCode(Path.Combine(handle.SpoolDirectory, ExitMarkerFile), out var code))
            return await CompleteFromSpoolAsync(handle, offset, code, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        // A broker or guardian that enforces the deadline after the loop read the stop file and the clock, but before it
        // read liveness, leaves this same corpse: no marker, supervisor gone. Its stop record says the deadline killed it,
        // ahead of the OOM counter, which is cumulative: a child OOM the run survived must not claim a later deadline kill.
        if (NativeDeadlineExpired(handle)) return await TimeoutAsync(handle, offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        // Same read as the marker path, and for the same reason: the OOM killer can take the supervisor along with the
        // agent, leaving no marker at all — the cgroup counter is what tells that apart from an external kill.
        var status = ExitStatusFor(handle, exitCode: -1);

        // Without a stop record the clock may only claim a plain failure: an OOM kill just before the deadline stays
        // ResourceExhausted even though the re-check delay above carried it past the deadline.
        if (status == SandboxStatus.Failed && DateTimeOffset.UtcNow >= handle.Deadline) return await TimeoutAsync(handle, offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        await TearDownIsolationAsync(handle).ConfigureAwait(false);

        await DrainAllFramesAsync(Path.Combine(handle.SpoolDirectory, StdoutFile), offset, onFrame, ct, onCheckpoint, hasIncompleteFrame).ConfigureAwait(false);

        var stderr = await ReadVanishedDiagnosticsAsync(handle).ConfigureAwait(false);

        return new SandboxResult { Status = status, ExitCode = -1, Stdout = "", Stderr = stderr };
    }

    /// <summary>
    /// Why the tree vanished. The workload's own stderr first — but a tree that vanished without a marker may never
    /// have BECOME the workload: a bootstrap that refuses, or is killed by its own controller, before it execs leaves
    /// a spool whose stderr was never written, and this run would otherwise land Failed with nothing said about it at
    /// all. The bootstrap's account of that launch is then the only one there is.
    /// </summary>
    private static async Task<string> ReadVanishedDiagnosticsAsync(SandboxHandle handle)
    {
        var workload = await ReadDiagnosticTailAsync(Path.Combine(handle.SpoolDirectory, StderrFile)).ConfigureAwait(false);

        if (workload.Length > 0) return workload;

        var bootstrap = await ReadDiagnosticTailAsync(NativeLaunchFiles.PathFor(NativeLaunchFiles.DirectoryFor(handle.SpoolDirectory), NativeLaunchProtocol.DiagnosticsFile)).ConfigureAwait(false);

        // Labelled, because the bootstrap's lines are an account of the LAUNCH, not of the workload: a silent run
        // that something else killed would otherwise present a successful launch trace as its error text.
        return bootstrap.Length == 0 ? "" : "The workload wrote nothing to stderr. Its bootstrap said:\n" + bootstrap;
    }

    /// <summary>
    /// Deliver the spooled stderr line by line, holding one read pass at a time and never the stream — peak retention
    /// is a constant of this runner rather than a function of how much the harness wrote.
    ///
    /// <para>Bounded in both dimensions the caller pays in. <see cref="SandboxDiagnosticBudget.MaxLines"/> stops the
    /// drain on the row count and <see cref="SandboxDiagnosticBudget.MaxBytes"/> on the payload; the answered offset is
    /// where the next drain resumes, so an exhausted budget parks the remainder rather than losing it. Within a pass
    /// the read stops at the last newline unless the pass reaches the end of the source, with one exception below — a
    /// line straddling a chunk boundary would otherwise be delivered as two, each side of the byte cut opening or
    /// closing on a half-decoded character.</para>
    ///
    /// <para>A pass that can hold no newline at all is the exception, and it CONSUMES rather than stops — see
    /// <see cref="DiagnosticBoundary"/>. Such a pass holds exactly one line (a pass with a newline in it ends at that
    /// newline), so the incomplete flag belongs to the whole of what it delivered.</para>
    ///
    /// <para>The final line of the source is delivered even without a terminator: this drains a stream whose producer
    /// is gone, and what a crashing process gets out last is usually the line it never finished.</para>
    /// </summary>
    public async Task<long> DrainDiagnosticsAsync(SandboxHandle handle, long fromOffset, SandboxDiagnosticBudget budget, Func<SandboxDiagnosticLine, CancellationToken, Task> onLine, CancellationToken cancellationToken)
    {
        var path = Path.Combine(handle.SpoolDirectory, StderrFile);
        var offset = fromOffset;
        var lineBudget = budget.MaxLines;
        var byteBudget = budget.MaxBytes;

        while (lineBudget > 0 && byteBudget > 0)
        {
            var (lines, advanced, endsLine) = ReadDiagnosticLines(path, offset, lineBudget, byteBudget);

            if (advanced == offset) return offset;

            foreach (var line in lines) await onLine(new SandboxDiagnosticLine(line, endsLine), cancellationToken).ConfigureAwait(false);

            lineBudget -= lines.Count;
            byteBudget -= (int)(advanced - offset);
            offset = advanced;
        }

        return offset;
    }

    /// <summary>
    /// One bounded pass of the diagnostics spool: the bytes appended since <paramref name="offset"/>, capped at
    /// <see cref="MaxReadChunk"/>, at <paramref name="maxBytes"/> and at <paramref name="maxLines"/> whole lines, split
    /// into lines with the advanced offset that covers exactly them and whether the last of them was terminated. Its
    /// own reader rather than <see cref="ReadNewFrames"/> because that one has no line budget and its final-drain mode
    /// cuts wherever the chunk ends.
    /// </summary>
    private static (IReadOnlyList<string> Lines, long NewOffset, bool EndsLine) ReadDiagnosticLines(string path, long offset, int maxLines, int maxBytes)
    {
        if (!File.Exists(path)) return (Array.Empty<string>(), offset, true);

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        if (fs.Length <= offset) return (Array.Empty<string>(), offset, true);

        fs.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(Math.Min(fs.Length - offset, MaxReadChunk), maxBytes)];
        var read = fs.Read(buffer, 0, buffer.Length);

        var (boundary, endsLine) = DiagnosticBoundary(buffer, read, maxLines, reachesEnd: offset + read >= fs.Length);
        if (boundary == 0) return (Array.Empty<string>(), offset, true);

        return (SplitLines(Encoding.UTF8.GetString(buffer, 0, boundary)), offset + boundary, endsLine);
    }

    /// <summary>
    /// How many bytes this pass consumes, and whether what it consumed ENDS a line: through the
    /// <paramref name="maxLines"/>-th newline when the pass holds that many; otherwise every byte read when the pass
    /// <paramref name="reachesEnd"/> of the source (the producer is gone, so an unterminated last line is a whole
    /// diagnostic), and through the LAST newline when it does not.
    ///
    /// <para>The remaining case is a pass that neither reaches the end of the source nor holds a single newline — one
    /// diagnostic line longer than a read pass. It consumes the pass ANYWAY, back to its last whole character, and
    /// answers that it did not end a line. Consuming nothing there would be a dead stop, not a delay: the pass can
    /// never hold a newline however often it is retried, so the caller sees the same offset twice, reads that as a
    /// finished stream, and every diagnostic after the long line becomes unreachable through this seam while the record
    /// says the drain completed. The sibling stdout resolver forces the same progress for the same reason
    /// (<see cref="ResolveFrameBoundary"/>). What the cut costs is that the line arrives as a frame plus its continuation
    /// instead of as one frame — which the caller is told, and can record as the partial it is.</para>
    /// </summary>
    internal static (int Bytes, bool EndsLine) DiagnosticBoundary(byte[] buffer, int read, int maxLines, bool reachesEnd)
    {
        var lastNewline = 0;
        var lines = 0;

        for (var i = 0; i < read; i++)
        {
            if (buffer[i] != (byte)'\n') continue;

            lastNewline = i + 1;

            if (++lines == maxLines) return (lastNewline, true);
        }

        if (reachesEnd) return (read, true);

        return lastNewline > 0 ? (lastNewline, true) : (WholeCharacters(buffer, read), false);
    }

    /// <summary>
    /// The prefix of the pass that holds no half-decoded character, so a forced cut never puts a replacement character
    /// at either side of itself: back off over the trailing continuation bytes (<c>10xxxxxx</c>) the cut may have split
    /// off, and over the lead byte in front of them. A character that happens to END exactly at the cut is therefore
    /// deferred to the next pass rather than measured — at most four bytes for valid UTF-8 (a 4-byte sequence defers all four), and a run of stray continuation bytes defers as far back as that run extends, read again from the answered offset, which
    /// is the same trade <see cref="TailStart"/> makes at the other end of a buffer.
    ///
    /// <para>A buffer that is continuation bytes all the way to its start — a binary blob written to a diagnostic
    /// stream — has no character boundary to find, and the whole pass is taken rather than nothing: progress is what
    /// this exists to guarantee, and a decode of bytes that are not UTF-8 is lossy wherever it is cut.</para>
    /// </summary>
    internal static int WholeCharacters(byte[] buffer, int read)
    {
        var end = read;

        while (end > 0 && (buffer[end - 1] & 0xC0) == 0x80) end--;

        if (end > 0 && (buffer[end - 1] & 0x80) != 0) end--;

        return end > 0 ? end : read;
    }

    /// <summary>Read the frames that landed since <paramref name="offset"/>, emit each with its exact source range, and return the advanced offset along with whether the batch ended on a complete-line boundary.</summary>
    private static async Task<(long NewOffset, bool EndsComplete)> EmitNewFramesAsync(string path, long offset, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, bool drainPartial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var (frames, newOffset) = ReadNewFrames(path, offset, drainPartial);

        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            await onFrame(frame, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        var endsComplete = frames.Count == 0 || frames[^1].IsComplete;
        return (newOffset, endsComplete);
    }

    /// <summary>
    /// Drain every remaining frame from <paramref name="offset"/> through the spool's current end in bounded
    /// <see cref="MaxReadChunk"/> passes, including any trailing partial line. Honors <paramref name="ct"/> between
    /// every frame and chunk pass, invokes <paramref name="onCheckpoint"/> after each complete-frame batch using
    /// the same persist-events-then-advance-offset protocol as the live tail loop, and closes any dangling incomplete
    /// frame left by an exact <see cref="MaxReadChunk"/> trailing line without a newline once the producer is gone.
    /// </summary>
    internal static async Task<long> DrainAllFramesAsync(string path, long offset, Func<SandboxOutputFrame, CancellationToken, Task> onFrame, CancellationToken ct, Func<long, CancellationToken, Task>? onCheckpoint = null, bool hasIncompleteFrame = false)
    {
        ct.ThrowIfCancellationRequested();

        var endOffset = offset;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) endOffset = info.Length;
        }
        catch (FileNotFoundException)
        {
            // Keep endOffset == offset; if a prior live pass left an incomplete frame open, finalize it below.
        }

        while (offset < endOffset)
        {
            ct.ThrowIfCancellationRequested();

            var (advanced, endsComplete) = await EmitNewFramesAsync(path, offset, onFrame, drainPartial: true, ct).ConfigureAwait(false);

            if (advanced <= offset) break;

            hasIncompleteFrame = !endsComplete;

            // Advance the durable offset only on complete-line boundaries (so a mid-line secret-redaction carry is
            // never split across a crash/re-attach), matching the live observer's persist-before-checkpoint invariant.
            if (endsComplete && onCheckpoint is not null)
            {
                await onCheckpoint(advanced, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            offset = advanced;
        }

        // If the live tail consumed an exact MaxReadChunk line with no trailing newline and no further bytes arrived
        // before process exit, the producer is now gone so that open frame is complete: emit an empty terminal frame
        // at EOF so stateful frame redactors flush their held-back carry, then advance the durable checkpoint to EOF.
        if (hasIncompleteFrame)
        {
            ct.ThrowIfCancellationRequested();
            await onFrame(new SandboxOutputFrame(string.Empty, offset, offset, IsComplete: true), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (onCheckpoint is not null)
            {
                await onCheckpoint(offset, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }

        return offset;
    }

    internal readonly record struct SpoolReplayResult(long ReachedOffset, bool ReachedTarget);

    /// <summary>
    /// Replay the already-checkpointed stdout span <c>[startOffset, endOffset)</c> in bounded <see cref="MaxReadChunk"/>
    /// passes without reading past <paramref name="endOffset"/>, reporting both how far the spool actually reached and
    /// whether it reached <paramref name="endOffset"/> intact. Used on re-attach so the replacement observer can
    /// reconstruct its in-memory harness fold, run facts, and streaming redaction carry while detecting missing or
    /// truncated spools.
    /// </summary>
    internal static SpoolReplayResult ReplayFrames(string spoolDirectory, long startOffset, long endOffset, Action<SandboxOutputFrame> onFrame, CancellationToken ct)
    {
        if (endOffset <= startOffset) return new SpoolReplayResult(startOffset, true);
        if (string.IsNullOrEmpty(spoolDirectory)) return new SpoolReplayResult(startOffset, false);

        var path = Path.Combine(spoolDirectory, StdoutFile);
        var offset = startOffset;

        while (offset < endOffset)
        {
            ct.ThrowIfCancellationRequested();

            // Prefix replay runs before AttachAsync has confirmed producer exit, so an unterminated trailing slice at
            // current EOF must remain IsComplete=false (preserving redactor carry if a live producer appends more bytes).
            var (frames, advanced) = ReadNewFrames(path, offset, drainPartial: true, maxEndOffset: endOffset, treatEndAsComplete: false);
            if (advanced <= offset) break;

            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                onFrame(frame);
            }

            ct.ThrowIfCancellationRequested();

            offset = advanced;
        }

        return new SpoolReplayResult(offset, offset >= endOffset);
    }

    internal static SpoolReplayResult ReplayFrames(string spoolDirectory, long endOffset, Action<SandboxOutputFrame> onFrame, CancellationToken ct) =>
        ReplayFrames(spoolDirectory, 0, endOffset, onFrame, ct);

    /// <summary>
    /// Spool <see cref="SandboxSpec.StandardInput"/> as UTF-8 without a BOM and return its path, or <c>null</c> when the
    /// spec carries none. Created owner-only in one step rather than written then narrowed, so the prompt is never
    /// readable by anyone else for even the moment between the two.
    /// </summary>
    private static string? WriteStandardInput(SandboxSpec spec, string spoolDir)
    {
        if (spec.StandardInput is not { } input) return null;

        var path = Path.Combine(spoolDir, StdinFile);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var stream = new FileStream(path, options);
        stream.Write(StandardInputEncoding.GetBytes(input));

        return path;
    }

    internal static ProcessStartInfo BuildDurableStartInfo(SandboxSpec spec, string spoolDir, IReadOnlyList<string>? egressExecPrefix = null, IReadOnlyList<string>? cgroupExecPrefix = null, bool bootstrapSession = false)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty,
        };

        // The native exec bootstrap already owns its session on both POSIX hosts. Keep the legacy command-builder
        // shape for independent callers/tests; production supplies bootstrapSession=true and avoids another fork.
        // On Linux, the legacy path runs under `setsid` so it LEADS A NEW SESSION: a graceful-shutdown signal
        // aimed at the API's process group (a dev terminal's Ctrl-C, systemd KillMode=process) no longer reaches
        // it, so the run outlives the restart for the reconciler to recover/re-attach. `setsid` either execs the
        // shell in place or forks it, so the supervisor self-reports its real pid via the pid file rather than us
        // trusting the launched process's id. (This escapes the session/process group, NOT a cgroup or PID
        // namespace — systemd KillMode=control-group or a container teardown still stops it; that broader survival
        // is a heavier, separate concern.) macOS dev has no setsid, so run /bin/sh directly (no detach) — the
        // streaming + recovery paths are unaffected.
        if (OperatingSystem.IsLinux() && !bootstrapSession)
        {
            info.FileName = "setsid";
            info.ArgumentList.Add("/bin/sh");
        }
        else
        {
            info.FileName = "/bin/sh";
        }

        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(SupervisorScript);
        info.ArgumentList.Add("sh");          // $0 — the script reads the command + args from "$@" ($1 onward)

        // The per-run isolated config-home (Claude Code's CLAUDE_CONFIG_DIR / Codex's CODEX_HOME) doubles as the
        // sandbox's writable HOME + a writable bind, so compute + create it BEFORE building the command. Created
        // here (before launch) so bwrap's --bind source exists when the process starts.
        var configHome = spec.ConfigHomeEnvVars.Count > 0 ? Path.Combine(spoolDir, AgentConfigHomeDir) : null;
        CreateOwnerOnlyDirectory(configHome);

        // Write the run-scoped MCP server declaration (0600 — it carries the run token) into the config-home BEFORE
        // launch so the harness reads it on start. No-op when the run has no tool fabric (spec.Mcp null) or no
        // config-home (the declaration has nowhere harness-isolated to live). The path it WROTE is what a harness that
        // must be POINTED at its declaration (Claude Code) gets on its argv — one value, so the two cannot drift.
        var mcpDeclarationPath = WriteMcpDeclaration(spec, configHome);

        // Materialize the harness's projected config-home files (e.g. skills/<slug>/SKILL.md) so the CLI discovers
        // them on start. PURE (task-derived) + not secret, so — unlike the MCP declaration — the harness's
        // BuildInvocation emits them and the runner just lays the bytes down. No-op without a config-home.
        WriteConfigHomeFiles(spec.ConfigHomeFiles, configHome);

        // The actual command "$@": CONFINED under bwrap when this host supports it (fresh namespaces + read-only
        // minimal root + only the workspace/config-home writable), else the bare command (unconfined fallback). A
        // filtered-egress netns prefix (B3.2b), when present, wraps the whole chain outermost.
        AppendChildCommand(info.ArgumentList, new CommandIsolationContext(spec, configHome, mcpDeclarationPath, egressExecPrefix ?? Array.Empty<string>(), cgroupExecPrefix ?? Array.Empty<string>()));

        ApplyEnvironment(info, spec);
        WithoutProxiesWhenSealed(info.Environment, spec, egressExecPrefix ?? Array.Empty<string>());

        // Added AFTER ApplyEnvironment so they survive the scrub-driven Clear(); they are spool paths, not secrets.
        info.Environment["CSP_OUT"] = Path.Combine(spoolDir, StdoutFile);
        info.Environment["CSP_ERR"] = Path.Combine(spoolDir, StderrFile);
        info.Environment["CSP_EXIT"] = Path.Combine(spoolDir, ExitMarkerFile);
        info.Environment["CSP_LOG_COPY_STATUS"] = Path.Combine(spoolDir, LogCopyStatusFile);
        info.Environment["CSP_PID"] = Path.Combine(spoolDir, PidFile);
        info.Environment["CSP_MAX_BYTES"] = SpoolCapBytes(spec).ToString(CultureInfo.InvariantCulture);

        // Always set, like every other CSP_* path, and for the same reason: the supervisor opens this path on the HOST,
        // outside the sandbox, so a CSP_IN surviving from the spec's own environment would hand the agent any host file
        // as its stdin. Present → the prompt reaches the agent through a pipe, where no per-string kernel ceiling
        // applies. Absent → /dev/null, never the worker's own stdin.
        info.Environment["CSP_IN"] = WriteStandardInput(spec, spoolDir) ?? "/dev/null";

        // Point the config-isolating tool at the per-run home so a shelled-out CLI reads ONLY the credentials we
        // inject — never the operator's personal ~/.claude / ~/.codex. Set AFTER the scrub so the injected value wins.
        if (configHome is not null)
            foreach (var name in spec.ConfigHomeEnvVars) info.Environment[name] = configHome;

        return info;
    }

    /// <summary>
    /// Resolve <see cref="SandboxSpec.ModelBrokerHostToken"/> — everywhere it can appear in a spec — to the address the
    /// child reaches its broker at: <c>127.0.0.1</c>, always. A child sharing the worker's network finds the lease's
    /// own loopback listener there; a child in a network of its own finds the relay, which listens on that address
    /// inside the child's namespace and carries the call to the lease's socket. Total by construction: the token never
    /// survives into a child, because a base URL still carrying it would be a broken URL rather than a visibly refused one.
    ///
    /// <para>The ENV is not the only carrier, and assuming it was is what broke brokered Codex runs: a harness whose
    /// CLI ignores its base-URL env var re-emits the value on the ARGV instead (<c>CodexHarness</c>'s
    /// <c>-c model_providers.…base_url=…</c>), so <see cref="SandboxSpec.Args"/> — and, for symmetry,
    /// <see cref="SandboxSpec.Command"/> — are substituted by the same pass. The child then failed to build an HTTP
    /// request at all, which reads like a provider outage rather than an unresolved token.</para>
    ///
    /// <para>Returns the spec UNCHANGED when nothing mentions the token, which is every run whose credential was
    /// not brokered — byte-identical command, argv and env, and no allocation.</para>
    ///
    /// <para><see cref="MentionsModelBrokerHost(SandboxSpec)"/> scans only <see cref="SandboxSpec.Command"/>,
    /// <see cref="SandboxSpec.Args"/> and <see cref="SandboxSpec.Environment"/> — a harness that instead wrote the
    /// broker base URL into <see cref="SandboxSpec.ConfigHomeFiles"/> would ship the token unresolved into that file,
    /// so any such projection must route the base URL through the command, argv, or env carriers this pass covers.</para>
    /// </summary>
    internal static SandboxSpec ResolveModelBrokerHost(SandboxSpec spec)
    {
        if (!MentionsModelBrokerHost(spec)) return spec;

        var environment = spec.Environment.ToDictionary(entry => entry.Key, entry => WithModelBrokerHost(entry.Value, ModelBrokerHost), StringComparer.Ordinal);

        ExemptBrokerFromProxies(environment, ModelBrokerHost);

        return spec with
        {
            Command = WithModelBrokerHost(spec.Command, ModelBrokerHost),
            Args = spec.Args.Select(arg => WithModelBrokerHost(arg, ModelBrokerHost)).ToList(),
            Environment = environment,
        };
    }

    /// <summary>What <see cref="SandboxSpec.ModelBrokerHostToken"/> resolves to in every child — see <see cref="ResolveModelBrokerHost"/>.</summary>
    private const string ModelBrokerHost = "127.0.0.1";

    private static readonly string[] NoProxyVariables = { "NO_PROXY", "no_proxy" };

    /// <summary>
    /// Keep a child that was handed a proxy from sending its model calls there. The broker is reached on loopback, which
    /// an operator's NO_PROXY may simply omit — and inside a namespace of its own, loopback is the relay. Both
    /// spellings get the union of what the task or the worker set, because readers prefer different ones (curl, Python
    /// and Claude Code lowercase; reqwest and Go uppercase) and a spelling created with the broker alone would hide the
    /// operator's own exemptions from half of them. A child with no proxy is left as it was: a NO_PROXY written there
    /// exempts nothing, and turns off Python's lookup of the OS proxy on a macOS or Windows worker.
    /// </summary>
    private static void ExemptBrokerFromProxies(Dictionary<string, string> environment, string host)
    {
        if (!ProxyVariables.Any(name => ChildValue(environment, name) is { Length: > 0 })) return;

        var exempt = BrokerExempt(NoProxyVariables.Select(name => ChildValue(environment, name)), host);

        environment["NO_PROXY"] = exempt;
        environment["no_proxy"] = LowercaseExempt(exempt);
    }

    /// <summary>What the child sees for <paramref name="name"/>: the task's own value, else the worker's — but only a worker variable the scrub keeps (<see cref="EnvAllowlist"/>). The worker's <c>ALL_PROXY</c> never reaches the child, so it must not count as a proxy the child was handed.</summary>
    private static string? ChildValue(IReadOnlyDictionary<string, string> environment, string name) => environment.TryGetValue(name, out var own) ? own : EnvAllowlist.Contains(name) ? Environment.GetEnvironmentVariable(name) : null;

    /// <summary>The exemption list: every entry either spelling already carried, plus the broker's host — kept beside a <c>*</c>, which the uppercase readers honour as an entry but never match an IP address against.</summary>
    internal static string BrokerExempt(IEnumerable<string?> spellings, string host)
    {
        var entries = spellings.SelectMany(value => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return string.Join(",", entries.Contains(host, StringComparer.OrdinalIgnoreCase) ? entries : entries.Append(host));
    }

    /// <summary>What <c>no_proxy</c> gets: a lone <c>*</c> when the list holds one, because its lowercase-first readers honour "bypass everything" only as the WHOLE value — which already covers the broker — and would proxy every other host once an entry joined it.</summary>
    internal static string LowercaseExempt(string exempt) => exempt.Split(',').Contains("*") ? "*" : exempt;

    /// <summary>Whether any carrier in this spec still holds the broker-host token — the one read that decides whether a launch pays for the substitution at all.</summary>
    private static bool MentionsModelBrokerHost(SandboxSpec spec) =>
        MentionsModelBrokerHost(spec.Command) || spec.Args.Any(MentionsModelBrokerHost) || spec.Environment.Values.Any(MentionsModelBrokerHost);

    private static bool MentionsModelBrokerHost(string value) => value.Contains(SandboxSpec.ModelBrokerHostToken, StringComparison.Ordinal);

    private static string WithModelBrokerHost(string value, string host) => value.Replace(SandboxSpec.ModelBrokerHostToken, host, StringComparison.Ordinal);

    /// <summary>
    /// Whether this launch SHARES a network with the host rather than getting a fresh empty one. A non-empty egress
    /// prefix means the chain already runs inside a filtered netns, which bwrap must inherit (re-unsharing would
    /// discard the very allowlist that was set up). The single source of truth for the argv AND for the launch's
    /// recorded <see cref="SandboxConfinement.NetworkSevered"/>, so the record and the command line cannot disagree.
    /// </summary>
    private static bool ShareNetwork(SandboxSpec spec, IReadOnlyList<string> egressExecPrefix) => egressExecPrefix.Count > 0 || spec.AllowNetwork;

    /// <summary>The proxy variables a child inherits from the worker (and may be handed by its task) to reach a model API through an egress proxy.</summary>
    private static readonly string[] ProxyVariables = { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" };

    /// <summary>
    /// Drop the proxy variables from a SEALED launch's environment. Its only destination is its broker, through the
    /// relay on its own loopback — a proxy is unreachable from a network that is off, and a CLI that honours the
    /// variables would send every call it does not exempt there and fail as if the provider were down. The worker's own
    /// hop to the provider keeps its proxy. An allowlist run keeps its proxy, which its allowlist may well admit, and
    /// reaches the relay past it through the loopback exemption in NO_PROXY.
    /// </summary>
    internal static void WithoutProxiesWhenSealed(IDictionary<string, string?> environment, SandboxSpec spec, IReadOnlyList<string> egressExecPrefix)
    {
        if (!SealedEgress(spec, egressExecPrefix.Count > 0, BubblewrapSandbox.Available is not null)) return;

        foreach (var name in ProxyVariables) environment.Remove(name);
    }

    /// <summary>Whether this launch is SEALED to its broker: its network is off and the relay carries it to that broker, its one destination. Read by the proxy strip and the launch's confinement record, beside <see cref="ShareNetwork"/>; over the same two host facts as <see cref="RelaysModelBroker"/>.</summary>
    internal static bool SealedEgress(SandboxSpec spec, bool inNamespace, bool confines) => !spec.AllowNetwork && RelaysModelBroker(spec, inNamespace, confines);

    /// <summary>
    /// What this launch's confinement RECORD says, from the same derivations its argv is built from: whether
    /// <paramref name="bwrap"/> confined it at all, whether its network was severed, and whether it was sealed to its
    /// broker. Pure over the host's facts, so the record for every posture is testable on any host.
    /// </summary>
    internal static SandboxConfinement LaunchConfinement(SandboxSpec spec, IReadOnlyList<string> egressExecPrefix, string? bwrap, string? unavailableReason) =>
        BubblewrapSandbox.DeriveConfinement(bwrap, unavailableReason, ShareNetwork(spec, egressExecPrefix), EgressAllowlist(spec, egressExecPrefix), SealedEgress(spec, egressExecPrefix.Count > 0, bwrap is not null));

    /// <summary>
    /// Whether this launch starts its CLI behind the <c>codespace-mcp relay</c> (<see cref="ModelBrokerRelay"/>): its
    /// model is brokered, the lease has a socket, and the child's network is its own on this host — the chain runs in a
    /// filtered-egress namespace (<paramref name="inNamespace"/>), or bubblewrap confines it (<paramref name="confines"/>)
    /// into a fresh one. The ONE predicate the argv, the proxy strip, the confinement record and the admission all
    /// read, so no two of them can disagree about which children reach their broker through the socket.
    /// </summary>
    internal static bool RelaysModelBroker(SandboxSpec spec, bool inNamespace, bool confines) =>
        spec.ModelBrokerPort is not null && spec.ModelBrokerSocketPath is { Length: > 0 } && ChildNetworkIsPrivate(spec, inNamespace, confines);

    /// <summary>
    /// Whether the child's network is not the worker's: it runs in a filtered-egress namespace, or bubblewrap confines it
    /// and gives it a fresh one (<see cref="BubblewrapSandbox.SeversNetwork"/> — network off, or an allowlist bwrap
    /// cannot enforce). Such a child cannot reach the broker's loopback port. An unconfined child shares the worker's
    /// network whatever the spec asked, and reaches it directly.
    /// </summary>
    internal static bool ChildNetworkIsPrivate(SandboxSpec spec, bool inNamespace, bool confines) =>
        inNamespace || confines && BubblewrapSandbox.SeversNetwork(spec.AllowNetwork, spec.EgressAllowlist);

    /// <summary>
    /// The allowlist bwrap's OWN egress policy sees. Inside a filtered netns the namespace IS the enforcement, so the
    /// allowlist is withheld (bwrap must inherit that network, not re-derive its own and unshare it away). Like
    /// <see cref="ShareNetwork"/>, the single source of truth for the argv AND for the launch's recorded
    /// <see cref="SandboxConfinement.NetworkSevered"/> — an allowlist bwrap cannot enforce severs egress, and the
    /// record has to say so.
    /// </summary>
    private static IReadOnlyList<string>? EgressAllowlist(SandboxSpec spec, IReadOnlyList<string> egressExecPrefix) => egressExecPrefix.Count > 0 ? null : spec.EgressAllowlist;

    /// <summary>
    /// Append the agent command as the supervisor's <c>"$@"</c>: rewritten as a bubblewrap invocation
    /// (filesystem + namespace confinement, see <see cref="PlanFor"/>) when <see cref="BubblewrapSandbox.Available"/>,
    /// else the bare command — the unconfined fallback on macOS dev, a host without <c>bwrap</c>, or one that denies
    /// unprivileged user namespaces.
    /// </summary>
    private static void AppendChildCommand(System.Collections.ObjectModel.Collection<string> argv, CommandIsolationContext context)
    {
        // Fail-closed: a deployment that mandates isolation (Sandbox:RequireConfinement) must never run unconfined.
        BubblewrapSandbox.EnsureSatisfiable(BubblewrapSandbox.Available, BubblewrapSandbox.IsRequired);

        foreach (var arg in ChildCommand(context, BubblewrapSandbox.Available, ProcessRlimits.Available)) argv.Add(arg);
    }

    /// <summary>
    /// The whole <c>"$@"</c> chain for this launch, given the host's <paramref name="bwrap"/> and
    /// <paramref name="prlimit"/> (null where absent): <c>cgroup → netns → prlimit → bwrap → relay → cli</c>, each layer
    /// present only where it applies. Pure over those two facts, so every host's chain is testable on any host.
    /// </summary>
    internal static IReadOnlyList<string> ChildCommand(CommandIsolationContext context, string? bwrap, string? prlimit)
    {
        var (spec, _, _, egressExecPrefix, cgroupExecPrefix) = context;

        // 1. Filesystem + namespace confinement (bubblewrap), innermost, with the broker relay just inside it.
        var (command, args) = ConfinedCommand(context, bwrap);

        // 2. Resource caps (prlimit) — outermost WITHIN "$@" ONLY: it wraps the agent chain, never the supervisor shell
        //    that owns the spool. So its RLIMIT_FSIZE bounds files the AGENT writes, and cannot bound out.log/err.log at
        //    all: those are written by the supervisor's own (unlimited) FIFO copier children, and RLIMIT_FSIZE does not
        //    apply to pipe writes either. The spool's byte budget is enforced by those bounded copiers (CSP_MAX_BYTES,
        //    SpoolCapBytes) instead. Fork-bomb + runaway-agent-file caps; memory-RSS + total-disk need the cgroup tier.
        if (prlimit is not null)
            (command, args) = ProcessRlimits.Wrap(prlimit, command, args, ProcessRlimits.EffectiveMaxProcesses(spec.MaxProcesses), ProcessRlimits.EffectiveMaxFileSizeMb(spec.MaxFileSizeMb));

        // 4. cgroup self-add (sh -c 'echo $$ > procs && exec "$@"'), OUTERMOST — places the WHOLE chain into the per-run
        //    resource-capped cgroup on the HOST before entering the netns; cgroup membership is inherited across the
        //    netns/prlimit/bwrap unshares, so the agent + every descendant are capped. Empty ⇒ byte-identical.
        // 3. Filtered-egress netns (ip netns exec <ns>) — enters the per-run filtered network namespace before
        //    prlimit/bwrap/agent, so the entire chain's only egress is the nftables allowlist. Empty (no prefix)
        //    ⇒ byte-identical to a run without an enforceable allowlist.
        return [.. cgroupExecPrefix, .. egressExecPrefix, command, .. args];
    }

    /// <summary>
    /// The CLI as whatever confines it runs it. Under bubblewrap: the CLI's own sandbox stood down (a CLI that brings
    /// an OS sandbox of its own has it stood down HERE and nowhere else — the one decision that wraps the command — so
    /// it cannot lose it on a launch that did not get ours), then the broker relay, then bubblewrap around both, so the
    /// relay binds the sandbox's loopback and the stand-down still lands on the CLI's own argv. Without bubblewrap, the
    /// relay alone, for a child that is in a namespace all the same (an allowlist on a host with no userns).
    /// </summary>
    private static (string Command, IReadOnlyList<string> Args) ConfinedCommand(CommandIsolationContext context, string? bwrap)
    {
        var (spec, configHome, mcpDeclarationPath, egressExecPrefix, _) = context;
        var inNamespace = egressExecPrefix.Count > 0;

        // The declaration the write above laid down is inside the config-home, which bwrap binds writable at its own
        // absolute path below — so the path on the argv resolves inside the sandbox exactly as it does outside it.
        var args = ArgsWithMcpDeclaration(spec, mcpDeclarationPath);

        if (bwrap is null) return WithModelBrokerRelay(spec, RelaysModelBroker(spec, inNamespace, confines: false), spec.Command, args);

        var (command, relayed) = WithModelBrokerRelay(spec, RelaysModelBroker(spec, inNamespace, confines: true), spec.Command, WithRunnerConfinement(args, spec.WhenRunnerConfines));

        return (bwrap, BubblewrapSandbox.BuildArgs(PlanFor(spec, command, relayed, configHome, egressExecPrefix)));
    }

    /// <summary>The CLI behind the broker relay when <paramref name="relays"/> (<see cref="RelaysModelBroker"/>); otherwise exactly the command and argv it was given.</summary>
    private static (string Command, IReadOnlyList<string> Args) WithModelBrokerRelay(SandboxSpec spec, bool relays, string command, IReadOnlyList<string> args) =>
        relays ? ModelBrokerRelay.Wrap(McpProxyBinaryPath(), spec.ModelBrokerPort!.Value, spec.ModelBrokerSocketPath!, command, args) : (command, args);

    /// <summary>
    /// What bubblewrap confines this launch to: the ONLY writable host paths are the config home and — unless the spec
    /// may only read it — the workspace, which is otherwise mounted read-only. The MCP socket's dedicated dir, the
    /// broker socket's, and the helper's own files are read-only. <paramref name="command"/> and <paramref name="args"/>
    /// are what runs inside — the CLI, or the relay in front of it. Pure over its inputs, so the spec-to-mount mapping is
    /// testable on a host that cannot confine.
    /// </summary>
    internal static BwrapPlan PlanFor(SandboxSpec spec, string command, IReadOnlyList<string> args, string? configHome, IReadOnlyList<string> egressExecPrefix)
    {
        var writable = new List<string>();
        if (!string.IsNullOrEmpty(spec.WorkingDirectory) && !spec.ReadOnlyWorkingDirectory) writable.Add(spec.WorkingDirectory);
        if (configHome is not null) writable.Add(configHome);

        var readOnlyExtra = new List<string>(spec.ReadOnlyPaths);

        // Bind the run's MCP socket so the spawned codespace-mcp proxy can connect to it. A SOCKET, not a dir, so bind
        // its PARENT dir — the DEDICATED <spool>/mcp/<segment>/ holding ONLY the socket (never the spool's
        // out.log/err.log/exit/pid — design §3b / Attack 4). READ-ONLY: connect() needs no write, and a read-only mount
        // is what stops the agent unlinking the socket or planting a file beside it. The directory, not the file, so a
        // restarted worker's new socket inode at the same path is still reached. --unshare-net severs TCP but a bound
        // UDS survives — the whole reason the transport is a socket. The proxy is bound FILE BY FILE at its absolute
        // identity-bound path, never its directory: that is the worker's own app dir, appsettings.json and all. No-op
        // when the run has no tool fabric.
        if (spec.Mcp is { SocketPath: { Length: > 0 } socketPath } && Path.GetDirectoryName(socketPath) is { Length: > 0 } socketDir)
        {
            readOnlyExtra.Add(socketDir);
            readOnlyExtra.AddRange(McpProxyFiles(McpProxyBinaryPath()));
        }

        readOnlyExtra.AddRange(ModelBrokerRelayPaths(spec, egressExecPrefix));

        return new BwrapPlan
        {
            Command = command,
            Args = args,
            WorkingDirectory = spec.WorkingDirectory,
            WorkingDirectoryReadOnly = spec.ReadOnlyWorkingDirectory,
            HomeDir = configHome,
            WritablePaths = writable,
            ReadOnlyExtraPaths = readOnlyExtra,
            // In a filtered netns: share it (don't --unshare-net) so the agent inherits the allowlist-filtered
            // egress; pass no allowlist (the netns enforces it). Otherwise: today's behaviour exactly. Both read
            // the same helpers the launch stamps its confinement record from, so the two cannot disagree.
            ShareNetwork = ShareNetwork(spec, egressExecPrefix),
            EgressAllowlist = EgressAllowlist(spec, egressExecPrefix),
        };
    }

    /// <summary>
    /// What a relayed launch needs bound read-only beyond the rest (<see cref="PlanFor"/> runs only where bubblewrap
    /// confines): the broker socket's own directory, the same rule as the MCP socket's; the helper that runs the relay,
    /// file by file; and the CLI's own directory when it is an absolute path outside the read-only roots, which
    /// bubblewrap would have bound had the CLI been the command, and the relay now is. Empty for every other launch,
    /// so its argv is exactly what it was.
    /// </summary>
    private static IEnumerable<string> ModelBrokerRelayPaths(SandboxSpec spec, IReadOnlyList<string> egressExecPrefix)
    {
        if (!RelaysModelBroker(spec, egressExecPrefix.Count > 0, confines: true)) return Array.Empty<string>();

        var paths = new List<string> { Path.GetDirectoryName(spec.ModelBrokerSocketPath!)! };

        paths.AddRange(McpProxyFiles(McpProxyBinaryPath()));

        if (BubblewrapSandbox.CommandDirectoryToBind(spec.Command) is { } cliDirectory) paths.Add(cliDirectory);

        return paths;
    }

    /// <summary>
    /// The ABSOLUTE host path of the <c>codespace-mcp</c> proxy binary: the <see cref="McpProxyPathEnvVar"/> override
    /// when set (an air-gapped mirror), else <c>codespace-mcp</c> next to the running assembly. Identity-bound into the
    /// sandbox, so this is also the in-sandbox command the harness declares — single source of truth for both the
    /// executor's <c>McpDeclarationContext.ProxyCommand</c> and the runner's read-only binds of its files.
    /// </summary>
    public static string McpProxyBinaryPath() =>
        Environment.GetEnvironmentVariable(McpProxyPathEnvVar) is { Length: > 0 } p ? p : Path.Combine(AppContext.BaseDirectory, McpProxyFile);

    /// <summary>
    /// The files the <c>codespace-mcp</c> helper at <paramref name="proxyPath"/> starts from: its apphost, and beside it
    /// the dll the apphost loads plus the <c>.deps.json</c> and <c>.runtimeconfig.json</c> the host reads for it. The
    /// sidecars carry the ASSEMBLY's name, not the apphost's, because the apphost has <c>codespace-mcp.dll</c> baked in.
    /// The runtime comes from the shared framework, which the image installs under the read-only <c>/usr</c> root. A
    /// test pins that the helper's <c>.deps.json</c> lists nothing beyond itself, so this set is everything it needs. A
    /// bare name has no directory to find the sidecars in, so it yields nothing, as the directory bind it replaces did.
    /// </summary>
    internal static IReadOnlyList<string> McpProxyFiles(string proxyPath)
    {
        if (Path.GetDirectoryName(proxyPath) is not { Length: > 0 } directory) return Array.Empty<string>();

        return new[] { proxyPath, Path.Combine(directory, McpProxyFile + ".dll"), Path.Combine(directory, McpProxyFile + ".deps.json"), McpProxyRuntimeConfig(directory) };
    }

    /// <summary>
    /// Whether the helper at <paramref name="proxyPath"/> is a self-contained publish of several files, which starts only
    /// from its whole directory: its <c>.runtimeconfig.json</c> names no shared framework, so the host loads the runtime
    /// from the libraries beside the apphost, and <see cref="McpProxyFiles"/> binds none of them. Inside the sandbox such
    /// a helper exits before it connects, so the executor refuses to wire a run to it. A framework-dependent build names
    /// its framework, and a single-file publish carries its runtimeconfig inside the apphost; both start from the files
    /// bound. A runtimeconfig the worker cannot read or parse is not refused here: the host reports it when the helper
    /// starts, as it did before.
    /// </summary>
    internal static bool McpProxyNeedsItsDirectory(string proxyPath)
    {
        if (Path.GetDirectoryName(proxyPath) is not { Length: > 0 } directory) return false;

        var runtimeConfig = McpProxyRuntimeConfig(directory);

        if (!File.Exists(runtimeConfig)) return false;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(runtimeConfig));

            return !NamesSharedFramework(document.RootElement);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The helper's <c>.runtimeconfig.json</c> in <paramref name="directory"/>, named for the <c>codespace-mcp</c> assembly the apphost has baked in, whatever the apphost itself is called.</summary>
    private static string McpProxyRuntimeConfig(string directory) => Path.Combine(directory, McpProxyFile + ".runtimeconfig.json");

    /// <summary>The host's own test for a framework-dependent app: <c>runtimeOptions</c> names a <c>framework</c> or <c>frameworks</c>. Without either, the host runs the app self-contained.</summary>
    private static bool NamesSharedFramework(JsonElement runtimeConfig) =>
        runtimeConfig.TryGetProperty("runtimeOptions", out var options) && (options.TryGetProperty("framework", out _) || options.TryGetProperty("frameworks", out _));

    /// <summary>The spool root: <c>Agents:RunSpoolDirectory</c> when configured, else where <see cref="CodeSpace.Core.Settings.DurableRoots"/> puts it — the path the container image already creates, or a per-user one off a container. Surviving a pod restart is what re-attach needs, so a deployment whose pods are replaced points this at a volume.</summary>
    internal static string SpoolRoot() =>
        CodeSpace.Core.Settings.DurableRoots.AgentRunSpool(CodeSpace.Core.Settings.RuntimeSettings.Current.AgentRunSpoolDirectory);

    internal static string SpoolDirectoryFor(string spoolKey) => Path.Combine(SpoolRoot(), spoolKey);

    /// <summary>
    /// The per-run MCP listener socket path — normally <c>&lt;spoolDir&gt;/mcp/&lt;socketId&gt;/s</c> so it is reaped
    /// with the spool and the runner binds the SAME path. BUT an <c>AF_UNIX</c> address can't exceed
    /// <see cref="UnixSocketPathCap"/> bytes, and a long spool root can overflow that on macOS — so when the canonical
    /// path is too long this falls back to a SHORT temp path, <c>&lt;temp&gt;/cs-mcp/&lt;socketId&gt;/s</c> (see
    /// <see cref="McpShortSocketRoot"/>). Both
    /// shapes obey the same two rules: the socket's parent directory belongs to ONE run and holds ONLY the socket (the
    /// bwrap bind of that parent therefore exposes nothing else — design §3b / Attack 4), and its name is
    /// <paramref name="socketId"/>.
    ///
    /// <para><b>Why the caller must supply <paramref name="socketId"/>.</b> This used to be a pure function of the run
    /// id, which made the listener's address computable by anything that knew the id — and the run id is not a secret
    /// (it travels in URLs, events and artifacts). A sibling process under the same uid could therefore address another
    /// run's endpoint directly, with only the token left between it and that run's team-scoped tools; and on a host
    /// where bwrap is unavailable — the posture <c>Sandbox:RequireConfinement</c> leaves permitted — nothing stopped it
    /// reaching the path at all. <paramref name="socketId"/> is a 128-bit CSPRNG id minted per run
    /// (<c>McpRunToken.MintPathId</c>) and carried on the run's own durable handle, so the ONLY way to the path is
    /// through the handle. There is deliberately no overload that derives one from a run id.</para>
    /// </summary>
    internal static string McpSocketPathFor(string spoolKey, string socketId) => RunSocketPathFor(spoolKey, socketId, McpSocketDir, McpShortSocketRoot);

    /// <summary>
    /// The per-lease model-broker socket path — <c>&lt;spoolDir&gt;/broker/&lt;socketId&gt;/s</c>, or
    /// <c>&lt;temp&gt;/cs-broker/&lt;socketId&gt;/s</c> past the <see cref="UnixSocketPathCap"/>. The SAME layout rule as
    /// <see cref="McpSocketPathFor"/>, under the broker's own directory names: the socket's parent belongs to one lease
    /// and holds only the socket, so a sandbox's bind of that parent exposes nothing else, and the name is an
    /// unguessable <paramref name="socketId"/> the caller mints — there is no overload that derives one from a run id.
    /// </summary>
    internal static string ModelBrokerSocketPathFor(string spoolKey, string socketId) => RunSocketPathFor(spoolKey, socketId, ModelBrokerSocketDir, ModelBrokerShortSocketRoot);

    /// <summary>The one socket-path layout both per-run sockets follow — see <see cref="McpSocketPathFor"/> for the two shapes and why the caller supplies the id.</summary>
    private static string RunSocketPathFor(string spoolKey, string socketId, string socketDir, string shortSocketRoot)
    {
        var canonical = Path.Combine(SpoolDirectoryFor(spoolKey), socketDir, socketId, McpSocketFile);

        if (canonical.Length <= UnixSocketPathCap) return canonical;

        // Intentionally temp-rooted: the canonical path overflowed BECAUSE the spool root is long, so the short socket
        // must live elsewhere. Still per-run and still unguessable (~temp+30 chars < cap on macOS), unlinked on dispose;
        // if even this overflows a pathological temp dir, the executor's fail-soft logs a Warning rather than crashes.
        return Path.Combine(Path.GetTempPath(), shortSocketRoot, socketId, McpSocketFile);
    }

    /// <summary>
    /// The address a run launched BEFORE the socket id existed is bound at — derived from the run key exactly as
    /// <see cref="McpSocketPathFor"/> used to derive it: <c>&lt;spool&gt;/&lt;key&gt;/mcp/mcp.sock</c>, or the short
    /// <c>&lt;temp&gt;/cs-mcp/&lt;key&gt;/s</c> when that overflowed the cap. What is frozen here is the SHAPE — the run
    /// key as the path's own segment, and the literal <c>mcp.sock</c> / <c>s</c> leaf the old code wrote. The two
    /// directory names it still reads off <see cref="McpSocketDir"/> / <see cref="McpShortSocketRoot"/> are LIVE
    /// references, deliberately: those name where the sockets of this deploy generation live too, so a rename must
    /// move both at once or a pre-field re-attach would bind an address nothing is listening on. Renaming either is
    /// therefore a decision about the runs in flight, not a refactor.
    ///
    /// <para>It exists for ONE deploy generation and has exactly one caller. A run in flight when the socket id ships
    /// has a handle with no <c>SandboxHandle.McpSocketPath</c> and a live detached agent whose 0600 declaration points
    /// at precisely this path — so a re-attach binding it re-opens the fabric that agent is already talking to, which
    /// is not a guess. It is removable as soon as no pre-field handle can still be re-attached (the spool reaper's
    /// window): no launch has produced a path of this shape since, so a later caller would only ever bind a socket
    /// nobody is connected to.</para>
    /// </summary>
    internal static string LegacyDerivedMcpSocketPathFor(string spoolKey)
    {
        var canonical = Path.Combine(SpoolDirectoryFor(spoolKey), McpSocketDir, "mcp.sock");

        return canonical.Length <= UnixSocketPathCap ? canonical : Path.Combine(Path.GetTempPath(), McpShortSocketRoot, spoolKey, "s");
    }

    /// <summary>
    /// Write the harness-rendered MCP server declaration 0600 into the config-home (it carries the run token, so it must
    /// never be group/other-readable). The harness owns the FORMAT — it already rendered <see cref="McpServerWiring.Content"/>
    /// — so the runner stays dumb: it writes the bytes verbatim, no render. No-op when the run has no tool fabric
    /// (<c>spec.Mcp</c> null) or no config-home (nowhere harness-isolated to put it — a run without config
    /// isolation can't host the proxy declaration without leaking it into a shared dir). The name is resolved by
    /// <see cref="DeclarationFileName"/>; on POSIX the file is then chmod'd 0600 (a no-op on Windows where unix modes
    /// don't apply — the per-run dir + token are the gate).
    ///
    /// <para>Returns the ABSOLUTE path it wrote, or null when it wrote nothing. That return is the ONLY source of the
    /// path <see cref="ArgsWithMcpDeclaration"/> puts on the argv of a harness that must be pointed at its declaration
    /// — write and argv cannot name different files.</para>
    /// </summary>
    internal static string? WriteMcpDeclaration(SandboxSpec spec, string? configHome)
    {
        if (spec.Mcp is not { } wiring || configHome is null) return null;

        var path = Path.Combine(configHome, DeclarationFileName(spec, wiring));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        File.WriteAllText(path, wiring.Content);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        return path;
    }

    /// <summary>
    /// Where the declaration lands inside the config-home. A harness that DISCOVERS its declaration by a fixed name
    /// (Codex reads <c>CODEX_HOME/config.toml</c>) has no choice — that name is its contract, so it is used verbatim.
    /// A harness that is POINTED at the file (<see cref="SandboxSpec.McpDeclarationArgs"/>, Claude Code's
    /// <c>--mcp-config</c>) can be pointed anywhere, so the name gets a 128-bit CSPRNG segment: the file carries the
    /// run's live capability token, and a fixed name inside a run-id-derived directory is a location anything that
    /// knows the run id can name. The extension is preserved — the CLI is handed a real path either way, and a rename
    /// must not change what the file looks like to it.
    /// </summary>
    private static string DeclarationFileName(SandboxSpec spec, McpServerWiring wiring) =>
        spec.McpDeclarationArgs.Count == 0 ? wiring.RelativeFileName : $"mcp-{Mcp.McpRunToken.MintPathId()}{Path.GetExtension(wiring.RelativeFileName)}";

    /// <summary>
    /// The child's argv under OUR confinement: the CLI's own sandbox fragment swapped for its stand-down
    /// (<see cref="SandboxSpec.WhenRunnerConfines"/>), in place, everything else untouched. Returns
    /// <paramref name="args"/> itself when the spec declares nothing to swap.
    ///
    /// <para>Throws unless the fragment occurs exactly once: a harness whose argv drifted from what it declared must stop
    /// the launch loudly, never run with its own sandbox half-replaced or with two of them.</para>
    /// </summary>
    internal static IReadOnlyList<string> WithRunnerConfinement(IReadOnlyList<string> args, ArgsSubstitution? substitution)
    {
        if (substitution is null) return args;

        var at = IndexesOf(args, substitution.Replace).ToList();

        if (at.Count != 1)
            throw new InvalidOperationException($"The command declares its own sandbox as [{string.Join(' ', substitution.Replace)}] but its argv carries that {at.Count} times, not once; refusing to launch it with its sandbox half-replaced.");

        return args.Take(at[0]).Concat(substitution.With).Concat(args.Skip(at[0] + substitution.Replace.Count)).ToList();
    }

    /// <summary>Every position at which <paramref name="run"/> starts as a contiguous run of <paramref name="args"/>.</summary>
    private static IEnumerable<int> IndexesOf(IReadOnlyList<string> args, IReadOnlyList<string> run)
    {
        if (run.Count == 0) yield break;

        for (var i = 0; i + run.Count <= args.Count; i++)
            if (Enumerable.Range(0, run.Count).All(j => args[i + j] == run[j])) yield return i;
    }

    /// <summary>
    /// The child's argv: the harness's <see cref="SandboxSpec.McpDeclarationArgs"/> — its own flags for LOADING the
    /// declaration, with <see cref="SandboxSpec.McpDeclarationPathToken"/> resolved to
    /// <paramref name="declarationPath"/> — spliced AHEAD of <see cref="SandboxSpec.Args"/>, then the harness's own
    /// args unchanged. Ahead, because a variadic load flag adjacent to a trailing positional prompt swallows it.
    ///
    /// <para>Returns <see cref="SandboxSpec.Args"/> UNCHANGED — byte-identical argv — whenever the harness declares no
    /// such flags (Codex reads its declaration out of <c>CODEX_HOME</c> itself) or the launch wrote no declaration
    /// (no fabric / no config home). The second case is not cosmetic: pointing a CLI at a declaration file that does
    /// not exist is a hard startup error, which would turn today's honest tool-less degradation into a dead run.</para>
    /// </summary>
    internal static IReadOnlyList<string> ArgsWithMcpDeclaration(SandboxSpec spec, string? declarationPath)
    {
        if (spec.McpDeclarationArgs.Count == 0 || declarationPath is null) return spec.Args;

        var args = new List<string>(spec.McpDeclarationArgs.Count + spec.Args.Count);

        foreach (var arg in spec.McpDeclarationArgs)
            args.Add(arg == SandboxSpec.McpDeclarationPathToken ? declarationPath : arg);

        args.AddRange(spec.Args);

        return args;
    }

    /// <summary>
    /// Write the harness's projected config-home files (skill <c>SKILL.md</c> artifacts, …) into the per-run config-home,
    /// each at its config-home-relative path with intermediate dirs created. No-op without a config-home (nowhere
    /// isolated to put them). These are NOT secrets (default perms — the per-run dir is the boundary), unlike the 0600
    /// MCP declaration; a file marked <see cref="ConfigHomeFile.IsExecutable"/> (a hook script the harness config invokes
    /// by direct path) additionally gets +x — without it the shell's exec fails with 126 and the hook silently never runs.
    /// The harness owns the content; the runner lays the bytes down verbatim. A relative path that
    /// would escape the config-home is skipped — the last gate before a write, though the slug is already sanitized upstream.
    /// </summary>
    internal static void WriteConfigHomeFiles(IReadOnlyList<ConfigHomeFile> files, string? configHome)
    {
        if (configHome is null || files.Count == 0) return;

        var root = Path.GetFullPath(configHome) + Path.DirectorySeparatorChar;

        foreach (var file in files)
        {
            var path = Path.GetFullPath(Path.Combine(configHome, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

            if (!path.StartsWith(root, StringComparison.Ordinal)) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content);

            if (file.IsExecutable && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>
    /// Read the bytes appended since <paramref name="offset"/> and split them into whole lines. Cuts the read at
    /// the LAST newline (so a multi-byte UTF-8 char is never split across a poll), leaving the trailing partial
    /// for the next read — unless <paramref name="drainPartial"/> (final drain), where the remainder is emitted
    /// too. Returns the lines and the new offset. Internal + static so it's unit-pinned.
    /// </summary>
    internal static (IReadOnlyList<string> Lines, long NewOffset) ReadNewLines(string path, long offset, bool drainPartial)
    {
        var (frames, newOffset) = ReadNewFrames(path, offset, drainPartial);
        return (frames.Select(frame => frame.Text).ToList(), newOffset);
    }

    /// <summary>
    /// Read stdout as frames whose exact half-open source ranges survive decoding. LF and CRLF are removed from the
    /// delivered text but remain in the range; a forced bounded cut backs off to a whole UTF-8 character and is marked
    /// incomplete, while a terminal drain makes the unterminated tail a complete final frame.
    /// </summary>
    internal static (IReadOnlyList<SandboxOutputFrame> Frames, long NewOffset) ReadNewFrames(string path, long offset, bool drainPartial, long? maxEndOffset = null, bool treatEndAsComplete = true)
    {
        if (!File.Exists(path)) return (Array.Empty<SandboxOutputFrame>(), offset);

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var limit = maxEndOffset is { } cap ? Math.Min(fs.Length, cap) : fs.Length;
        if (limit <= offset) return (Array.Empty<SandboxOutputFrame>(), offset);

        fs.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(limit - offset, MaxReadChunk)];
        var read = fs.Read(buffer, 0, buffer.Length);
        var boundary = ResolveFrameBoundary(buffer, read, drainPartial, reachesEnd: treatEndAsComplete && offset + read >= fs.Length);

        if (boundary.Bytes == 0) return (Array.Empty<SandboxOutputFrame>(), offset);

        var frames = new List<SandboxOutputFrame>();
        var frameStart = 0;

        for (var i = 0; i < boundary.Bytes; i++)
        {
            if (buffer[i] != (byte)'\n') continue;

            var textEnd = i > frameStart && buffer[i - 1] == (byte)'\r' ? i - 1 : i;
            frames.Add(Frame(buffer, frameStart, textEnd, offset, i + 1, isComplete: true));
            frameStart = i + 1;
        }

        if (frameStart < boundary.Bytes)
            frames.Add(Frame(buffer, frameStart, boundary.Bytes, offset, boundary.Bytes, boundary.IsComplete));

        return (frames, offset + boundary.Bytes);
    }

    private static SandboxOutputFrame Frame(byte[] buffer, int textStart, int textEnd, long offset, int sourceEnd, bool isComplete) =>
        new(Encoding.UTF8.GetString(buffer, textStart, textEnd - textStart), offset + textStart, offset + sourceEnd, isComplete);

    /// <summary>How many bytes this pass consumes and whether its non-newline tail is a whole final frame.</summary>
    private static (int Bytes, bool IsComplete) ResolveFrameBoundary(byte[] buffer, int read, bool drainPartial, bool reachesEnd)
    {
        if (drainPartial && reachesEnd) return (read, true);

        for (var i = read - 1; i >= 0; i--)
            if (buffer[i] == (byte)'\n') return (i + 1, true);

        return read == MaxReadChunk || drainPartial ? (WholeCharacters(buffer, read), false) : (0, false);
    }

    /// <summary>Split decoded spool text into lines: drop the empty remainder after a final newline, keep a non-empty trailing partial, and trim a CR from CRLF endings.</summary>
    internal static IReadOnlyList<string> SplitLines(string text)
    {
        var raw = text.Split('\n');
        var lines = new List<string>(raw.Length);

        for (var i = 0; i < raw.Length; i++)
        {
            var ln = raw[i];
            if (i == raw.Length - 1 && ln.Length == 0) break;

            lines.Add(ln.Length > 0 && ln[^1] == '\r' ? ln[..^1] : ln);
        }

        return lines;
    }

    /// <summary>True when the marker is present AND parses to an int. A mid-write / partial read returns false so the caller keeps polling.</summary>
    internal static bool TryReadExitCode(string exitPath, out int code)
    {
        code = 0;

        try { return File.Exists(exitPath) && int.TryParse(File.ReadAllText(exitPath).Trim(), out code); }
        catch { return false; }
    }

    /// <summary>
    /// True ONLY when this worker can see that the run's supervisor is gone: the pid is answerable here
    /// (<see cref="PidAnswerableHere"/>) AND resolving it says not-alive. A handle another host minted answers FALSE —
    /// "not provably gone" — so no caller can mistake a pid it is unable to resolve for a death. The reverse reading
    /// (treating it as alive) is the safe one at every site that consumes this: the observer keeps tailing, and a log
    /// source stays unsealed.
    /// </summary>
    private static bool IsSupervisorGone(SandboxHandle handle) => PidAnswerableHere(handle) && !IsProcessAlive(handle.ProcessId, handle.ProcessStartTimeUtc);

    /// <summary>
    /// True when the supervisor pid is still our live run. When a start time was recorded (<paramref
    /// name="expectedStartUtc"/>), it also guards against PID reuse: a live process whose start time no longer
    /// matches is a recycled pid — a DIFFERENT process the OS handed our old number — so it's NOT alive for us.
    /// An unreadable start time skips the guard rather than risk a false "gone" that would abandon a live run.
    /// Only ever asked about a pid this worker minted — see <see cref="PidAnswerableHere"/>.
    /// </summary>
    private static bool IsProcessAlive(int pid, DateTimeOffset? expectedStartUtc)
    {
        // An observation that cannot be made is NOT a death: every caller of this face reads false as "provably gone"
        // and acts on it (stop tailing, seal the log, report vanished), so an unreadable /proc must answer "alive".
        try { return IsProcessRunning(pid, expectedStartUtc); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { return true; }
    }

    /// <summary>
    /// The throwing core of <see cref="IsProcessAlive"/>, so a caller that can represent "unknowable" (a terminate
    /// deciding between <see cref="SandboxTerminateOutcome.TimedOutWaitingReap"/> and
    /// <see cref="SandboxTerminateOutcome.SkippedIndeterminate"/>) is not handed the conservative guess the
    /// observer-side callers need. Liveness comes from <see cref="NativeProcess.IsRunning"/> — the SAME reading the
    /// native path uses — so a killed-but-unreaped tree is gone here too, rather than the zombie-as-running answer
    /// <see cref="Process.HasExited"/> gives for a process this worker did not start.
    /// </summary>
    private static bool IsProcessRunning(int pid, DateTimeOffset? expectedStartUtc)
    {
        if (!NativeProcess.IsRunning(pid)) return false;

        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;

            return !StartTimeMismatch(p, expectedStartUtc);
        }
        catch (ArgumentException) { return false; }        // no process with that id
        catch (InvalidOperationException) { return false; } // exited between the lookup and the access
    }

    /// <summary>True when a recorded start time disagrees (beyond tolerance) with the live process now holding the pid — i.e. the pid was recycled. False when no start time was recorded or it can't be read (guard skipped).</summary>
    private static bool StartTimeMismatch(Process p, DateTimeOffset? expectedStartUtc)
    {
        if (expectedStartUtc is not { } expected) return false;

        DateTimeOffset actual;
        try { actual = p.StartTime.ToUniversalTime(); }
        catch { return false; }

        return Math.Abs((actual - expected).TotalSeconds) > StartTimeToleranceSeconds;
    }

    /// <summary>Terminate the supervisor's process tree, then boundedly wait for the producer to close its spool handles. A recycled pid is never touched — nor a pid from another host, where that number is either nothing or an unrelated local process this worker would kill instead (the start-time guard cannot catch that: it is skipped whenever the handle recorded no start time).</summary>
    private static async Task<bool> KillByIdAndWaitAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        if (!PidAnswerableHere(handle)) return false;

        try
        {
            using var process = Process.GetProcessById(handle.ProcessId);
            if (process.HasExited || StartTimeMismatch(process, handle.ProcessStartTimeUtc)) return File.Exists(Path.Combine(handle.SpoolDirectory, LogSealMarkerFile));
            process.Kill(entireProcessTree: true);
            if (!await WaitForExitBoundedAsync(process, cancellationToken).ConfigureAwait(false)) return false;
            if (!await WaitForSpoolsQuiescentAsync(handle, cancellationToken).ConfigureAwait(false)) return false;
            return await TryWriteLogSealAsync(handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; /* best-effort: already exited / reaped between the check and the kill */ }
    }

    /// <summary>Boundedly wait for the run's producer to exit, so a completion can certify the spool is quiescent. FALSE for a handle another host minted: its exit is not something this worker can witness, so the caller withholds the seal rather than certifying on a guess.</summary>
    private static async Task<bool> WaitForProducerExitAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        if (!PidAnswerableHere(handle)) return false;

        try
        {
            using var process = Process.GetProcessById(handle.ProcessId);
            if (process.HasExited || StartTimeMismatch(process, handle.ProcessStartTimeUtc)) return true;
            return await WaitForExitBoundedAsync(process, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return true; }
    }

    private static async Task<bool> WaitForExitBoundedAsync(Process process, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(ProducerExitWait);
        try
        {
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return process.HasExited;
        }
    }

    private static async Task<bool> WaitForSpoolsQuiescentAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        var stdout = Path.Combine(handle.SpoolDirectory, StdoutFile);
        var stderr = Path.Combine(handle.SpoolDirectory, StderrFile);
        if (!TryFileLength(stdout, out var stdoutLength) || !TryFileLength(stderr, out var stderrLength)) return false;

        for (var observation = 0; observation < SourceQuiescenceChecks; observation++)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            if (!TryFileLength(stdout, out var observedStdout) || !TryFileLength(stderr, out var observedStderr)) return false;
            if (observedStdout != stdoutLength || observedStderr != stderrLength) return false;
            stdoutLength = observedStdout;
            stderrLength = observedStderr;
        }
        return true;
    }

    private static async Task<bool> TryWriteLogSealAsync(SandboxHandle handle, CancellationToken cancellationToken)
    {
        var seal = Path.Combine(handle.SpoolDirectory, LogSealMarkerFile);
        var temporary = seal + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, "v1", cancellationToken).ConfigureAwait(false);
            File.Move(temporary, seal, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            try { File.Delete(temporary); }
            catch { /* Best effort: an orphaned temporary file has no seal authority. */ }
            return false;
        }
    }

    private static bool SuccessfulLogCopiers(SandboxHandle handle)
    {
        try { return string.Equals(File.ReadAllText(Path.Combine(handle.SpoolDirectory, LogCopyStatusFile)).Trim(), "0:0", StringComparison.Ordinal); }
        catch { return false; }
    }

    /// <summary>
    /// The excerpt of a run's diagnostics that rides back on <see cref="SandboxResult.Stderr"/>: the whole source while
    /// it fits within <see cref="MaximumBufferedDiagnosticBytes"/>, and its END once it does not.
    ///
    /// <para>This used to read the file entire, on every terminal path — retention that grew with the run, the same
    /// unbounded shape the transcript accumulator and the event buffer each had removed. What is bounded is the
    /// in-memory excerpt a caller gets back with the result; the source itself is untouched and stays readable through
    /// <see cref="DrainDiagnosticsAsync"/> for as long as the run's spool lives — one budget at a time, and a line
    /// longer than a read pass as a frame plus its continuation rather than as one.</para>
    ///
    /// <para>Below the cap the decode is the one <c>File.ReadAllTextAsync</c> performs — UTF-8 with byte-order-mark
    /// detection — over the same bytes, so the excerpt is character-for-character what every caller got before. Both
    /// branches read through ONE stream, so the size test and the read cannot disagree about a source that changed
    /// between them. Only the over-cap branch is new, and where it begins is decided in BYTES before anything is
    /// decoded (<see cref="TailStart"/>) — the buffer starts at an arbitrary byte of the source, so choosing the cut
    /// after the decode would have meant choosing it inside a string whose first character was already replacement
    /// noise.</para>
    /// </summary>
    private static async Task<string> ReadDiagnosticTailAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (stream.Length <= MaximumBufferedDiagnosticBytes) return await ReadWholeAsync(stream).ConfigureAwait(false);

            var (bytes, read) = await ReadTailAsync(stream).ConfigureAwait(false);
            var start = TailStart(bytes, read);

            return Encoding.UTF8.GetString(bytes, start, read - start);
        }
        catch { return ""; }
    }

    /// <summary>
    /// Where the excerpt begins inside the tail buffer, chosen in bytes so the decode can never start mid-character.
    ///
    /// <para>After the first newline when the tail holds one: a newline is a byte boundary in UTF-8, so the excerpt
    /// opens on a whole line. When it holds NONE — one long JSON dump, a minified stack, a progress stream that never
    /// terminates a line — there is no line boundary to cut at, so the cut is at the nearest CHARACTER boundary
    /// instead: skip the continuation bytes (<c>10xxxxxx</c>) the buffer may have opened in the middle of. The excerpt
    /// then begins mid-line, which is what a tail of a source with no lines is, and not with a replacement
    /// character.</para>
    /// </summary>
    internal static int TailStart(byte[] bytes, int read)
    {
        for (var i = 0; i < read; i++)
            if (bytes[i] == (byte)'\n') return i + 1;

        var start = 0;
        while (start < read && (bytes[start] & 0xC0) == 0x80) start++;

        return start;
    }

    /// <summary>The source decoded exactly as <c>File.ReadAllTextAsync</c> decodes it, so a diagnostics excerpt within the cap is what it has always been rather than what a hand-rolled decode makes of it.</summary>
    private static async Task<string> ReadWholeAsync(FileStream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    /// <summary>The last <see cref="MaximumBufferedDiagnosticBytes"/> bytes, UNDECODED — reached only for a source longer than that, which is why the buffer is a constant and not the file's size. Bytes rather than a string because where this buffer may be cut is a question about UTF-8 sequences, which a decoded string has already answered wrongly.</summary>
    private static async Task<(byte[] Bytes, int Read)> ReadTailAsync(FileStream stream)
    {
        var bytes = new byte[MaximumBufferedDiagnosticBytes];

        stream.Seek(stream.Length - bytes.Length, SeekOrigin.Begin);

        var read = 0;
        while (read < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(read)).ConfigureAwait(false);
            if (count == 0) break;
            read += count;
        }

        return (bytes, read);
    }

    /// <summary>Current byte length of a spool file, 0 when it is absent or unreadable — the watchdog's byte-progress probe.</summary>
    private static long SafeFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }
}
