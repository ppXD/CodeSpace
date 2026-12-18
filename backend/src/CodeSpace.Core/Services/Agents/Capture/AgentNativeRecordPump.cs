using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.Persistence;
using CodeSpace.Core.Services.Agents.Reduction;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Contracts;
using Microsoft.Extensions.Logging;

namespace CodeSpace.Core.Services.Agents.Capture;

/// <summary>
/// The executor's line pump for the native-record plane: the redacted frame becomes a native record BEFORE the harness
/// is asked to interpret it, and whatever the harness's parser then yields becomes a semantic event projected FROM that
/// record. A line the parser drops still has its record — that is the whole point, and it is what makes the durable
/// stream stop being lossy where the normalized log alone is.
///
/// <para><b>Ordering.</b> The frame is captured first, the parse is attempted second, and the record carries the
/// outcome of that attempt. What the ordering buys is not "the bytes hit the disk before the parser ran" — records and
/// their projections are written together in one batched transaction — but the two things that actually matter: a frame
/// cannot be dropped by the parser's opinion of it, and a projection can never be durable while the frame it cites is
/// not.</para>
///
/// <para><b>Two kinds of reading, two fidelities.</b> What the parser yields is a NORMALIZATION and is projected
/// <see cref="SemanticProjectionQuality.Derived"/>. Beside it, the grounded projectors ask the harness whether the
/// captured bytes ARE one of its own structured records — its session record
/// (<see cref="GroundedFrameProjector"/>) or the record of one model call it made
/// (<see cref="GroundedModelCallProjector"/>) — and a frame that is one also yields an EXACTLY GROUNDED projection, the
/// only kind the reduction takes a named fact from and the only kind a model-call row is written from. None of them
/// replaces another, and every grounded reader is asked independently of the parser, so a fact the bytes stated is not
/// the parser's to lose.</para>
///
/// <para><b>One opening, one channel.</b> A pump reads a single stream. The harness's stdout goes through
/// <see cref="CaptureAsync"/>, which parses; its stderr goes through <see cref="CaptureDiagnosticAsync"/>, which
/// records the frame and asks no parser anything, because a parser written for one channel's protocol would read the
/// other's diagnostics as events nobody emitted. Stderr is therefore a second opening of the same process on its own
/// stream, never a second meaning for this one.</para>
///
/// <para><b>Retention is O(1) in the event count.</b> Every buffer is capped and flushed, exactly as
/// <c>BufferedEventWriter</c> is, because a long run must not be able to exhaust the heap here — the two accumulators
/// #1479 and #1489 removed are not to be replaced by a third. Per line the pump holds one record, its events and at
/// most one model call, and nothing that survives a flush.</para>
///
/// <para><b>The reduction rides the write, not beside it.</b> A batch is folded into
/// <see cref="HarnessReductionSink"/> immediately BEFORE it is persisted, and the checkpoint that fold produces is
/// written in the batch's OWN transaction. So the durable position can neither lead the frames it claims nor lag
/// them, and a replaced worker resumes from exactly the prefix that is actually recorded — which is what a re-attach
/// has until now had no way to recover.</para>
///
/// <para><b>The seam can tear in either direction.</b> Records may lead the persisted application head when a frame
/// batch lands before its checkpoint; the pump drops those exact re-deliveries. The application head may lead records
/// when a best-effort capture write fails; a resumed reader then starts at the recorded head and backfills this plane,
/// while the executor gates normalized output at the original application head. Exact reader-authored ranges make
/// both comparisons stable across CRLF, UTF-8 cuts and unterminated tails.</para>
///
/// <para><b>It cannot change what the run resolves to.</b> A plane that will not open, a reduction that will not
/// resume, and a write that will not land each disable their half for the round with a warning; the harness's own
/// output path is untouched, nothing reads the record and event tables yet, and the model-call rows a grounded read
/// does produce are telemetry that no authority consults. Nor does capture SWALLOW anything: a
/// parser that throws has its frame recorded with the reason and the throw then propagates exactly as it did before
/// this plane existed. Containing it here would have made the run's outcome depend on whether a shadow plane happened
/// to be deployed, which is the one thing a dual write may not do.</para>
/// </summary>
internal sealed class AgentNativeRecordPump
{
    /// <summary>Buffer cap, matching <c>BufferedEventWriter</c>: the per-poll checkpoint is the normal flush trigger and this bounds memory between two of them.</summary>
    internal const int MaxBuffered = 256;

    /// <summary>Namespace every event type this projector emits is minted under. A URI rather than a bare word so a harness-specific or operator-defined event can never collide with a first-party one.</summary>
    internal const string EventTypeNamespace = "https://codespace.dev/agent/v1/";

    /// <summary>The type recorded for a frame that is not a JSON object naming its own kind. Total by construction, so classifying a frame can never be the thing that throws.</summary>
    internal const string UnstructuredNativeType = "text-line";

    /// <summary>Reason code stamped on a record whose parse threw. Queryable through <c>ix_workflow_run_native_record_unprojected</c>, which is how "which frames can we no longer interpret" stops being unanswerable.</summary>
    internal const string NormalizationThrewErrorCode = "normalization.parser-threw";

    /// <summary>
    /// The FLOOR of a record-contract generation, and the generation an adapter that declares none is keyed under.
    /// One rather than zero because <c>ck_workflow_run_harness_execution_identity</c> checks the key against
    /// <c>/v[1-9][0-9]*</c> (migration 0137): <c>v0</c> is not a representable key, so a declaration below this is
    /// clamped up here rather than allowed to make an adapter's capture unopenable.
    /// </summary>
    internal const int FirstContractGeneration = 1;

    private readonly INativeRecordPlane? _plane;
    private readonly SecretRedactor _redactor;
    private readonly HarnessReductionSink _reduction;
    private readonly ILogger _logger;
    private readonly List<NativeRecordCapture> _records = new();
    private readonly List<AgentSemanticEventV1> _events = new();
    private readonly List<HarnessModelCallProjectionV1> _modelCalls = new();
    private bool _backfillsDeclaredFrames;

    private NativeRecordCaptureHandle? _handle;
    private long _ordinal;
    private long _sourceOffset;
    private readonly long _openingSourceHead;
    private readonly long _recordedHead;

    private AgentNativeRecordPump(INativeRecordPlane? plane, NativeRecordCaptureOpening? opening, long fallbackSourceHead, SecretRedactor redactor, HarnessReductionSink reduction, ILogger logger)
    {
        _plane = plane;
        _handle = opening?.Handle;
        _openingSourceHead = opening?.SourceHead ?? fallbackSourceHead;
        _sourceOffset = _openingSourceHead;
        _recordedHead = opening?.RecordedHead ?? fallbackSourceHead;
        _redactor = redactor;
        _reduction = reduction;
        _logger = logger;
    }

    /// <summary>Whether frames are actually being captured. False ⇒ the pump still parses exactly as before and records nothing.</summary>
    internal bool IsCapturing => _plane is not null && _handle is not null;

    /// <summary>
    /// The opening's durable process identity, or null when the plane did not open. This is the one seam through which
    /// a launch learns WHICH durable attempt it belongs to — the row already exists when the process is started, so
    /// the identity a recovery would adopt the execution by is knowable before there is anything to adopt.
    /// </summary>
    internal NativeRecordCaptureHandle? Opening => _handle;

    /// <summary>Whether the captured frames are also being folded into a resumable reduction. False ⇒ frames are still captured and no checkpoint is written.</summary>
    internal bool IsReducing => _reduction.IsReducing;

    /// <summary>
    /// Earliest source position a resumed observer must replay. Normally this is the persisted spool head; when a
    /// best-effort frame flush failed before that head advanced, it rewinds only to the plane's recorded head so the
    /// missing native span can be recovered. The executor keeps normalized output/transcript consumption gated at the
    /// original source head, so backfill never duplicates application-visible output.
    /// </summary>
    internal long ReplayStartOffset => Math.Min(_openingSourceHead, _recordedHead);

    /// <summary>
    /// The execution-identity key for a harness, as <c>&lt;kind&gt;/v&lt;major&gt;</c>: the adapter's stable tag plus
    /// the generation of the durable record contract IT declares through
    /// <see cref="IAgentHarnessContractGeneration"/>, clamped up to <see cref="FirstContractGeneration"/> — so a row
    /// read a year later is interpretable against the adapter that wrote it. An adapter that declares no generation
    /// (a test double, a third-party adapter) is the first one rather than unrepresentable.
    ///
    /// <para>The adapter's pinned native version (<see cref="IAgentHarness.Version"/>) is deliberately NOT read here.
    /// It is a different quantity: it moves on every CLI bump, so deriving the major from it re-keyed an adapter whose
    /// translation had not changed, and its leading digits are not a generation at all — the pinned codex 0.142.x
    /// yields 0, which <c>ck_workflow_run_harness_execution_identity</c> refuses, so it silently took the same
    /// <c>codex-cli/v1</c> a future codex 1.x would have taken.</para>
    /// </summary>
    internal static string HarnessTypeKeyOf(IAgentHarness harness)
    {
        var declared = harness is IAgentHarnessContractGeneration adapter ? adapter.ContractGeneration : FirstContractGeneration;

        return $"{harness.Kind.Trim().ToLowerInvariant()}/v{Math.Max(declared, FirstContractGeneration)}";
    }

    /// <summary>
    /// The adapter's closed model-call observation declaration, snapshotted onto the execution at launch. An absent
    /// declaration or an undefined enum value fails closed to LegacyUnknown; neither is evidence of Unavailable.
    /// Returning the wire string deliberately keeps EF and the read model open to a future value an older UI must
    /// reject, rather than enum-materializing it into an invented known mode.
    /// </summary>
    internal static string ModelCallObservationCoverageOf(IAgentHarness harness)
    {
        if (harness is not IAgentHarnessModelCallObservation declaration || !Enum.IsDefined(declaration.ModelCallObservationCoverage))
            return nameof(HarnessModelCallObservationCoverage.LegacyUnknown);

        return declaration.ModelCallObservationCoverage.ToString();
    }

    /// <summary>
    /// Opens a capture stream — a new process's, or the RESUMED stream of one already recorded when
    /// <see cref="NativeRecordCaptureRequest.Resume"/> is set — and resumes the execution's reduction behind it.
    /// Degrades to a parse-only pump when the plane is absent, cannot open, or has no live process to resume: the same
    /// shape the shadow log capture already uses, for the same reason, that a run must never depend on it. The
    /// redactor is the run's own, and the only thing that keeps a parser's exception message out of storage.
    /// </summary>
    internal static async Task<AgentNativeRecordPump> OpenAsync(INativeRecordPlane? plane, NativeRecordCaptureRequest request, SecretRedactor redactor, ILogger logger, CancellationToken cancellationToken)
    {
        if (plane is null) return Closed(request.ResumeSourceOffset, redactor, logger);

        try
        {
            var opening = await OpenedAsync(plane, request, cancellationToken).ConfigureAwait(false);

            if (opening is null) return Closed(request.ResumeSourceOffset, redactor, logger);

            var reduction = await HarnessReductionSink.OpenAsync(plane, opening.Handle, logger, cancellationToken).ConfigureAwait(false);

            return new AgentNativeRecordPump(plane, opening, request.ResumeSourceOffset, redactor, reduction, logger);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Native record capture could not open for agent run {RunId}; the run streams unchanged with no native records", request.AgentRunId);

            return Closed(request.ResumeSourceOffset, redactor, logger);
        }
    }

    /// <summary>
    /// A LAUNCH appends the next process of the execution and starts its stream's cursor at zero with nothing recorded
    /// behind it; a RESUME re-enters the process already recorded, starts at the position the observation resumes
    /// reading at, and learns how far that process's records already reach. A plane that cannot resume — it does not
    /// implement the sibling capability, or the run has no live recorded process — yields no opening, and the
    /// re-attach then streams with no native records rather than inventing a second process row for the one it is
    /// observing.
    /// </summary>
    private static async Task<NativeRecordCaptureOpening?> OpenedAsync(INativeRecordPlane plane, NativeRecordCaptureRequest request, CancellationToken cancellationToken)
    {
        if (request.Resume)
        {
            return plane is INativeRecordExecutionPlane executions
                ? await executions.ReopenAsync(request, cancellationToken).ConfigureAwait(false)
                : null;
        }

        var handle = await plane.OpenAsync(request, cancellationToken).ConfigureAwait(false);

        return handle is null ? null : new NativeRecordCaptureOpening { Handle = handle, SourceHead = 0 };
    }

    /// <summary>A pump that parses exactly as before and records nothing.</summary>
    private static AgentNativeRecordPump Closed(long sourceHead, SecretRedactor redactor, ILogger logger) => new(null, null, sourceHead, redactor, HarnessReductionSink.Disabled(logger), logger);

    /// <summary>
    /// Capture one frame and then ask the harness what it is. The record is built from the REDACTED line, so no secret
    /// reaches storage, while its source geometry describes the RAW frame — which is what makes "how much did redaction
    /// change" a computable fact rather than a lost one. A parser that throws has its frame recorded with the reason
    /// and the throw then PROPAGATES: a frame we can no longer interpret is not a frame we lost, and recording that is
    /// the whole gain here — swallowing the throw on top of it would silently turn a run that used to fail into one
    /// that succeeds, and would do it differently depending on whether the plane is deployed.
    /// </summary>
    internal async Task<NativeFrame> CaptureAsync(string rawLine, string redactedLine, IAgentHarness harness, CancellationToken cancellationToken)
        => await CaptureAsync(rawLine, redactedLine, harness, null, backfill: false, propagateParserFailure: true, parseLine: null, cancellationToken).ConfigureAwait(false);

    /// <summary>Capture durable stdout using the source reader's exact range; no source position is reconstructed from decoded text.</summary>
    internal async Task<NativeFrame> CaptureAsync(SandboxOutputFrame output, string redactedLine, IAgentHarness harness, CancellationToken cancellationToken, string? parseLine = null)
        => await CaptureAsync(output.Text, redactedLine, harness, output, backfill: false, propagateParserFailure: true, parseLine, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Recover a durable frame below the persisted application-output head. Parsing is repeated only to restore the
    /// native plane's projections; its result is never emitted to the normalized log/folder/transcript, and a
    /// non-deterministic parser failure is contained because replay work must not change the already-consumed run.
    /// </summary>
    internal async Task<NativeFrame> CaptureBackfillAsync(SandboxOutputFrame output, string redactedLine, IAgentHarness harness, CancellationToken cancellationToken, string? parseLine = null)
    {
        var frame = await CaptureAsync(output.Text, redactedLine, harness, output, backfill: true, propagateParserFailure: false, parseLine, cancellationToken).ConfigureAwait(false);
        return frame;
    }

    private async Task<NativeFrame> CaptureAsync(string rawLine, string redactedLine, IAgentHarness harness, SandboxOutputFrame? output, bool backfill, bool propagateParserFailure, string? parseLine, CancellationToken cancellationToken)
    {
        await FlushForModeAsync(backfill, cancellationToken).ConfigureAwait(false);
        await FlushIfFullAsync(cancellationToken).ConfigureAwait(false);

        _backfillsDeclaredFrames = backfill;

        var frame = IsCapturing ? BuildFrame(rawLine, redactedLine, output?.IsComplete ?? true, output?.SourceStartOffsetBytes, output?.SourceEndOffsetBytes) : null;

        if (frame is not null) Ground(frame, harness);

        try
        {
            var parsed = harness.ParseEvents(parseLine ?? rawLine);

            if (frame is not null) _records.Add(Captured(frame, parsed.Count > 0, null));

            return new NativeFrame(frame?.RecordId, parsed);
        }
        catch (Exception exception)
        {
            await RecordUnreadableAsync(frame, harness, exception, cancellationToken).ConfigureAwait(false);

            if (propagateParserFailure) throw;

            return new NativeFrame(frame?.RecordId, Array.Empty<AgentEvent>());
        }
    }

    /// <summary>
    /// Capture one DIAGNOSTIC line — a frame of the harness's own stderr — as a record, and ask no parser anything
    /// about it.
    ///
    /// <para><b>Why no parser.</b> A harness parser is written against that harness's stdout protocol. Feeding a
    /// diagnostic line to it would not merely waste a call: a warning that happens to look like a protocol frame would
    /// be normalized into a semantic event, and the projection would then carry as an event something the harness never
    /// said. So the record states <see cref="NativeRecordNormalization.NotParsed"/> — no parse ran, which is a
    /// different fact from a parse that found nothing.</para>
    ///
    /// <para><b>Why the reader's cut is carried, not smoothed over.</b> A diagnostic longer than the reader's own pass
    /// arrives cut — the alternative is a reader that stops at it for good. Recording the two halves as two final
    /// frames would put in the durable stream two diagnostics the harness never wrote, so
    /// <paramref name="isComplete"/> false is recorded as <see cref="NativeRecordV1.IsFinal"/> false: the reader that
    /// stops there is told it holds half a frame. It is also what keeps the cursor true — a cut line carried no
    /// terminator byte, so none is counted for it and its continuation opens at exactly the byte the reader resumes
    /// from.</para>
    ///
    /// <para>Everything else is the stdout path exactly: the payload is the REDACTED line, the geometry describes the
    /// raw one, the cursor advances per line and the ordinal per RECORDED line, and retention stays one buffered record
    /// per line with nothing surviving a flush. A frame below this opening's recorded head is one an earlier drain of
    /// the same process already recorded and is dropped rather than counted twice.</para>
    /// </summary>
    internal async Task CaptureDiagnosticAsync(string rawLine, string redactedLine, bool isComplete, CancellationToken cancellationToken)
    {
        await FlushForModeAsync(backfill: false, cancellationToken).ConfigureAwait(false);
        await FlushIfFullAsync(cancellationToken).ConfigureAwait(false);

        _backfillsDeclaredFrames = false;

        if (!IsCapturing) return;

        if (BuildFrame(rawLine, redactedLine, isComplete) is { } frame) _records.Add(Diagnostic(frame));
    }

    /// <summary>Buffer the projection of one normalized event onto the frame it came from. Silently a no-op when the frame was never captured, so the caller's loop reads the same either way.</summary>
    internal void Project(NativeFrame frame, AgentEvent normalized)
    {
        if (_handle is not { } handle || frame.RecordId is not { } recordId) return;

        _events.Add(new AgentSemanticEventV1
        {
            ContractVersion = WorkflowRunDataContract.CurrentVersion,
            EventId = Guid.NewGuid(),
            EventType = EventTypeNamespace + Kebab(normalized.Kind.ToString()),
            EventSchemaVersion = 1,
            SourceNativeRecordIds = new[] { recordId },
            ExecutionId = handle.ExecutionId,

            // Ignorable, stated rather than assumed: nothing reads this plane yet and the normalized agent_run_event
            // log remains the authority, so a reader that cannot route one of these loses no fact it is accountable for.
            Necessity = SemanticEventNecessity.Ignorable,

            // Derived, and never Exact: ParseEvents NORMALIZES a frame (it maps a native kind onto the shared
            // vocabulary and renders a display line) rather than transcribing it, and a projection that claimed the
            // harness's own words for a normalization is exactly how a guessed fact gets audited as a stated one. The
            // projector that may honestly claim more is GroundedFrameProjector, which reads the harness's OWN
            // structured record out of the captured bytes rather than this normalization of them.
            ProjectionQuality = SemanticProjectionQuality.Derived,
        });
    }

    /// <summary>
    /// Buffer every EXACTLY GROUNDED projection of this frame — the facts the harness recognises in its OWN structured
    /// records among the captured bytes. They ride beside the derived projection of the same frame rather than replacing
    /// it: one frame can be read at more than one fidelity, and the reduction takes its named facts only from a
    /// grounded reading.
    ///
    /// <para>Asked BEFORE the parser and independently of it, so a frame whose parser then throws still contributes the
    /// facts its bytes stated — they were never the parser's to lose.</para>
    ///
    /// <para>Each grounded reader is contained SEPARATELY, so one that throws costs only its own fact: a harness that
    /// records both its session and its model calls loses one reading and keeps the other, and each warning is true of
    /// exactly what failed.</para>
    /// </summary>
    private void Ground(NativeRecordV1 record, IAgentHarness harness)
    {
        if (_handle is not { } handle) return;

        GroundSession(record, harness, handle);
        GroundModelCall(record, harness, handle);
    }

    /// <summary>
    /// Buffer the session identity the harness stated in this frame, if it stated one.
    ///
    /// <para>A reader that throws is CONTAINED here, and that asymmetry with <see cref="CaptureAsync"/>'s parser is
    /// deliberate. The parser's throw already failed the run before this plane existed, so containing it would change
    /// what a run resolves to; reading a grounded fact is work that did not exist before, so letting it throw would
    /// make a run's outcome depend on whether this plane is deployed — the one thing a dual write may not do.</para>
    /// </summary>
    private void GroundSession(NativeRecordV1 record, IAgentHarness harness, NativeRecordCaptureHandle handle)
    {
        try
        {
            if (GroundedFrameProjector.Project(harness, handle, record) is { } projection) _events.Add(projection);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Harness {Harness} could not read a grounded session fact from a native frame; the frame is recorded unchanged, no session projection is made from it, and the run is untouched", harness.Kind);
        }
    }

    /// <summary>
    /// Buffer the MODEL CALL this frame is the harness's own record of, if it is one — the row plus the exactly grounded
    /// event that cites the same frame and names the call, so the two planes join on a fact read out of one frame's
    /// bytes. Nothing for a harness that prints no per-call record, which is the honest outcome rather than a row
    /// derived from a line that merely mentions a model.
    ///
    /// <para>Contained exactly as the session reader is, and for the same reason: a cost row is a fact this plane did
    /// not have before, so failing to read one must not be able to decide a run.</para>
    /// </summary>
    private void GroundModelCall(NativeRecordV1 record, IAgentHarness harness, NativeRecordCaptureHandle handle)
    {
        try
        {
            if (GroundedModelCallProjector.Project(harness, handle, record) is not { } projection) return;

            _modelCalls.Add(projection);
            _events.Add(GroundedModelCallProjector.NamedEvent(handle, projection));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Harness {Harness} could not read a model call from a native frame; the frame is recorded unchanged, no model-call row is written for it, and the run is untouched", harness.Kind);
        }
    }

    /// <summary>Write everything buffered. A plane that will not accept a batch disables capture for the rest of the round rather than taking the run down with it. A worker tear-down is the one thing not contained here — that cancellation IS the round ending, and it belongs to the caller.</summary>
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_plane is null || _handle is not { } handle) return;
        if (_records.Count == 0 && _events.Count == 0 && _modelCalls.Count == 0) return;

        var batch = new NativeRecordBatch { Handle = handle, Records = _records.ToList(), Events = _events.ToList(), ModelCalls = _modelCalls.ToList(), BackfillsDeclaredFrames = _backfillsDeclaredFrames };

        _records.Clear();
        _events.Clear();
        _modelCalls.Clear();
        _backfillsDeclaredFrames = false;

        // Folded BEFORE the write, so a frame that becomes durable is already in the reduction, and the checkpoint it
        // produces then commits with that very batch — the window in which a durable frame is missing from the stored
        // prefix never opens.
        var checkpoint = _reduction.Reduce(batch);

        try
        {
            await PersistAsync(batch, checkpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Native record capture could not persist {RecordCount} frame(s), {EventCount} projection(s) and {ModelCallCount} model call(s) for agent run {RunId}; capture stops for this round and the run continues unchanged", batch.Records.Count, batch.Events.Count, batch.ModelCalls.Count, handle.AgentRunId);

            _handle = null;
        }
    }

    /// <summary>One write either way. A batch with a checkpoint goes through the sibling capability so the two share a transaction; a reduction that never opened, or has already stopped, leaves the plain write exactly as it was.</summary>
    private async Task PersistAsync(NativeRecordBatch batch, HarnessReductionCheckpointV1? checkpoint, CancellationToken cancellationToken)
    {
        if (checkpoint is null || _plane is not INativeRecordReductionPlane reductions)
        {
            await _plane!.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
            return;
        }

        await reductions.WriteReducedAsync(batch, checkpoint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Flush, then record how this round's physical process ended — fenced on <paramref name="expectedEpoch"/> (the caller's OWN current fence, read fresh from its owner token, not this handle's launch-time one). Best-effort on both halves — the Agent Run's own outcome is decided elsewhere and is not affected by either.</summary>
    internal async Task CloseAsync(int? exitCode, long expectedEpoch, CancellationToken cancellationToken)
    {
        await FlushAsync(cancellationToken).ConfigureAwait(false);

        if (_plane is null || _handle is not { } handle) return;

        try
        {
            await _plane.CloseAsync(handle, exitCode, expectedEpoch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Native record capture could not close the process attempt for agent run {RunId}; the attempt stays open for a later sweep and the run completes unchanged", handle.AgentRunId);
        }
    }

    private async Task FlushIfFullAsync(CancellationToken cancellationToken)
    {
        if (_records.Count < MaxBuffered && _events.Count < MaxBuffered && _modelCalls.Count < MaxBuffered) return;

        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Backfill presence and newly discovered expectation are different completeness deltas, so they may never share one batch.</summary>
    private async Task FlushForModeAsync(bool backfill, CancellationToken cancellationToken)
    {
        if (_records.Count == 0 || _backfillsDeclaredFrames == backfill) return;

        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a frame its parser could not read, then flushes BEFORE the throw unwinds the round — the buffered batch
    /// gets no later chance to become durable, and a frame nobody can interpret that nobody can see either is exactly
    /// the hole this plane exists to end. The reason is REDACTED first: it is the one string here not derived from the
    /// already-redacted bytes, and a parser that echoes the line it choked on would otherwise put a secret in a column.
    /// The flush's own failure is swallowed so what the run sees is the PARSER's exception, byte-for-byte as before.
    /// <para>No frame ⇒ nothing to record: capture is off, or this line is one an earlier opening of the same process
    /// already recorded — together with what its parser made of it, which was this same failure.</para>
    /// </summary>
    private async Task RecordUnreadableAsync(NativeRecordV1? frame, IAgentHarness harness, Exception exception, CancellationToken cancellationToken)
    {
        if (frame is null) return;

        _logger.LogWarning(exception, "Harness {Harness} could not normalize a native frame; the frame is recorded normalization-failed and the parser's exception propagates unchanged", harness.Kind);

        _records.Add(Captured(frame, false, _redactor.Redact(exception.Message)));

        try
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception flushFailure)
        {
            _logger.LogWarning(flushFailure, "Native record capture could not flush the frame its parser threw on; the parser's own failure is what the run sees");
        }
    }

    /// <summary>
    /// The frame as the contract states it, or NULL for a line an earlier opening of this same process already
    /// recorded. Total: <see cref="NativeRecordV1.ByteOffset"/> and <see cref="NativeRecordV1.ByteLength"/> describe
    /// the RAW line while <see cref="NativeRecordV1.Digest"/> and <see cref="NativeRecordV1.SizeBytes"/> describe the
    /// captured (redacted) bytes, and <see cref="NativeRecordV1.Redaction"/> says which of the two the payload is — so
    /// a masked frame can never be read back as verbatim.
    ///
    /// <para>The cursor advances for EVERY line and the ordinal only for a recorded one: the cursor describes the
    /// source, which the skipped line occupies whether or not this opening records it, while the ordinal counts this
    /// stream's own frames and 0139 requires it contiguous.</para>
    ///
    /// <para>A durable stdout caller supplies the reader-authored half-open source range. It therefore preserves LF,
    /// CRLF, unterminated tails, UTF-8 boundary cuts and multi-poll continuations without reconstructing geometry from
    /// decoded text. The nullable fallback remains only for legacy/non-durable and diagnostic callers; records produced
    /// through that path deliberately leave <see cref="NativeRecordV1.ByteEndOffset"/> null.</para>
    /// </summary>
    private NativeRecordV1? BuildFrame(string rawLine, string redactedLine, bool isFinal, long? sourceStart = null, long? sourceEnd = null)
    {
        var handle = _handle!;

        // `inline_payload` is TEXT and this is a VERBATIM harness stdout line, so it is the likeliest column in the
        // system to meet a NUL — and Postgres holds none. Strip it for the STORED copy only: `redaction` is decided
        // against the untouched line (removing a NUL is not masking a secret), the native type is classified against
        // the untouched line, and the SOURCE geometry below counts rawLine's real bytes, because byte_offset /
        // byte_length describe the reader's range in the stream and must keep addressing it. Digest and size_bytes
        // are computed from the SAME bytes that get stored, so the payload stays self-describing.
        var redaction = string.Equals(rawLine, redactedLine, StringComparison.Ordinal) ? NativeRecordRedaction.None : NativeRecordRedaction.Masked;
        var payload = PersistedText.Sanitize(redactedLine)!;
        var captured = Encoding.UTF8.GetBytes(payload);
        var sourceLength = Encoding.UTF8.GetByteCount(rawLine);
        var offset = sourceStart ?? _sourceOffset;
        var end = sourceEnd ?? offset + sourceLength + (isFinal ? 1 : 0);

        _sourceOffset = end;

        if (offset < _recordedHead) return null;

        return new NativeRecordV1
        {
            ContractVersion = WorkflowRunDataContract.CurrentVersion,
            RecordId = Guid.NewGuid(),
            StreamId = handle.StreamId,
            Ordinal = _ordinal++,
            Channel = handle.Channel,
            NativeType = NativeTypeOf(redactedLine),
            IngestedAt = DateTimeOffset.UtcNow,
            ByteOffset = offset,
            ByteLength = sourceLength,
            ByteEndOffset = sourceEnd,
            InlinePayload = payload,
            DigestAlgorithm = WorkflowRunDataContract.Sha256Algorithm,
            Digest = Convert.ToHexString(SHA256.HashData(captured)).ToLowerInvariant(),
            SizeBytes = captured.Length,
            Encoding = NativeRecordPayloadEncoding.Utf8,
            Redaction = redaction,
            IsFinal = isFinal,
        };
    }

    private static NativeRecordCapture Captured(NativeRecordV1 frame, bool projected, string? failure) => new()
    {
        Frame = frame,
        Normalization = failure is not null ? NativeRecordNormalization.Failed
            : projected ? NativeRecordNormalization.Projected
            : NativeRecordNormalization.Unrecognized,
        NormalizationErrorCode = failure is null ? null : NormalizationThrewErrorCode,
        NormalizationErrorMessage = failure is null ? null : Clamp(failure, 2048),
    };

    private static NativeRecordCapture Diagnostic(NativeRecordV1 frame) => new()
    {
        Frame = frame,
        Normalization = NativeRecordNormalization.NotParsed,
    };

    /// <summary>
    /// The frame's own type name, read out of the captured bytes by a total rule with a fixed fallback — a LABEL, so
    /// that "which native frame classes are we failing to interpret" is answerable without re-reading every payload.
    /// It is derived, never stated by the harness, and nothing exact rests on it; the harness declaring its own frame
    /// types is the descriptor plane's business, not this one's.
    /// </summary>
    private static string NativeTypeOf(string payload)
    {
        if (payload.Length == 0 || payload[0] != '{') return UnstructuredNativeType;

        try
        {
            using var document = JsonDocument.Parse(payload);

            if (document.RootElement.ValueKind != JsonValueKind.Object) return UnstructuredNativeType;

            return Named(document.RootElement, "type") ?? Named(document.RootElement, "method") ?? UnstructuredNativeType;
        }
        catch (JsonException)
        {
            return UnstructuredNativeType;
        }
    }

    private static string? Named(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? Clamp(value.GetString()!, 255)
            : null;

    private static string Clamp(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];

    /// <summary>Renders a vocabulary member as the kebab segment of its event URI, so <c>AssistantMessage</c> is <c>assistant-message</c> on the wire regardless of how C# spells it.</summary>
    private static string Kebab(string name)
    {
        var builder = new StringBuilder(name.Length + 8);

        foreach (var character in name)
        {
            if (char.IsUpper(character) && builder.Length > 0) builder.Append('-');

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }
}

/// <summary>One captured frame and what the harness made of it: the record id every projection of this frame cites (null when capture is off), and the events the parser yielded.</summary>
internal sealed record NativeFrame(Guid? RecordId, IReadOnlyList<AgentEvent> Events);
