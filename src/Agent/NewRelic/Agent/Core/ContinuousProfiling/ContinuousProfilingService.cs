// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NewRelic.Agent.Core.AgentHealth;
using NewRelic.Agent.Core.DataTransport.ContinuousProfiling;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.ThreadProfiling;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Utilities;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.ContinuousProfiling;

/// <summary>
/// Owns the continuous-profiling session lifecycle: starts/stops/retunes the native sampler and
/// drain schedule based on configuration. Drains are gated on <see cref="OnAgentConnected"/> (the
/// profiles endpoint is only known post-preconnect). Repeated send failures pause native sampling
/// and retry via a single-attempt backoff probe (see <see cref="OnSendResult"/>); a reconnect
/// resumes immediately instead of waiting out the remaining delay (see <see cref="ResumeAfterReconnect"/>).
/// </summary>
public class ContinuousProfilingService : ConfigurationBasedService, IContinuousProfilingSessionControl, IContinuousProfilingCommandTarget
{
    // Must be >= native's MaxBufferBytes (Profiler/ContinuousProfiler/ContinuousProfiler.h) -- native
    // already caps a batch at that ceiling (truncate + count on its own side), but ReadThreadSamples
    // copies min(available, len) and frees the native slot regardless of fit, so a smaller managed
    // buffer here would silently lose the tail of any batch between the two sizes (BatchStats is
    // written last, so it's the first casualty). If you change either constant, check the other file.
    private const int DrainBufferSize = 4 * 1024 * 1024;

    // Retry interval for a start deferred by an in-flight thread-profiling session; modest since
    // those sessions are short and time-boxed.
    private static readonly TimeSpan DeferredStartRetryInterval = TimeSpan.FromSeconds(15);

    private const string SupportabilityDrainMetric = "Supportability/DotNET/ContinuousProfiling/Drain";
    private const string SupportabilitySamplesMetric = "Supportability/DotNET/ContinuousProfiling/Samples";
    private const string SupportabilityErrorMetric = "Supportability/DotNET/ContinuousProfiling/Error";
    private const string SupportabilityDrainBufferBoundaryMetric = "Supportability/DotNET/ContinuousProfiling/DrainBufferBoundary";

    // Native-side data-loss counters carried in v5 BatchStats. TruncatedThreads = threads captured but
    // dropped when the native encode buffer filled mid-batch; DroppedTicks = whole ticks discarded under
    // back-pressure. Surfaced here so both native drop paths are visible the same way the OTLP-egress
    // OversizedPayloadDropped counter already is (see OtlpProfilesHttpDispatcher).
    private const string SupportabilityTruncatedThreadsMetric = "Supportability/DotNET/ContinuousProfiling/TruncatedThreads";
    private const string SupportabilityDroppedTicksMetric = "Supportability/DotNET/ContinuousProfiling/DroppedTicks";

    // v8 BatchStats: threads the native sweep skipped because they were idle (no CPU since their last visit).
    // Diagnostic volume only; surfaced so idle-heavy processes are visible next to the loss counters above.
    private const string SupportabilityIdleSkippedThreadsMetric = "Supportability/DotNET/ContinuousProfiling/IdleSkippedThreads";

    // Send-failure backoff schedule, matching ConnectionManager's reconnect backoff values. Unlike that
    // sequence, this one resets fully to index 0 on a single successful send -- a dropped profile can't
    // be recovered later like a held-over harvest cycle can.
    private static readonly TimeSpan[] SendBackoffSequence = new[]
    {
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)
    };

    // Consecutive failures tolerated before pausing sampling, but only the first time a streak starts
    // (_backoffIndex == 0); an already-escalated streak re-trips on a single failure.
    private const int SendFailureGraceCount = 2;

    // 1970-01-01T00:00:00Z in DateTime ticks; netstandard2.0 has no DateTime.UnixEpoch.
    private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly ISampleSource _sampleSource;
    private readonly INativeContinuousProfiler _native;
    private readonly IProfilesTransport _transport;
    private readonly IScheduler _scheduler;
    private readonly IAgentHealthReporter _agentHealthReporter;

    // volatile: written on the event-bus thread (OnAgentConnected), read lock-free by DrainOnce. Tracks
    // "a usable profiles endpoint is currently resolved" -- set true once one resolves, cleared back to
    // false if a later (re)connect fails to resolve one, so DrainOnce stops POSTing to a stale endpoint.
    private volatile bool _isConnected;

    // _sendBackoffActive: DrainOnce's gate check is its only lock-free read; every write is under
    // _lifecycleLock (see the locking-posture note on that field below). _consecutiveSendFailures/
    // _backoffIndex are likewise always accessed under _lifecycleLock, so no volatile is needed there.
    private volatile bool _sendBackoffActive;
    private int _consecutiveSendFailures;
    private int _backoffIndex;

    // Generation counter for the current backoff round, bumped under _lifecycleLock whenever a round
    // starts, is superseded, or abandoned. IScheduler can't cancel a scheduled probe, so a stale probe
    // checks its captured generation against this before resuming sampling.
    private int _backoffGeneration;

    // Generation counter for the current local (config/delay-driven) session, bumped under
    // _lifecycleLock every time StartLocked actually starts native sampling. IScheduler can't cancel a
    // scheduled callback, so the ExecuteOnce duration timer armed in ArmDurationTimerIfNeededLocked
    // captures the generation at arm time and StopFromDurationElapsed compares it against the current
    // value before stopping anything -- otherwise a duration timer from an earlier session could stop a
    // later, unrelated session that happens to be active when the stale timer fires. Same pattern as
    // _backoffGeneration/EndBackoffProbeIfCurrent.
    private int _sessionGeneration;

    // Managed->native trace-context push seam. Armed while a session is active (published as the process-wide
    // ContinuousProfilingContext.Instance so the wrapper hot path can reach it), disarmed when it stops.
    private readonly ContinuousProfilingContext _continuousProfilingContext = new ContinuousProfilingContext();

    // Per-thread previous-stack state for valuing samples with their CPU deltas (see RunStateAttributor). Only ever
    // touched under _lifecycleLock (the drain path takes it per drain; StartLocked, StopLocked and the disconnect and
    // backoff pauses reset it), so state is per session and a drain that outlives StopLocked's bounded wait can't
    // repopulate it.
    private readonly RunStateAttributor _runStateAttributor = new RunStateAttributor();

    // Detects a stale (pre-v7) home profiler whose samples never carry a CPU delta, so nothing ships; the drain path
    // warns once per session when it reports one (see UnavailableCpuDeltaTracker). Touched only under _lifecycleLock
    // (the drain path in AttributeRunState, and the same resets as _runStateAttributor).
    private readonly UnavailableCpuDeltaTracker _unavailableCpuDeltaTracker = new UnavailableCpuDeltaTracker();

    // Stable delegate reference: ExecuteEvery and StopExecuting must be handed the same instance.
    private readonly Action _drainAction;

    // Task tracking whichever drain most recently won the _drainInFlight guard below; published only
    // from inside DrainOnce after that CompareExchange succeeds. A tick that loses the guard must return
    // without touching this field, or it would overwrite the handle to the real in-flight drain with an
    // already-completed skip-task. StopLocked reads it to wait for an in-flight drain before tearing down
    // native sampling -- see _drainShutdownWaitTimeout. Interlocked.Exchange, not a plain assignment,
    // since concurrent ticks can race this write for the guard itself.
    private Task _lastDrainTask = Task.CompletedTask;

    // Bounds StopLocked's wait for an in-flight drain. Sized above OtlpProfilesHttpDispatcher's
    // TotalSendTimeoutWithRetries (45s) with margin for the read/parse/build steps and scheduling
    // jitter; a timeout here is logged and teardown proceeds anyway. Test-injectable via the
    // constructor's optional parameter so unit tests don't have to wait out the real 60s default.
    private readonly TimeSpan _drainShutdownWaitTimeout;

    // Single reused drain buffer, allocated on session start (StartLocked) and released on stop
    // (StopLocked) so a process that never enables continuous profiling pays nothing -- this is a
    // multi-MB Large Object Heap block (see DrainBufferSize) and the feature is off by default.
    // Overlapping drains would tear it, so DrainOnce is guarded by _drainInFlight below. volatile:
    // written under _lifecycleLock in StartLocked/StopLocked, read lock-free by DrainOnce on a pool
    // thread (which snapshots it into a local exactly once -- see DrainOnce).
    private volatile byte[] _drainBuffer;

    // Interlocked reentrancy guard: 0 = idle, 1 = in flight. Normally DrainOnce can't re-enter itself
    // (the Scheduler disarms its timer for the callback's duration), but a retune's StopExecuting-
    // without-wait followed immediately by a new timer (see ApplyConfigChange) can let an old,
    // still-in-flight drain overlap the new timer's first tick -- both would otherwise race the single
    // shared _drainBuffer.
    private int _drainInFlight;

    // Locking posture (deliberately minimal -- this type runs inside every instrumented process):
    //   * _lifecycleLock is the ONLY lock, guarding lifecycle transitions (StartIfEnabled/
    //     ApplyConfigChange/Dispose) and the backoff state they share with the drain path
    //     (OnSendResult). *Locked-suffixed methods run under it ("caller holds the lock").
    //   * DrainOnce's gate check is a lock-free volatile read. Drain-path code that does take
    //     _lifecycleLock does so briefly, never across a send: OnSendResult, AttributeRunState (the
    //     per-sample CPU attribution, once per drain with samples), and the connect pause/resume paths
    //     (PauseNativeForDisconnect, ResumeAfterConnect). OnSendResult and AttributeRunState both exit
    //     lock-free on _stopSignaled first. Contention is nil in steady state -- the only other
    //     contenders are config changes and teardown.
    //   * StopLocked bounds its wait for an in-flight drain via drainTask.Wait(...). Holding
    //     _lifecycleLock for the WHOLE wait would self-deadlock against that drain's own OnSendResult
    //     (which also takes the lock past its _stopSignaled fast-exit), so StopLocked temporarily drops
    //     it via Monitor.Exit/Monitor.Enter (not the `lock` statement) for exactly the wait's duration --
    //     legal because Monitor supports same-thread recursive acquire/release, so every caller's own
    //     `lock (_lifecycleLock) { StopLocked(); }` continues to work unchanged. _stopInProgress guards
    //     a second thread's Stop-triggering call landing in that reopened window: it waits for the first
    //     stop's real completion, then re-checks _isActive and performs its own stop if a start slipped
    //     in while it waited (see StopLocked).
    //   * Lock order is always _lifecycleLock -> ProfilingMutualExclusionGate.Acquire() -> Scheduler's
    //     internal semaphore, never the reverse.
    private readonly object _lifecycleLock = new object();

    // Lock-free early-exit for OnSendResult while a stop/retune tears down. Volatile: set under
    // _lifecycleLock near the top of StopLocked (before its bounded drain wait) and reset in
    // StartLocked; read lock-free by OnSendResult. Optimization only -- StopLocked's Monitor.Exit/Enter
    // drop (see the locking-posture note above) is what actually prevents the deadlock; this just saves
    // a stopping drain the cost of acquiring the lock.
    //
    // Deliberately not _isActive: _isActive only goes false once _native.Stop() has actually finished
    // (see StopLocked's finally), which ThreadProfilingService's forward guard depends on -- flipping it
    // any earlier would let a thread-profiling session start while CP's native sampler is still live.
    private volatile bool _stopSignaled;

    // Coordinates a second concurrent StopLocked call landing while another thread's StopLocked has
    // dropped _lifecycleLock during its bounded drain wait (see StopLocked). Null when no stop is in
    // progress. Plain field: every access happens while holding _lifecycleLock or immediately after
    // reacquiring it via Monitor.Enter, which is a full memory barrier.
    private TaskCompletionSource<bool> _stopInProgress;

    // volatile: read lock-free by ThreadProfilingService's forward guard on another thread; written
    // under _lifecycleLock on the scheduler thread.
    private volatile bool _isActive;

    // Set under _lifecycleLock when a session is armed (_isActive true, drain schedule running) but native
    // sampling is NOT running because the agent is not connected (no profiles endpoint resolved yet).
    // Mirrors _sendBackoffActive: native is stopped, IsActive reports false (so the thread profiler's
    // mutual-exclusion guard lets it run and CP isn't charged for a suspend resource it isn't using), the
    // drain timer keeps ticking as a no-op, and OnAgentConnected resumes native the same way the backoff
    // probe/reconnect path does. This exists because native sampling's stop-the-world SuspendRuntime must
    // not run every tick on an air-gapped or bad-license host that never connects -- the drain already
    // dropped every batch there, so the sampling was pure waste. volatile: read lock-free by IsActive on
    // another thread; written under _lifecycleLock.
    private volatile bool _awaitingConnect;

    // At-most-one latch for the connect-resume retry timer. ResumeAfterConnect is invoked from several
    // places that can fire repeatedly while a thread-profiling session keeps the resume deferred -- every
    // DrainOnce self-heal tick and each OnAgentConnected -- and each deferral would otherwise schedule its
    // own ExecuteOnce(ResumeAfterConnect) retry, stacking a new retry chain per tick for the length of the
    // TP session. This latch keeps exactly one retry outstanding: set when a retry is scheduled, cleared
    // when that scheduled retry actually runs (ConnectResumeRetry). Only ever read/written under
    // _lifecycleLock.
    private bool _connectResumeRetryPending;

    // Whether this session has already logged its canonical "Session started; sampling every ... draining
    // every ..." line (an integration-test contract matched by every CP integration/container test). The
    // line must fire exactly once per session, at the FIRST native start -- which, when the start was
    // deferred until connect, happens in ResumeAfterConnect rather than StartLocked. A later resume after a
    // disconnect-pause in the SAME session logs a distinct "resumed" line instead, so tests counting session
    // starts don't double-count. StartLocked resets this per session; only ever read/written under
    // _lifecycleLock.
    private bool _sessionNativeStartLogged;

    // volatile: set under _lifecycleLock by Dispose; every lock-holding entry point checks it right
    // after acquiring the lock, so a deferred callback landing after Dispose (the retry timer, a
    // queued OnConfigurationUpdated) becomes a no-op instead of restarting a sampler Dispose already
    // joined.
    private volatile bool _disposed;

    // volatile: written under _lifecycleLock, read lock-free by DrainOnce -- without it DrainOnce
    // could read a stale 0 and emit a profile with period=0. This is the SAMPLING cadence: it drives
    // _native.Start (how often native captures stacks) and, via DrainOnce, the profile's period_type=cpu
    // period. It is deliberately NOT the drain/report cadence -- see _activeReportIntervalMs.
    private volatile int _activeIntervalMs;

    // The drain/report cadence the operator configured (what BuildCommandResultLocked reports and the retune
    // compare checks). The scheduler actually polls at DrainPollIntervalMs of it (half), so a ready sweep is
    // shipped within half a report interval. Kept separate from _activeIntervalMs because the collector's two
    // wire fields (sample_interval vs. cpu_report_interval, see ContinuousProfilerCommandArgs) are
    // independently meaningful -- fine sampling, coarse reporting. Only ever read/written under _lifecycleLock
    // (StartLocked/StopLocked write it, the retune compare in ApplyConfigChange and BuildCommandResultLocked
    // read it), so no volatile is needed; the scheduler already captured the interval when ExecuteEvery was
    // called, so DrainOnce never reads it.
    private int _activeReportIntervalMs;

    // Profile-type tokens ("cpu") currently owned by an agent command rather than config; ApplyConfigChange
    // must not start/stop/retune a type present here (see StartFromCommand/StopFromCommand). A set, not a
    // bool, because the command spec is per-type -- only "cpu" exists today, but this generalizes without
    // another redesign of the guard.
    private readonly HashSet<string> _commandControlledTypes = new HashSet<string>();

    // Profile-type tokens explicitly stopped via an agent command; ApplyConfigChange must not restart one
    // of these on config's say-so alone, or an operator's stop_continuous_profiling command would be
    // silently undone by the very next ConfigurationUpdatedEvent (e.g. a reconnect). Cleared only by a
    // matching start command (see StartFromCommand) -- a process restart clears it implicitly, since this
    // is in-memory instance state.
    private readonly HashSet<string> _commandStoppedTypes = new HashSet<string>();

    private static readonly IReadOnlyDictionary<string, string> EmptyCommandExceptions = new Dictionary<string, string>();

    // Mirrors DefaultConfiguration's ContinuousProfilingSamplingIntervalMs clamp (currently 1000/60000),
    // duplicated because a command-supplied interval never flows through IConfiguration.
    private const int MinCommandIntervalMs = 1000;
    private const int MaxCommandIntervalMs = 60000;

    // Accessed via Interlocked.Read/Exchange: written from DrainOnce's scheduler thread and from
    // EndBackoffProbeIfCurrent/ResumeAfterReconnect, so a plain read/write could tear on 32-bit.
    private long _lastDrainTimestamp;

    // While backing off from repeated send failures (TripBackoffAndScheduleProbeLocked) OR while a session
    // is armed but waiting to connect (_awaitingConnect), native sampling is stopped, so CP is not really
    // consuming the suspend-mutex resource -- report false here so the thread-profiler's mutual-exclusion
    // guard doesn't refuse a start_profiler command while CP produces nothing. Internal logic that needs
    // "session is armed" reads the raw _isActive field.
    public bool IsActive => _isActive && !_sendBackoffActive && !_awaitingConnect;

    /// <summary>
    /// Thread profiler's session state, wired post-construction by <c>AgentManager</c> (settable to
    /// avoid a constructor cycle with the thread-profiling service). Continuous profiling defers its
    /// start while a thread-profiling session is in-flight; null means no seam wired, so no deferral.
    /// </summary>
    /// <remarks>
    /// Backed by a volatile field: the post-construction wiring in AgentManager.Initialize runs on the
    /// startup thread with no lock, while the reads in StartIfEnabled/ResumeAfterBackoff happen on the
    /// scheduler/command threads under ProfilingMutualExclusionGate.Acquire(). Without the release/acquire
    /// those reads could see a stale null, skip the "thread profiling is active" guard, and let both
    /// profilers arm concurrently. A property can't be marked volatile, so it wraps a volatile field.
    /// </remarks>
    public IThreadProfilingStatus ThreadProfilingStatus
    {
        get => _threadProfilingStatus;
        set => _threadProfilingStatus = value;
    }
    private volatile IThreadProfilingStatus _threadProfilingStatus;

    // Test-only observation seams. Null (a no-op) in production; never set outside unit tests. They make
    // three otherwise-invisible internal timing moments awaitable so the concurrency/dispose tests can
    // position a racy interleaving against a DETERMINISTIC barrier instead of a wall-clock Thread.Sleep --
    // a too-short sleep on a constrained runner would silently skip the intended race and still pass green
    // (lost regression coverage, not a visible flake). Same spirit as the drainShutdownWaitTimeout
    // constructor seam above: observation only, no production behavior change. Public (not internal +
    // InternalsVisibleTo, which this repo bans) and nullable so the null-conditional invoke is a cheap
    // null check on these paths.

    // Invoked by DrainOnce the instant a tick loses the _drainInFlight guard and is about to return as a
    // no-op. Lets a test await "all N guard-losing ticks have actually run and returned" rather than
    // sleeping and hoping.
    public Action DrainTickLostGuardForTesting { get; set; }

    // Invoked by StopLocked the instant a thread has dropped _lifecycleLock to enter its PRIMARY bounded
    // drain wait. Lets a test await "this stopper is now in the bounded wait (lock released)" before it
    // unblocks a racing drain that must reacquire the lock.
    public Action EnteredPrimaryDrainWaitForTesting { get; set; }

    // Invoked the instant a caller has dropped _lifecycleLock to park on the _stopInProgress wait -- either
    // StopLocked's SECOND-concurrent-stop loop or a command-driven start's WaitOutInProgressStopLocked. Lets a
    // test await "that caller is parked on the in-progress stop" before it lets the first stop complete.
    public Action EnteredStopInProgressWaitForTesting { get; set; }

    // Test-only observation of the lazy drain-buffer lifecycle: false before a session starts and after it
    // stops (the LOH block is released), true while a session is armed. Lets the H2 lazy-allocation tests
    // assert a disabled/stopped process holds no buffer without widening any other member.
    public bool IsDrainBufferAllocatedForTesting => _drainBuffer != null;

    // Test-only observation of the send-failure backoff counters, snapshotted together so a test can
    // assert the concrete post-interleaving state (not just "didn't throw") without a lock of its own --
    // acceptable for observation since these are read together only for assertions, never to drive
    // production decisions.
    public (bool SendBackoffActive, int ConsecutiveSendFailures, int BackoffIndex, int BackoffGeneration) BackoffStateForTesting =>
        (_sendBackoffActive, _consecutiveSendFailures, _backoffIndex, _backoffGeneration);

    // Test-only observation of the drain-window origin (_lastDrainTimestamp, a Stopwatch timestamp). Lets
    // tests prove the origin advances on every DrainOnce exit path that consumed or skipped a sweep -- success,
    // early return, or a thrown body -- so a skipped interval is never silently folded into a later profile's
    // reported duration. The one exception is an empty read (no sweep consumed): the origin stays put so the
    // next sweep's window spans the empty poll.
    public long LastDrainTimestampForTesting => Interlocked.Read(ref _lastDrainTimestamp);

    // Test-only Stopwatch-tick clock. Null (the real Stopwatch.GetTimestamp) in production. Every drain-window
    // timestamp the service records goes through GetTimestamp, so a test can step time deterministically
    // (e.g. a drain-window origin that is not behind `now`) instead of sleeping or racing.
    public Func<long> TimestampProviderForTesting { get; set; }

    public ContinuousProfilingService(ISampleSource sampleSource, INativeContinuousProfiler native, IProfilesTransport transport, IScheduler scheduler, IAgentHealthReporter agentHealthReporter, TimeSpan? drainShutdownWaitTimeout = null)
    {
        _sampleSource = sampleSource;
        _native = native;
        _transport = transport;
        _scheduler = scheduler;
        _agentHealthReporter = agentHealthReporter;
        _drainShutdownWaitTimeout = drainShutdownWaitTimeout ?? TimeSpan.FromSeconds(60);

        // ExecuteEvery pauses the recurring timer only until this delegate returns; dispatching via
        // Task.Run frees the shared Scheduler thread immediately so a slow send never blocks
        // harvest/samplers/health-reporter. Doesn't touch _lastDrainTask here -- only DrainOnce
        // publishes to it, after winning the _drainInFlight guard.
        _drainAction = () => Task.Run(DrainOnce);

        _subscriptions.Add<AgentConnectedEvent>(OnAgentConnected);
    }

    /// <summary>
    /// Resolves the profiles endpoint from the collector's connection (post-preconnect) and arms
    /// <see cref="_isConnected"/> so drains start doing real work. Before this fires, <see cref="DrainOnce"/>
    /// drops every tick without touching the native sample buffer -- there is nowhere to send to yet.
    /// </summary>
    private void OnAgentConnected(AgentConnectedEvent agentConnectedEvent)
    {
        // Dispose only unsubscribes via base.Dispose(), so a connect can land after Dispose; skip it.
        if (_disposed)
            return;

        var endpoint = ProfilesEndpointResolver.ResolveFromConnectionInfo(agentConnectedEvent.ConnectInfo);
        if (endpoint == null)
        {
            // A (re)connect that yields no usable endpoint means any previously-resolved endpoint is no
            // longer known-good. Clear _isConnected so DrainOnce pauses instead of POSTing to the stale
            // endpoint _transport still holds, until a later connect resolves a fresh one. On a first
            // connect this is a no-op (already false). Native sampling, if running, is paused by the next
            // drain tick (DrainOnce -> PauseNativeForDisconnect) rather than here: native must only be
            // stopped from the drain thread, which holds the _drainInFlight guard so no ReadBatch can be
            // concurrently touching native (the same safety TripBackoffAndScheduleProbeLocked relies on).
            _isConnected = false;
            Log.Debug("[ContinuousProfiling] AgentConnectedEvent had no usable connection info; profiles will not be sent.");
            return;
        }

        _transport.UpdateEndpoint(endpoint);
        _isConnected = true;
        Log.Debug("[ContinuousProfiling] Connected; profiles endpoint set to {0}.", endpoint);

        // A (re)connect is itself evidence the send path may have changed; don't make CP wait out an
        // unrelated backoff window.
        if (_sendBackoffActive)
            ResumeAfterReconnect();

        // Resume a session that was armed but is waiting for this connect (native start deferred in
        // StartLocked, or paused on an earlier disconnect). Called UNCONDITIONALLY, not gated on an unlocked
        // _awaitingConnect read: this method runs without _lifecycleLock, so a gated read here would be a
        // Dekker-style store-then-load race against StartLocked -- StartLocked (under the lock) reads
        // _isConnected == false, this thread sets _isConnected = true and reads _awaitingConnect == false
        // (not set yet), skips the resume, then StartLocked sets _awaitingConnect = true. Native would then
        // never start for the process lifetime. ResumeAfterConnect re-reads _awaitingConnect under
        // _lifecycleLock, so calling it unconditionally lets the lock serialize the gate-set against the
        // re-check; it is a cheap no-op when nothing is awaiting connect. DrainOnce also self-heals any
        // residual missed wakeup within one report interval (see its connected-but-awaiting check).
        ResumeAfterConnect();
    }

    /// <summary>
    /// Starts the drain schedule if continuous profiling is enabled in the current configuration.
    /// Safe to call more than once; a no-op while already active.
    /// </summary>
    public void StartIfEnabled()
    {
        lock (_lifecycleLock)
        {
            if (!_configuration.ContinuousProfilingEnabled)
                return;

            if (!IncludesCpuBundleLocked())
                return;

            // Config exposes only one interval, so sampling and reporting run at the same cadence on the
            // config path -- the two-cadence split matters only for command-driven starts (see StartFromCommand).
            var intervalMs = _configuration.ContinuousProfilingSamplingIntervalMs;

            var delayMs = _configuration.ContinuousProfilingDelayMs;
            if (delayMs > 0)
            {
                Log.Info("[ContinuousProfiling] Local start deferred {0} ms (profiling.delay).", delayMs);
                _scheduler.ExecuteOnce(StartFromDelayElapsed, TimeSpan.FromMilliseconds(delayMs));
                return;
            }

            StartLocked(intervalMs, intervalMs);
            ArmDurationTimerIfNeededLocked();
        }
    }

    /// <summary>
    /// Classifies IConfiguration.ContinuousProfilingInclude via
    /// <see cref="ContinuousProfilingCommandTypes.Classify"/> -- the same helper the command path uses --
    /// and reports whether it requests the cpu bundle (the only thing a local, config-driven session can
    /// start; "heap" is not implemented). Logs and returns false otherwise. Caller holds
    /// <see cref="_lifecycleLock"/>.
    /// </summary>
    private bool IncludesCpuBundleLocked()
    {
        var include = _configuration.ContinuousProfilingInclude;

        // Null/empty means no explicit include configured -- the spec's own default is "all", so treat an
        // absent list the same as ["all"] rather than a no-op. This also covers test doubles that mock
        // ContinuousProfilingEnabled without arranging ContinuousProfilingInclude.
        if (include == null || include.Count == 0)
            return true;

        var startsCpuBundle = false;
        foreach (var token in include)
        {
            ContinuousProfilingCommandTypes.Classify(token, out var startsBundle, out _);
            startsCpuBundle |= startsBundle;
        }

        if (!startsCpuBundle)
            Log.Info("[ContinuousProfiling] profiling.include ({0}) does not request cpu profiling; not starting locally.", string.Join(",", include));

        return startsCpuBundle;
    }

    /// <summary>
    /// Deferred local start callback for a non-zero IConfiguration.ContinuousProfilingDelayMs.
    /// Runs as the Scheduler's callback with no lock held; re-validates everything a command or a later
    /// config-update event may have changed while this was pending. Unlike
    /// <see cref="StopFromDurationElapsed(int)"/>, this callback needs no session-generation guard: it only
    /// ever STARTS a session, gated on <c>!_isActive</c>, and re-reads every interval/include/enabled
    /// value from live config at fire time rather than from anything captured when the delay was armed.
    /// So a stale delay timer either finds a session already running (no-ops) or finds nothing running
    /// and performs a legitimate, up-to-date start -- there is no earlier session state it could
    /// incorrectly act on the way a stale duration timer could incorrectly stop an unrelated later one.
    /// </summary>
    private void StartFromDelayElapsed()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _isActive)
                return;

            // A command has claimed or explicitly stopped the cpu bundle since this delay was armed --
            // don't let a stale local timer fight either outcome.
            if (_commandControlledTypes.Contains(ContinuousProfilingCommandTypes.Cpu) ||
                _commandStoppedTypes.Contains(ContinuousProfilingCommandTypes.Cpu))
                return;

            if (!_configuration.ContinuousProfilingEnabled || !IncludesCpuBundleLocked())
                return;

            var intervalMs = _configuration.ContinuousProfilingSamplingIntervalMs;
            StartLocked(intervalMs, intervalMs);
            ArmDurationTimerIfNeededLocked();
        }
    }

    /// <summary>
    /// Arms a local auto-stop for IConfiguration.ContinuousProfilingDurationMs ms (if &gt; 0)
    /// after a fresh local start. No-ops if the preceding <see cref="StartLocked(int, int)"/> call deferred
    /// instead of actually starting (thread-profiling mutual exclusion) -- the eventual successful retry
    /// runs through <see cref="ApplyConfigChange"/>'s own !_isActive branch, which arms its own timer then.
    /// Caller holds <see cref="_lifecycleLock"/>.
    /// </summary>
    private void ArmDurationTimerIfNeededLocked()
    {
        if (!_isActive)
            return;

        var durationMs = _configuration.ContinuousProfilingDurationMs;
        if (durationMs > 0)
        {
            // Capture the just-started session's generation -- see _sessionGeneration. IScheduler can't
            // cancel this callback, so StopFromDurationElapsed must re-check it against the current
            // generation before stopping anything.
            var generation = _sessionGeneration;
            Log.Info("[ContinuousProfiling] Local session will auto-stop after {0} ms (profiling.duration).", durationMs);
            _scheduler.ExecuteOnce(() => StopFromDurationElapsed(generation), TimeSpan.FromMilliseconds(durationMs));
        }
    }

    /// <summary>
    /// Local auto-stop callback for <see cref="ArmDurationTimerIfNeededLocked"/>. Runs as the Scheduler's
    /// callback with no lock held; respects command ownership the same way <see cref="ApplyConfigChange"/>
    /// does, so a command that took over the cpu bundle after this timer was armed isn't undone by it.
    /// <paramref name="generation"/> is the session generation captured when this timer was armed -- see
    /// _sessionGeneration; a mismatch means the session this timer was meant for is already gone (stopped
    /// and possibly replaced by a newer one), so this stale callback must not touch whatever is running now.
    /// </summary>
    private void StopFromDurationElapsed(int generation)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            if (generation != _sessionGeneration)
                return;

            if (_commandControlledTypes.Contains(ContinuousProfilingCommandTypes.Cpu))
                return;

            if (_isActive)
            {
                Log.Info("[ContinuousProfiling] profiling.duration elapsed; stopping local session.");
                StopLocked();
            }
        }
    }

    /// <summary>
    /// Reconciles the running session with the current configuration: start, stop, or retune the
    /// drain schedule as needed. Invoked off the config-update event via the scheduler so the event
    /// handler itself never does synchronous work (see <see cref="OnConfigurationUpdated"/>).
    /// </summary>
    public void ApplyConfigChange()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // An agent command owns the cpu bundle until a matching stop command or restart -- an
            // incidental config-update event must not override an operator's explicit command.
            if (_commandControlledTypes.Contains(ContinuousProfilingCommandTypes.Cpu))
                return;

            // A command-issued stop suppresses config-driven starts for that type until a matching start
            // command clears it -- otherwise this very reconciliation would undo the operator's stop the
            // moment a reconnect (or any other config-update event) fires.
            var enabled = _configuration.ContinuousProfilingEnabled && !_commandStoppedTypes.Contains(ContinuousProfilingCommandTypes.Cpu);

            if (!enabled)
            {
                if (_isActive)
                    StopLocked();
                return;
            }

            // Config exposes only one interval, so sampling and reporting share it here (see StartIfEnabled).
            var intervalMs = _configuration.ContinuousProfilingSamplingIntervalMs;

            if (!_isActive)
            {
                // A fresh enable transition (disabled->enabled, e.g. via SSC) honors include/delay/duration
                // exactly like StartIfEnabled -- unlike the retune branch below, which only retunes an
                // already-running session and must not re-arm a new delay/duration cycle.
                if (!IncludesCpuBundleLocked())
                    return;

                var delayMs = _configuration.ContinuousProfilingDelayMs;
                if (delayMs > 0)
                {
                    Log.Info("[ContinuousProfiling] Local start deferred {0} ms (profiling.delay).", delayMs);
                    _scheduler.ExecuteOnce(StartFromDelayElapsed, TimeSpan.FromMilliseconds(delayMs));
                    return;
                }

                StartLocked(intervalMs, intervalMs);
                ArmDurationTimerIfNeededLocked();
                return;
            }

            // Retune if EITHER cadence differs from what's live. Comparing the report cadence too matters
            // when config reclaims a type a stop command had left with a command-set report interval: the
            // session must fall back to config's single cadence for both. Deliberately does NOT re-arm a
            // delay/duration cycle -- this is a retune of an already-running session, not a fresh start.
            if (intervalMs != _activeIntervalMs || intervalMs != _activeReportIntervalMs)
            {
                // Retune: stop the current recurrence and reschedule at the new interval.
                StopLocked();
                StartLocked(intervalMs, intervalMs);
            }
        }
    }

    /// <summary>
    /// Starts (or no-ops if already running) continuous profiling for the requested "include" tokens.
    /// See <see cref="IContinuousProfilingCommandTarget"/>.
    /// </summary>
    public ContinuousProfilingCommandResult StartFromCommand(IReadOnlyList<string> requestedTypes, int? sampleIntervalMs, int? cpuReportIntervalMs)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || requestedTypes.Count == 0)
                return BuildCommandResultLocked(EmptyCommandExceptions);

            var exceptions = new Dictionary<string, string>();
            var startCpuBundle = false;

            foreach (var token in requestedTypes)
            {
                ContinuousProfilingCommandTypes.Classify(token, out var startsCpuBundle, out var requestsHeap);
                startCpuBundle |= startsCpuBundle;

                if (requestsHeap)
                    exceptions[ContinuousProfilingCommandTypes.Heap] = "not supported";
                else if (!startsCpuBundle)
                    exceptions[token] = "not supported"; // unrecognized token
            }

            if (startCpuBundle)
            {
                // HSM disables CP unconditionally and that must hold for the command path too, even
                // though the command path otherwise bypasses ContinuousProfilingEnabled. Check before
                // touching _commandControlledTypes -- a rejected start must not claim ownership, or a
                // later legitimate start would find it locked out with no stop able to release it.
                if (_configuration.HighSecurityModeEnabled)
                {
                    exceptions[ContinuousProfilingCommandTypes.Cpu] = "not supported: high security mode enabled";
                }
                else
                {
                    _commandControlledTypes.Add(ContinuousProfilingCommandTypes.Cpu);
                    // An explicit start command is the only thing that lifts a prior stop command's
                    // suppression (see ApplyConfigChange) -- otherwise a stop followed by a start would
                    // leave the type unable to ever restart via config again.
                    _commandStoppedTypes.Remove(ContinuousProfilingCommandTypes.Cpu);

                    // sample_interval and cpu_report_interval are two independently-meaningful wire fields
                    // (snake_case on the wire; see ContinuousProfilerCommandArgs). They must NOT collapse
                    // into one value: sample_interval drives native sampling cadence (how often stacks are
                    // captured) and the profile's reported period; cpu_report_interval drives the managed
                    // drain/report schedule (how often the native buffer is drained and POSTed). Each falls
                    // back to the local config interval independently when absent, so neither ever steals
                    // the other's value -- the previous `cpuReportIntervalMs ?? sampleIntervalMs ?? config`
                    // collapse made native sample at the coarse report rate, silently under-sampling by
                    // orders of magnitude.
                    //
                    // Keep cpu_report_interval <= sample_interval: each drain reads exactly one native
                    // sweep, and the native queue only holds two, so a report interval longer than the
                    // sample interval drops sweeps between drains.
                    var requestedSample = sampleIntervalMs ?? _configuration.ContinuousProfilingSamplingIntervalMs;
                    var clampedSample = Math.Min(MaxCommandIntervalMs, Math.Max(MinCommandIntervalMs, requestedSample));
                    var requestedReport = cpuReportIntervalMs ?? _configuration.ContinuousProfilingSamplingIntervalMs;
                    var clampedReport = Math.Min(MaxCommandIntervalMs, Math.Max(MinCommandIntervalMs, requestedReport));
                    if (clampedReport > clampedSample)
                        Log.Finest("[ContinuousProfiling] Command report interval {0}ms exceeds sample interval {1}ms; native sweeps produced between drains beyond the two-slot buffer will be dropped.", clampedReport, clampedSample);
                    // RealizeCommandStartLocked, not StartLocked directly: a config retune's StopLocked
                    // transiently drops _lifecycleLock for its bounded drain wait, and this command can
                    // acquire it in that window and observe a stale _isActive == true (the retune's stop
                    // hasn't reached its finally yet). Treating that as "already running -- idempotent no-op"
                    // would let the retune's paired StartLocked restart at the CONFIG interval and silently
                    // drop this command's requested intervals. RealizeCommandStartLocked waits the stop out
                    // and then honors the command intervals. If genuinely already running (no stop in
                    // progress), it is still an idempotent no-op per spec -- a repeat start does not retune.
                    RealizeCommandStartLocked(clampedSample, clampedReport, () => RetryCommandStart(clampedSample, clampedReport), out var startError);
                    if (startError != null)
                        exceptions[ContinuousProfilingCommandTypes.Cpu] = startError;
                }
            }

            return BuildCommandResultLocked(exceptions);
        }
    }

    // Deferred-start retry for a command-driven start. Runs as the Scheduler's callback with no lock
    // held (unlike the *Locked-suffixed helpers below, which all assume the caller already holds
    // _lifecycleLock) -- hence no "Locked" suffix -- so it takes _lifecycleLock itself before re-entering
    // StartLocked directly rather than ApplyConfigChange, which would just return on the
    // _commandControlledTypes ownership check this call is exempt from. Re-checks ownership and
    // _disposed since this runs asynchronously from whatever StopFromCommand/Dispose did while the
    // retry was pending.
    private void RetryCommandStart(int sampleIntervalMs, int reportIntervalMs)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // A matching stop command released ownership while this retry was pending -- the operator
            // no longer wants cpu profiling running, so don't resurrect it.
            if (!_commandControlledTypes.Contains(ContinuousProfilingCommandTypes.Cpu))
                return;

            // Failure here is only logged, not surfaced to a command response: this retry runs on the
            // scheduler's own callback, long after StartFromCommand's synchronous response was already sent.
            // Routes through RealizeCommandStartLocked (not StartLocked directly) so a retry landing in a
            // concurrent retune's transient lock-drop window honors this command's intervals too, rather than
            // no-oping on a stale _isActive == true and inheriting the retune's config-interval restart --
            // the same defect the StartFromCommand path above guards against.
            RealizeCommandStartLocked(sampleIntervalMs, reportIntervalMs, () => RetryCommandStart(sampleIntervalMs, reportIntervalMs), out _);
        }
    }

    private enum StopWaitOutcome
    {
        // No stop was tearing the session down when this call arrived -- any _isActive it observes is settled,
        // not a mid-teardown snapshot.
        NoneInProgress,
        // A stop was in progress; this call waited it out and now holds the lock with _stopInProgress cleared.
        Completed,
        // A stop was in progress but outran the bounded wait (wedged in native or its own drain wait).
        TimedOut
    }

    /// <summary>
    /// Realizes a command-driven start at <paramref name="sampleIntervalMs"/> (native sampling cadence) and
    /// <paramref name="reportIntervalMs"/> (drain/report cadence), correct across a concurrent config retune's
    /// transient <see cref="_lifecycleLock"/> drop (see <see cref="StopLocked"/>). Caller holds
    /// <see cref="_lifecycleLock"/>.
    /// </summary>
    /// <remarks>
    /// The bug this closes: a retune runs <c>lock { StopLocked(); StartLocked(configInterval); }</c>, and
    /// <see cref="StopLocked"/> drops the lock for its bounded drain wait. A command-driven start that
    /// acquires the lock in that window sees <see cref="_isActive"/> still true (the retune's stop hasn't hit
    /// its finally yet) and, if it treated that as "already running -- idempotent no-op", would claim command
    /// ownership but let the retune's paired <see cref="StartLocked(int, int)"/> restart at the CONFIG interval,
    /// silently dropping the command's requested intervals (and, since ownership is now claimed, config can
    /// never retune it back). So: wait the in-progress stop out first. If nothing was in progress, this is the
    /// ordinary path -- start when inactive, idempotent no-op when active. If a stop WAS in progress and the
    /// session is active again afterward, that session was necessarily restarted by the retune (a plain stop
    /// leaves it inactive), so honor the command intervals by retuning to them.
    /// </remarks>
    private void RealizeCommandStartLocked(int sampleIntervalMs, int reportIntervalMs, Action deferredRetryAction, out string startError)
    {
        startError = null;

        var stopWait = WaitOutInProgressStopLocked();

        // A wedged concurrent stop (past the bounded wait) or a Dispose that ran during the wait: don't start
        // onto a half-torn-down or disposed session. StartLocked re-checks _disposed too, but bailing here
        // also avoids piling a start onto a stop still wedged in native.
        if (stopWait == StopWaitOutcome.TimedOut || _disposed)
            return;

        if (!_isActive)
        {
            StartLocked(sampleIntervalMs, reportIntervalMs, deferredRetryAction, out startError);
            return;
        }

        // Already active. Only retune if we actually had to wait out a stop AND a live cadence differs:
        // that combination means a retune restarted the session at the config interval while this command
        // was parked, so its requested cadences were about to be lost. A genuine repeat start (no stop in
        // progress) stays an idempotent no-op per spec.
        if (stopWait == StopWaitOutcome.Completed && (_activeIntervalMs != sampleIntervalMs || _activeReportIntervalMs != reportIntervalMs))
        {
            StopLocked();
            StartLocked(sampleIntervalMs, reportIntervalMs, deferredRetryAction, out startError);
        }
    }

    /// <summary>
    /// Waits out any stop that is currently tearing the session down while holding a transiently-dropped
    /// <see cref="_lifecycleLock"/> (see <see cref="StopLocked"/>, which publishes <see cref="_stopInProgress"/>
    /// and drops the lock for its bounded drain wait). Drops and reacquires <see cref="_lifecycleLock"/> for
    /// each wait exactly like StopLocked's own second-caller loop, and loops to also drain a newer stop that
    /// appears in the gap before this thread reacquires. Caller holds <see cref="_lifecycleLock"/>.
    /// </summary>
    private StopWaitOutcome WaitOutInProgressStopLocked()
    {
        var waited = false;
        while (true)
        {
            var inProgress = _stopInProgress;
            if (inProgress == null)
                return waited ? StopWaitOutcome.Completed : StopWaitOutcome.NoneInProgress;

            waited = true;
            Monitor.Exit(_lifecycleLock);
            bool completed;
            try
            {
                // Test-only observation point: the lock is dropped and this thread is about to park on the
                // in-progress stop. Inside the try so the finally still reacquires the lock even if a test
                // hook were to throw.
                EnteredStopInProgressWaitForTesting?.Invoke();
                completed = inProgress.Task.Wait(_drainShutdownWaitTimeout);
            }
            finally
            {
                Monitor.Enter(_lifecycleLock);
            }

            if (!completed)
            {
                Log.Warn("[ContinuousProfiling] Timed out after {0} waiting for a concurrent stop already in progress before a command-driven start.", _drainShutdownWaitTimeout);
                return StopWaitOutcome.TimedOut;
            }
        }
    }

    /// <summary>
    /// Stops (or no-ops if not running) continuous profiling for the requested "include" tokens, and
    /// releases command ownership of those types back to config control. See
    /// <see cref="IContinuousProfilingCommandTarget"/>.
    /// </summary>
    public ContinuousProfilingCommandResult StopFromCommand(IReadOnlyList<string> requestedTypes)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return BuildCommandResultLocked(EmptyCommandExceptions);

            var exceptions = new Dictionary<string, string>();

            // An empty/absent include on a STOP command means "stop everything currently active or
            // command-controlled" -- asymmetric with START, where an empty include is a no-op query (see
            // StartFromCommand). Today that's just the cpu bundle, the only supported command-controlled
            // type, so there is nothing to classify.
            var stopCpuBundle = requestedTypes.Count == 0;

            if (!stopCpuBundle)
            {
                foreach (var token in requestedTypes)
                {
                    ContinuousProfilingCommandTypes.Classify(token, out var startsCpuBundle, out var requestsHeap);
                    stopCpuBundle |= startsCpuBundle;

                    if (requestsHeap)
                        exceptions[ContinuousProfilingCommandTypes.Heap] = "not supported";
                    else if (!startsCpuBundle)
                        exceptions[token] = "not supported"; // unrecognized token
                }
            }

            if (stopCpuBundle)
            {
                // Release command ownership regardless of whether it was actually active -- a stop always
                // hands the type back to config control, matching "stop while not profiling is a no-op
                // success". Record the suppression too, so config can't silently undo this stop (see
                // ApplyConfigChange); only a matching start command lifts it.
                _commandControlledTypes.Remove(ContinuousProfilingCommandTypes.Cpu);
                _commandStoppedTypes.Add(ContinuousProfilingCommandTypes.Cpu);

                if (_isActive)
                    StopLocked();
            }

            return BuildCommandResultLocked(exceptions);
        }
    }

    private ContinuousProfilingCommandResult BuildCommandResultLocked(IReadOnlyDictionary<string, string> exceptions)
    {
        var activeTypes = _isActive
            ? new[] { ContinuousProfilingCommandTypes.Cpu }
            : Array.Empty<string>();
        // Echo the two cadences separately and honestly: while active they are the live sampling and
        // report intervals (which may legitimately differ); while inactive there is no session, so both
        // report the local config interval the next config-driven start would use.
        var sampleIntervalMs = _isActive ? _activeIntervalMs : _configuration.ContinuousProfilingSamplingIntervalMs;
        var reportIntervalMs = _isActive ? _activeReportIntervalMs : _configuration.ContinuousProfilingSamplingIntervalMs;

        return new ContinuousProfilingCommandResult(activeTypes, sampleIntervalMs, reportIntervalMs, exceptions);
    }

    private void StartLocked(int sampleIntervalMs, int reportIntervalMs) => StartLocked(sampleIntervalMs, reportIntervalMs, ApplyConfigChange, out _);

    // sampleIntervalMs drives native sampling (_native.Start) and the profile's reported period;
    // reportIntervalMs drives the managed drain/report schedule (_scheduler.ExecuteEvery). They are equal on
    // the config path (config exposes one interval) and may differ on the command path (see StartFromCommand).
    //
    // deferredRetryAction: config-driven callers (StartIfEnabled, a retune) pass the default
    // ApplyConfigChange overload above to re-check live config on retry. StartFromCommand passes
    // RetryCommandStart instead, since ApplyConfigChange's ownership check would make a
    // command-driven retry a permanent no-op.
    //
    // startError: null on success (including a deferred-by-thread-profiling no-op, which isn't a
    // failure); set to the failure's message when either the native start (inside the Gate) or the
    // post-Gate schedule/seam setup throws. Only StartFromCommand's synchronous caller reads this -- a
    // deferred retry's failure has no command response left to attach to, so it stays log-only (see
    // RetryCommandStart).
    private void StartLocked(int sampleIntervalMs, int reportIntervalMs, Action deferredRetryAction, out string startError)
    {
        startError = null;

        // Never (re)start on a disposed service. Reachable even without a deferred callback: StopLocked
        // transiently drops _lifecycleLock during its bounded wait, so Dispose can run between a
        // retune's StopLocked/StartLocked pair and leave _isActive stuck true with nothing running.
        if (_disposed)
            return;

        if (_isActive)
            return;

        // The Gate covers ONLY the reverse mutual-exclusion guard and the arm-and-start of native
        // sampling -- never the unwind. Once _native.Start has been called (succeeded OR thrown),
        // _isActive is already true, so ThreadProfilingService's forward guard will refuse a concurrent
        // thread-profiling start whether or not the Gate is still held; nothing past that point needs it.
        // Everything after the Gate (the drain schedule, the timestamp/interval bookkeeping, the
        // trace-context seam) and any unwind via StopLocked therefore runs OUTSIDE the Gate. That is
        // deliberate: StopLocked can block for up to _drainShutdownWaitTimeout, and holding this
        // process-wide Gate across that wait would stall ThreadProfilingService.StartThreadProfilingSession
        // -- which runs synchronously on the agent-command thread -- and the whole command batch behind it.
        // StopLocked still runs under _lifecycleLock (this method's callers hold it for all of StartLocked)
        // and drops/reacquires it internally for its own bounded wait.
        //
        // Reverse mutual-exclusion guard: never start while a thread-profiling session is in-flight; defer
        // and retry (the retry re-reads config via ApplyConfigChange, so disable-while-deferred just
        // no-ops). Serialized against ThreadProfilingService's forward guard via
        // ProfilingMutualExclusionGate.Acquire(); this method holds _lifecycleLock, so lock order is
        // _lifecycleLock -> Gate, never reversed.
        Exception startException = null;
        var nativeStartResult = 0;
        using (ProfilingMutualExclusionGate.Acquire())
        {
            if (ThreadProfilingStatus?.IsThreadProfilingActive == true)
            {
                Log.Info("[ContinuousProfiling] Start deferred: a thread-profiling session is active; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                _scheduler.ExecuteOnce(deferredRetryAction, DeferredStartRetryInterval);
                return;
            }

            // Clear backoff state left over from a previous session -- otherwise disabling CP while a
            // probe is pending and re-enabling later leaves _sendBackoffActive stuck true forever. Ints
            // written before the volatile flag, matching ResumeAfterReconnect's order, so the flag's
            // write publishes the zeroed counters too.
            _consecutiveSendFailures = 0;
            _backoffIndex = 0;
            // Supersede any probe still pending from a previous session so it no-ops instead of
            // resuming sampling this fresh session didn't schedule.
            _backoffGeneration++;
            _sendBackoffActive = false;
            // Cleared here and set below only if this start finds the agent not yet connected; the connect
            // resume (OnAgentConnected -> ResumeAfterConnect) clears it again when native actually starts.
            _awaitingConnect = false;
            // Fresh session: the canonical "Session started" line has not been logged yet. Logged at the
            // first native start -- here if connected, else in ResumeAfterConnect once connected.
            _sessionNativeStartLogged = false;
            _stopSignaled = false;

            // Arm the reverse-guard flag before starting native sampling, while still holding the Gate,
            // so ThreadProfilingService can't observe a stale "not active" value.
            _isActive = true;
            // New session identity for this start -- see _sessionGeneration.
            _sessionGeneration++;
            // Fresh session: forget every remembered stack and the unavailable-CPU-delta run, and re-arm the
            // once-per-session unavailable-delta warning (which ResetCpuAttributionState deliberately keeps).
            _runStateAttributor.Reset();
            _unavailableCpuDeltaTracker.ResetForNewSession();

            try
            {
                // Allocate the LOH drain buffer here rather than in the constructor so a process that never
                // enables continuous profiling pays no LOH. Reused across drains for this session and freed
                // in StopLocked; a retune's stop/start pair reallocates (acceptable -- retunes are rare, and
                // the freed same-size LOH block is reusable). An OOM here is captured like a native-start
                // failure and unwound via StopLocked below (outside the Gate), which nulls the field again.
                if (_drainBuffer == null)
                    _drainBuffer = new byte[DrainBufferSize];

                // Native sampling is decoupled from the drain schedule, but it must NOT run while the agent
                // is not connected: the drain drops every batch until an endpoint resolves (DrainOnce's
                // !_isConnected gate), so running the stop-the-world sampler meanwhile is pure overhead --
                // and on an air-gapped or bad-license host that never connects it would suspend the runtime
                // every tick forever. Defer the native start to OnAgentConnected (ResumeAfterConnect) in
                // that case; _awaitingConnect makes IsActive report false so the thread profiler isn't
                // blocked while CP samples nothing. The drain schedule is still armed below so sending
                // starts the instant we connect and resume.
                if (!_isConnected)
                {
                    _awaitingConnect = true;
                }
                else
                {
                    // A non-zero result is a native failure that doesn't throw: the profiler singleton not yet
                    // initialized, a null ICorProfilerInfo, or a worker-thread creation failure caught inside
                    // native Start. Native sampling is NOT running in any of those cases, so capture it here and
                    // treat it exactly like a thrown exception below rather than arming a dead drain schedule.
                    nativeStartResult = _native.Start(sampleIntervalMs);
                }
            }
            catch (Exception ex)
            {
                // Capture, don't unwind here: StopLocked must run outside the Gate (see the block comment
                // above). _isActive stays true until that StopLocked's finally, so the reverse guard keeps
                // refusing a thread-profiling start throughout the unwind window.
                startException = ex;
            }
        }

        if (startException != null || nativeStartResult != 0)
        {
            if (startException != null)
            {
                Log.Error(startException, "[ContinuousProfiling] Failed to start the drain schedule.");
                startError = startException.Message;
            }
            else
            {
                // Treat a non-zero native result identically to a thrown exception: log, unwind, and do NOT
                // arm the drain schedule -- the same discipline the throw path above follows.
                Log.Error("[ContinuousProfiling] Native start reported failure (0x{0:X8}); not arming the drain schedule.", nativeStartResult);
                startError = $"native start failed (0x{nativeStartResult:X8})";
            }

            // _isActive is armed before the first call that can fail, so a half-started session must be
            // unwound, or the flag lies to IsActive and permanently blocks thread profiling.
            StopLocked();
            return;
        }

        try
        {
            // trackAsAgentWork: false -- _drainAction is only `() => Task.Run(DrainOnce)` (see field
            // decl below), so this flag would tag the scheduler-thread dispatch, not the pool thread
            // that actually runs DrainOnce; it can't cover the drain body regardless of its value.
            // Most of DrainOnce's own CPU is covered anyway: OtlpProfileBuilder's frame-text filter
            // (IsAgentThreadSample) excludes NewRelic.Agent.Core.* frames from the profile whether or
            // not the sampling thread is tagged as agent work. The residual, accepted gap is the
            // window parked inside Send -- off-CPU, BCL-only frames, invisible to the frame-text filter.
            _scheduler.ExecuteEvery(_drainAction, TimeSpan.FromMilliseconds(DrainPollIntervalMs(reportIntervalMs)), trackAsAgentWork: false);
            _activeIntervalMs = sampleIntervalMs;
            _activeReportIntervalMs = reportIntervalMs;
            Interlocked.Exchange(ref _lastDrainTimestamp, GetTimestamp());

            // Arm trace-context correlation only now that native sampling is running, and publish the seam so
            // the wrapper hot path starts pushing the current trace/span on each app thread.
            _continuousProfilingContext.Enable(_native);
            ContinuousProfilingContext.Instance = _continuousProfilingContext;

            if (_awaitingConnect)
            {
                // Must NOT match the "Session started; sampling every N ms, draining every M ms." contract --
                // the canonical line is logged later, at the first native start, by ResumeAfterConnect.
                Log.Info("[ContinuousProfiling] Session armed; native sampling deferred until the agent connects (sample interval {0} ms, report interval {1} ms).", sampleIntervalMs, reportIntervalMs);
            }
            else
            {
                // Connected at start: native sampling is running now, so emit the canonical session-started
                // line here and mark it logged so a later reconnect-resume doesn't repeat it.
                _sessionNativeStartLogged = true;
                Log.Info("[ContinuousProfiling] Session started; sampling every {0} ms, draining every {1} ms.", sampleIntervalMs, DrainPollIntervalMs(reportIntervalMs));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[ContinuousProfiling] Failed to start the drain schedule.");
            startError = ex.Message;

            // Native sampling did start (the Gate block succeeded) but a post-Gate setup step threw, so the
            // half-started session must still be unwound -- same reasoning as the native-start failure above.
            StopLocked();
        }
    }

    private void StopLocked()
    {
        // A second concurrent call can land while another thread's StopLocked has dropped
        // _lifecycleLock below during its own bounded drain wait; wait for that stop to actually finish
        // before proceeding (this wait also drops _lifecycleLock, for the same reason). A completed wait
        // doesn't necessarily satisfy this caller's own request -- a start can have run in between (a
        // retune's StopLocked/StartLocked pair holds the lock across both) -- so fall through and stop
        // again if _isActive is still true. The loop also drains a THIRD thread's newer _stopInProgress
        // that may appear in the gap before this thread reacquires the lock.
        while (true)
        {
            var inProgress = _stopInProgress;
            if (inProgress == null)
                break;

            Monitor.Exit(_lifecycleLock);
            bool completed;
            try
            {
                // Test-only observation point: this second caller has dropped the lock and is about to
                // park on the in-progress stop. Inside the try so the finally still reacquires the lock
                // even if a test hook were to throw.
                EnteredStopInProgressWaitForTesting?.Invoke();
                completed = inProgress.Task.Wait(_drainShutdownWaitTimeout);
            }
            finally
            {
                Monitor.Enter(_lifecycleLock);
            }

            if (!completed)
            {
                // That stop outran the bound -- wedged in the drain wait or in native. Piling a second stop
                // on top would make things worse, so this caller's own stop/retune request silently
                // no-ops (only the Warn below records it). Accepted: better than retrying onto a wedged
                // native session.
                Log.Warn("[ContinuousProfiling] Timed out after {0} waiting for a concurrent stop already in progress.", _drainShutdownWaitTimeout);
                return;
            }

            if (!_isActive)
                return;
        }

        var myStop = new TaskCompletionSource<bool>();
        _stopInProgress = myStop;

        try
        {
            // Disarm correlation first so the wrapper hot path stops pushing before native sampling stops.
            // Restore the inert default instance so IsEnabled is false again everywhere.
            _continuousProfilingContext.Disable();
            ContinuousProfilingContext.Instance = new ContinuousProfilingContext();

            _scheduler.StopExecuting(_drainAction);

            // Signal, lock-free, before the bounded wait below -- lets a racing drain's OnSendResult skip
            // its backoff bookkeeping cheaply (optimization only; see the fence below for what makes the
            // wait itself safe).
            _stopSignaled = true;

            // Full fence pairing with DrainOnce's own fence (its Interlocked.Exchange when publishing
            // _lastDrainTask). Without it, this thread's plain read of _lastDrainTask below and the
            // volatile write above could each reorder past the other relative to DrainOnce's
            // _stopSignaled recheck, letting "this thread reads a stale _lastDrainTask" and "DrainOnce
            // reads _stopSignaled == false" both be true at once -- leaving the bounded wait below with
            // nothing to wait on while a late drain still runs.
            Thread.MemoryBarrier();

            // StopExecuting only guarantees the scheduler considers _drainAction finished; since that
            // action just dispatches DrainOnce via Task.Run, wait for the real drain explicitly before
            // _native.Stop(), or a detached drain could still be touching the native profiler after
            // teardown.
            var drainTask = _lastDrainTask;
            if (!drainTask.IsCompleted)
            {
                // Drop _lifecycleLock for exactly this wait (legal: Monitor supports same-thread
                // recursive acquire/release, and the finally below reacquires unconditionally) -- see
                // the locking-posture note on _lifecycleLock for why holding it for the whole wait would
                // self-deadlock against a racing drain's OnSendResult.
                Monitor.Exit(_lifecycleLock);
                try
                {
                    // Test-only observation point: the lock is dropped and this thread is about to enter
                    // the bounded wait. Inside the try so the finally still reacquires the lock even if a
                    // test hook were to throw.
                    EnteredPrimaryDrainWaitForTesting?.Invoke();
                    if (!drainTask.Wait(_drainShutdownWaitTimeout))
                    {
                        Log.Warn("[ContinuousProfiling] Timed out after {0} waiting for an in-flight drain to finish before stopping native sampling.", _drainShutdownWaitTimeout);
                    }
                }
                finally
                {
                    Monitor.Enter(_lifecycleLock);
                }
            }

            // Observe the native stop result before the finally below clears _isActive. A non-zero result
            // means native sampling (and its stop-the-world suspend) may still be live while the managed
            // liveness flag ProfilingMutualExclusionGate/ThreadProfilingService rely on is about to report
            // inactive -- the actual concurrent-suspend outcome is still backstopped by the native
            // SuspendMutex, so this is a liveness-reporting gap, not a suspend-safety one, but it must not
            // pass silently.
            var stopResult = _native.Stop();
            if (stopResult != 0)
                Log.Warn("[ContinuousProfiling] Native stop reported failure (0x{0:X8}); clearing managed liveness state anyway -- native sampling may still be running while the mutual-exclusion gate reports CP inactive.", stopResult);
            Log.Info("[ContinuousProfiling] Session stopped.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[ContinuousProfiling] Failed to stop the drain schedule.");
        }
        finally
        {
            _isActive = false;
            _activeIntervalMs = 0;
            _activeReportIntervalMs = 0;
            // Clear the connect-pause gate too so a stopped session leaves no stale "awaiting connect" state
            // for a later reconnect or a fresh start to trip over (StartLocked re-clears it regardless).
            _awaitingConnect = false;
            _connectResumeRetryPending = false;
            // Release the LOH drain buffer: freeing it on stop is what keeps a disabled/stopped process at
            // zero cost. Safe even though a drain may have outrun this stop's bounded wait -- that drain
            // snapshotted the field into a local (see DrainOnce), which keeps the array alive for its own
            // duration, so nulling the field here cannot pull the buffer out from under it. A later retune
            // reallocates in StartLocked.
            _drainBuffer = null;
            // Forget every remembered stack: attribution state belongs to this session only. A drain that outran
            // the bounded wait cannot repopulate it -- see AttributeRunState's session-generation check.
            ResetCpuAttributionState();
            _stopInProgress = null;
            myStop.SetResult(true);
        }
    }

    /// <summary>
    /// Drains at most one batch and ships it. Catches everything: a drain failure must never surface
    /// in the instrumented application.
    /// </summary>
    public void DrainOnce()
    {
        // Lock-free volatile read; OnSendResult below does take _lifecycleLock once a real send has
        // happened. Dispose has joined the native worker thread, so a drain landing after this check
        // would P/Invoke into a dead sampler. _stopSignaled catches the bare stop/retune case too,
        // fenced by StopLocked's MemoryBarrier (see StopLocked).
        if (_disposed || _stopSignaled)
            return;

        // Allocated BEFORE the guard is taken so that nothing which can throw sits between winning the
        // CompareExchange below and entering the try whose finally releases it. A throw in that gap (an
        // allocation failure here, for instance) would leave _drainInFlight stuck at 1 with no thread left
        // to reset it, permanently no-oping every later drain for the process lifetime.
        var drainCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (Interlocked.CompareExchange(ref _drainInFlight, 1, 0) != 0)
        {
            // Test-only observation point: this tick lost the guard and is about to return as a no-op.
            DrainTickLostGuardForTesting?.Invoke();
            return; // another drain is already in flight (retune overlap) -- skip this tick rather than race the shared buffer
        }

        try
        {
            // Publish a task tracking THIS drain only now that the guard above is actually won -- a tick
            // that lost it returned above without touching the field.
            Interlocked.Exchange(ref _lastDrainTask, drainCompletion.Task);

            // Capture the drain-window origin ONCE, up front. The inner finally advances _lastDrainTimestamp
            // to this instant on every exit path below (success, early return, or a thrown body) except an
            // empty read, so the window a later drain reports never folds in preconnect/backoff/skip dead
            // time -- previously it only advanced on the successful-send path, so the first real drain after
            // a long preconnect window declared a duration spanning that whole window while carrying one
            // sweep of samples. An empty read (no sweep ready; routine, since the drain polls at half the
            // report interval) keeps the origin, so the next sweep's window spans the empty poll.
            // Stopwatch, not UtcNow: monotonic and immune to wall-clock steps.
            var now = GetTimestamp();

            // Set when ReadBatch returns nothing; makes the inner finally leave _lastDrainTimestamp alone.
            var emptyRead = false;

            // The session this drain belongs to, captured before ReadBatch (the Interlocked.Exchange above is a
            // full fence). A drain that outlived its session is discarded by comparing this against the current
            // generation under _lifecycleLock (see AttributeRunState).
            var sessionGeneration = Volatile.Read(ref _sessionGeneration);

            try
            {
                // Narrows (doesn't close -- see StopLocked's fence) the same race the top-of-method gate
                // guards: bail before ReadBatch if _stopSignaled flipped true in between.
                if (_disposed || _stopSignaled)
                    return;

                // Not connected: nowhere to send. If native sampling is running (a session was armed and
                // connected, then lost its endpoint), pause it from here -- this drain thread holds the
                // _drainInFlight guard, so no ReadBatch can race _native.Stop (the same safety the backoff
                // pause relies on). The resume happens on reconnect (OnAgentConnected -> ResumeAfterConnect).
                // PauseNativeForDisconnectLocked no-ops if native isn't actually running (never connected --
                // start was deferred -- or already paused for backoff/connect), so a never-connected session
                // just skips here with native still unstarted.
                if (!_isConnected)
                {
                    PauseNativeForDisconnect();
                    return;
                }

                // Self-heal a missed connect wakeup: we are connected, yet a session is still parked awaiting
                // connect (its native start was deferred). OnAgentConnected normally resumes it, but if that
                // wakeup were ever missed (e.g. a lost-wakeup race on startup), native would stay stopped for
                // the process lifetime. Resuming here bounds any such miss to one report interval. Cheap: a
                // volatile read that is false on every steady-state tick. ResumeAfterConnect re-checks under
                // the lock; skip this tick and let the next one drain once native is running again.
                if (_awaitingConnect)
                {
                    ResumeAfterConnect();
                    return;
                }

                // _sendBackoffActive: sampling itself is paused while backing off, so this is mostly a cheap
                // guard against the recurring timer's own ticks meanwhile.
                if (_sendBackoffActive)
                    return;

                // Read once into a local: StopLocked can null the field while this drain is still running (it
                // releases the buffer in its finally, and its wait for an in-flight drain is bounded and can
                // time out). The local keeps the array alive for the rest of this drain. A null here means no
                // session is armed (buffer not yet allocated, or already released), so there is nothing to drain.
                var drainBuffer = _drainBuffer;
                if (drainBuffer == null)
                    return;

                var bytesRead = _sampleSource.ReadBatch(drainBuffer);
                if (bytesRead <= 0)
                {
                    // Nothing ready: this poll consumed no sweep, so the origin must stay put (see the finally) and
                    // the next sweep's window spans the empty poll.
                    emptyRead = true;
                    return;
                }

                // Both checks below guard against native/managed drifting apart: `>` would mean
                // BufferParser walks off the buffer end (can't happen today -- native already caps at
                // DrainBufferSize), and `>=` flags an exact-fill batch as a tripwire for the two
                // constants ever diverging.
                if (bytesRead > drainBuffer.Length)
                {
                    Log.Debug("[ContinuousProfiling] ReadBatch reported {0} bytes, exceeding the {1}-byte buffer; discarding this drain.", bytesRead, drainBuffer.Length);
                    SafeReportError();
                    return;
                }

                if (bytesRead >= drainBuffer.Length)
                {
                    Log.Debug("[ContinuousProfiling] ReadBatch filled the entire {0}-byte drain buffer; the batch may have been truncated.", drainBuffer.Length);
                    _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityDrainBufferBoundaryMetric);
                }

                var samples = BufferParser.Parse(drainBuffer, bytesRead, out var batchStats, out var parseFailed, out var batchVersion);

                if (parseFailed)
                {
                    Log.Debug("[ContinuousProfiling] BufferParser rejected this drain's buffer (truncated header, unknown batch version, or a sample seen before StartBatch); discarding.");
                    SafeReportError();
                    return;
                }

                // Surface the native BatchStats for CP overhead/fidelity analysis (and OTel FinalStats parity):
                // microsSuspended = the stop-the-world window this sweep; skipped = threads/frames the walk missed;
                // deferred = threads round-robin-deferred beyond the native capture capacity this sweep (diagnostic
                // only: values are CPU deltas since each thread's last visit, so a deferred thread's next sample
                // already covers the ticks it missed -- no scaling);
                // actualPeriodMs = the real tick period native measured (larger than the configured interval when
                // a capture overran it; diagnostic only, not used in value math).
                if (batchStats != null && Log.IsFinestEnabled)
                    Log.Finest("[ContinuousProfiling] batch stats: microsSuspended={0} threads={1} frames={2} skipped={3} deferred={4} actualPeriodMs={5} truncatedThreads={6} droppedTicks={7} samples={8} idleSkipped={9}",
                        batchStats.MicrosSuspended, batchStats.Threads, batchStats.Frames, batchStats.Skipped, batchStats.DeferredThreads, batchStats.ActualSamplePeriodMs, batchStats.TruncatedThreads, batchStats.DroppedTicks, samples.Count, batchStats.IdleSkippedThreads);

                // Surface native-side profiling-data loss as supportability metrics (recorded before the
                // empty-batch early return below, so a tick that truncated every captured thread -- emitting
                // zero samples -- is still counted). The native side already logs each episode at Warn; these
                // give operators the ongoing volume, the same way the OTLP egress side pairs its Warn with a
                // dropped-payload counter.
                if (batchStats != null)
                {
                    if (batchStats.TruncatedThreads > 0)
                        _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityTruncatedThreadsMetric, batchStats.TruncatedThreads);
                    if (batchStats.DroppedTicks > 0)
                        _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityDroppedTicksMetric, batchStats.DroppedTicks);
                    if (batchStats.IdleSkippedThreads > 0)
                        _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityIdleSkippedThreadsMetric, batchStats.IdleSkippedThreads);
                }

                if (samples.Count == 0)
                    return;

                // The sampling interval (ms) is the profile's period; convert to nanoseconds for
                // period_type=cpu/ns. Zero means no session interval is known any more -- StopLocked's
                // finally zeroes _activeIntervalMs, and a drain that outran its bounded wait can reach
                // here afterward. OtlpProfileBuilder emits no profiles at all without a period, so
                // continuing would POST an empty payload and then score its HTTP outcome as a send
                // success/failure in the backoff state machine for a drain that carried no data.
                var sampleIntervalMs = _activeIntervalMs;
                var periodNanos = (long)sampleIntervalMs * 1_000_000L;
                if (periodNanos <= 0)
                {
                    Log.Debug("[ContinuousProfiling] Drain completed with no active sampling interval (session stopped); discarding {0} sample(s) rather than sending an empty profile.", samples.Count);
                    return;
                }

                var durationNano = ElapsedNanos(Interlocked.Read(ref _lastDrainTimestamp), now);
                // The window ends now; it started durationNano ago -- not the reverse. Getting this backwards
                // makes every profile appear to cover [now, now + duration) instead of the interval actually
                // sampled, [now - duration, now). _lastDrainTimestamp is advanced to `now` in this drain's
                // finally (see the note where `now` is captured), so it advances on every exit path that read a sweep -- not
                // only this successful one.
                var startUnixNano = ToUnixNano(DateTime.UtcNow) - durationNano;

                // Value every sample with its thread's CPU time since its previous visit, attributed with the
                // previous-stack rule (see RunStateAttributor). Not the period, and no round-robin scaling: a thread
                // deferred for several ticks already carries their CPU in its delta. Attribution runs on every sample
                // before the agent-code filter in Build, so a waiting sample follows its remembered running sample's
                // IsAgentWork. profile.Period stays the configured interval (periodNanos).
                var attributed = AttributeRunState(sessionGeneration, samples, batchVersion, sampleIntervalMs);
                if (attributed == null)
                    return; // this drain's session was stopped/restarted meanwhile; its samples are discarded

                // Exclude the agent's own threads/frames unless the undocumented appSettings opt-in is set.
                var request = OtlpProfileBuilder.Build(attributed.Samples, attributed.ValuesNanos, startUnixNano, durationNano, ServiceName, _configuration.EntityGuid, _configuration.UtilizationHostName, periodNanos, _configuration.ContinuousProfilingIncludeAgentCode);

                // Build drops samples with no CPU to credit (unknown/zero delta, or waiting with no remembered running
                // stack) and, with includeAgentCode:false, agent samples. Either can drop every sample this sweep
                // caught, leaving zero Profiles under the built ScopeProfiles -- don't POST an empty request.
                if (request.ResourceProfiles.Count == 0 || request.ResourceProfiles[0].ScopeProfiles.Count == 0
                    || request.ResourceProfiles[0].ScopeProfiles[0].Profiles.Count == 0)
                {
                    Log.Debug("[ContinuousProfiling] All {0} sample(s) this sweep were filtered (no CPU to credit, or agent code excluded); nothing to send.", samples.Count);
                    return;
                }

                bool sent;
                try
                {
                    sent = _transport.Send(request);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[ContinuousProfiling] Send threw; treating as a failed send.");
                    sent = false;
                }
                OnSendResult(sent);

                // A dropped profile isn't a healthy drain: only count Drain/Samples when the send was actually
                // accepted, and route a failure to the same error metric the other defensive branches use.
                if (sent)
                {
                    _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityDrainMetric);
                    _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilitySamplesMetric, samples.Count);
                }
                else
                {
                    SafeReportError();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[ContinuousProfiling] Drain failed.");
                SafeReportError();
            }
            finally
            {
                // Advance the drain-window origin however the body exited (see the note where `now` is captured),
                // except after an empty read: the drain polls at half the report interval, so an empty poll is
                // routine and must not eat the time the next sweep covers. Interlocked, matching every other access
                // to this field.
                if (!emptyRead)
                    Interlocked.Exchange(ref _lastDrainTimestamp, now);
            }
        }
        finally
        {
            // Interlocked, matching the acquire side's CompareExchange above -- a plain store is not a
            // full barrier on every platform (arm64 permits reordering a plain store ahead of the writes
            // this drain just did to _drainBuffer), which could let the next tick's CompareExchange
            // succeed before those writes are visible to it. x86/x64 TSO happens to mask this, which is
            // why a plain store here was never observed to fail.
            Interlocked.Exchange(ref _drainInFlight, 0);
            // Completes drainCompletion.Task -- the same task StopLocked may currently be Wait()-ing on
            // via _lastDrainTask -- so it is safe to signal after the guard release above.
            drainCompletion.SetResult(true);
        }
    }

    /// <summary>
    /// Runs the attributor for one drain under <see cref="_lifecycleLock"/>, so it cannot interleave with the
    /// session-stop or pause resets. Returns null when this drain's session has been stopped or restarted, in which
    /// case the drain is discarded: it must neither send nor leave remembered stacks in the next session. The
    /// unavailable-delta tracking runs under the same lock, so StartLocked's reset of its set cannot race it.
    /// </summary>
    private AttributedDrain AttributeRunState(int sessionGeneration, IReadOnlyList<ManagedThreadSample> samples, int batchVersion, int sampleIntervalMs)
    {
        // Lock-free early exit, matching OnSendResult: a stopping drain's samples are discarded anyway, so don't
        // contend with StopLocked's teardown for the lock. Rechecked under the lock below.
        if (_disposed || _stopSignaled)
            return null;

        lock (_lifecycleLock)
        {
            if (_disposed || _stopSignaled || sessionGeneration != _sessionGeneration)
                return null;

            var attributed = _runStateAttributor.Attribute(samples, sampleIntervalMs);
            if (_unavailableCpuDeltaTracker.Track(samples, batchVersion))
            {
                if (_unavailableCpuDeltaTracker.WarningReason == UnavailableCpuDeltaWarningReason.StaleProfilerVersion)
                    Log.Warn("[ContinuousProfiling] CPU deltas are unavailable: the loaded NewRelic.Profiler.dll reports batch version {0}, which predates per-sample CPU deltas (added in version {1}). This is a stale or older NewRelic.Profiler.dll; update it to match this agent build.", batchVersion, BufferParser.MinBatchVersionWithCpuDeltas);
                else
                    Log.Warn("[ContinuousProfiling] CPU deltas are unavailable: {0} consecutive drains had no per-sample CPU delta, so no profile samples are being sent. The loaded NewRelic.Profiler.dll supports CPU deltas, but per-thread CPU reads are failing at runtime; check NewRelic.Profiler.<pid>.log for details.", _unavailableCpuDeltaTracker.ConsecutiveUnavailableDrains);
            }
            return attributed;
        }
    }

    /// <summary>
    /// Tracks consecutive send failures. The grace period (tolerate one blip) applies only the first
    /// time a streak starts; an already-escalated streak re-trips on a single failure. A success fully
    /// resets both counters.
    /// </summary>
    private void OnSendResult(bool sent)
    {
        // Lock-free fast exit before _lifecycleLock: once a stop/retune has signaled, this drain's
        // outcome is moot. Also avoids racing StopLocked's drainTask.Wait, which already holds
        // _lifecycleLock while this thread's ordinary `lock` would otherwise contend for it (see the
        // locking-posture note above).
        if (_stopSignaled)
            return;

        // Under _lifecycleLock: mutates the same backoff state StartLocked/EndBackoffProbe/
        // ResumeAfterReconnect write under that lock, so a racing reconnect can't clear the gate with
        // native already stopped and leave DrainOnce spinning forever with nothing sampling.
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            if (sent)
            {
                _consecutiveSendFailures = 0;
                _backoffIndex = 0;
                return;
            }

            _consecutiveSendFailures++;

            var graceCount = _backoffIndex == 0 ? SendFailureGraceCount : 1;
            if (_consecutiveSendFailures < graceCount)
                return;

            var failuresAtTrip = _consecutiveSendFailures;
            _consecutiveSendFailures = 0; // grace consumed; the next round starts fresh
            TripBackoffAndScheduleProbeLocked(failuresAtTrip);
        }
    }

    /// <summary>
    /// Pauses native sampling and schedules a single probe at the current backoff step; the drain
    /// timer keeps ticking (each tick a no-op via <see cref="_sendBackoffActive"/>) so no second timer
    /// is needed to resume sending once the probe fires. Caller already holds <see cref="_lifecycleLock"/>.
    /// </summary>
    private void TripBackoffAndScheduleProbeLocked(int failuresAtTrip)
    {
        // Stop native sampling BEFORE flipping _sendBackoffActive true (which flips IsActive false). Setting
        // the flag first would open the same asymmetric window the resume path had in reverse: IsActive
        // would report false while native is still sampling, letting a start_profiler command acquire the
        // free mutual-exclusion gate and run the thread profiler concurrently with live CP sampling. The
        // invariant is "native sampling running => IsActive true"; the forward StartLocked arms _isActive
        // inside the gate before _native.Start, StopLocked clears _isActive only after _native.Stop, and
        // this pause path likewise clears CP's visible activity only after native has actually stopped. Only
        // this drain thread runs here (it holds the _drainInFlight guard), so no concurrent drain can act on
        // the not-yet-set flag in the gap.
        //
        // Guarded like every other native call in this file: _native.Stop() is a P/Invoke that can throw
        // (SEHException/AccessViolationException). If a throw escaped here it would skip the flag set,
        // generation bump, and probe scheduling below -- and that probe is the ONLY path that ever clears
        // _sendBackoffActive (see EndBackoffProbeIfCurrent). DrainOnce's catch would swallow the throw,
        // latching nothing (backoff never armed) while consecutive failures keep mounting. Log and press on
        // so the flag is set and the probe is always scheduled; if Stop() didn't take, the probe's
        // _native.Start() re-establishes a known state (a double Start is idempotent).
        try
        {
            // A non-zero result is a native stop failure that doesn't throw: native sampling may still be
            // running as _sendBackoffActive flips IsActive to false below. Log it (the probe's _native.Start
            // still re-establishes a known state -- a double Start is idempotent) rather than pausing silently.
            var stopResult = _native.Stop();
            if (stopResult != 0)
                Log.Warn("[ContinuousProfiling] Native stop reported failure (0x{0:X8}) while pausing sampling for backoff; scheduling the resume probe anyway.", stopResult);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "[ContinuousProfiling] Pausing native sampling for backoff threw; scheduling the resume probe anyway.");
        }

        _sendBackoffActive = true;

        // Native dropped its CPU baselines with the stop above: forget every remembered stack too, so a stack seen
        // before the pause never absorbs CPU measured after the probe resumes sampling.
        ResetCpuAttributionState();

        // Tag the probe with a new generation; a prior round's probe (IScheduler can't cancel it)
        // becomes stale and no-ops instead of resuming sampling mid-round.
        var generation = ++_backoffGeneration;
        var delay = SendBackoffSequence[_backoffIndex];
        Log.Info("[ContinuousProfiling] {0} consecutive send failures; pausing sampling, retrying in {1}s.",
            failuresAtTrip, delay.TotalSeconds);
        _scheduler.ExecuteOnce(() => EndBackoffProbeIfCurrent(generation), delay);
        _backoffIndex = Math.Min(_backoffIndex + 1, SendBackoffSequence.Length - 1);
    }

    /// <summary>
    /// Forgets every remembered stack and the unavailable-CPU-delta run (the tracker's warn-once latch is per session
    /// and is left alone). Called wherever native's CPU baselines are dropped -- a session stop and the disconnect and
    /// backoff pauses -- so a stack seen before never absorbs CPU measured after, and every thread is a first visit
    /// again. Called under <see cref="_lifecycleLock"/>.
    /// </summary>
    private void ResetCpuAttributionState()
    {
        _runStateAttributor.Reset();
        _unavailableCpuDeltaTracker.Reset();
    }

    private enum ResumeOutcome
    {
        SessionInactive,
        DeferredThreadProfilingActive,
        // The agent is not connected, so native sampling must not resume (nowhere to send). The caller
        // leaves native paused and relies on OnAgentConnected to resume once an endpoint resolves.
        DeferredNotConnected,
        Resumed
    }

    /// <summary>
    /// Resumes native sampling under <see cref="_lifecycleLock"/> if the session is still active
    /// (<see cref="ResumeOutcome.SessionInactive"/> if disabled while backing off -- reviving would be
    /// wrong) and resets <see cref="_lastDrainTimestamp"/> so the first post-resume profile's duration
    /// doesn't span the paused window.
    ///
    /// Takes <see cref="ProfilingMutualExclusionGate.Acquire"/> around the actual resume -- same handshake
    /// <see cref="StartLocked(int, int, System.Action, out string)"/> uses -- so a resume can never land while a
    /// thread-profiling session is in-flight (see H1 in the 2026-08-31 review: without this,
    /// backoff/reconnect resume walked right through the mutual-exclusion guard because
    /// <see cref="IsActive"/> deliberately reports false during backoff). Caller already holds
    /// <see cref="_lifecycleLock"/>, so the nested lock order here matches
    /// <see cref="StartLocked(int, int, System.Action, out string)"/>'s documented _lifecycleLock -> Gate order.
    /// </summary>
    private ResumeOutcome TryResumeSamplingLocked()
    {
        if (!_isActive)
            return ResumeOutcome.SessionInactive;

        // Never resume the stop-the-world native sampler while disconnected -- there is nowhere to send, so
        // running it is the exact air-gapped waste this guards. This matters when a backoff probe fires
        // after a disconnect (the agent connected, failed sends tripped backoff, then a reconnect yielded no
        // usable endpoint): leave native paused and let OnAgentConnected resume once an endpoint resolves.
        if (!_isConnected)
            return ResumeOutcome.DeferredNotConnected;

        using (ProfilingMutualExclusionGate.Acquire())
        {
            if (ThreadProfilingStatus?.IsThreadProfilingActive == true)
                return ResumeOutcome.DeferredThreadProfilingActive;

            // Same non-throwing native failure modes as StartLocked's native start (see there): convert a
            // non-zero result into a throw so the callers' existing catch/reschedule handling (see
            // EndBackoffProbeIfCurrent / ResumeAfterReconnect) treats it identically to a P/Invoke throw,
            // rather than clearing the backoff gate and reporting a resume that never actually happened.
            var resumeResult = _native.Start(_activeIntervalMs);
            if (resumeResult != 0)
                throw new InvalidOperationException($"[ContinuousProfiling] Native start reported failure (0x{resumeResult:X8}) while resuming sampling.");

            // Clear the backoff gate (flips IsActive back to true) INSIDE the mutual-exclusion Gate, the
            // instant native sampling is confirmed running -- symmetric with StartLocked arming _isActive
            // inside the Gate before _native.Start. If the callers cleared it after the Gate released,
            // there would be a window where native is sampling but IsActive still reports false, and a
            // start_profiler command landing in it would acquire the just-freed Gate and run the thread
            // profiler concurrently with live CP sampling. Callers do their remaining backoff bookkeeping
            // (counter/generation resets) after this returns; only this flag gates cross-subsystem IsActive.
            _sendBackoffActive = false;
            // Native sampling is confirmed running, so clear the connect-pause gate too -- a resume driven by
            // OnAgentConnected (ResumeAfterConnect) ends the awaiting-connect state the same instant.
            _awaitingConnect = false;
        }

        Interlocked.Exchange(ref _lastDrainTimestamp, GetTimestamp());
        return ResumeOutcome.Resumed;
    }

    /// <summary>
    /// Scheduled with the generation of the round that scheduled it; no-ops if that round is no
    /// longer current (IScheduler can't cancel a stale timer). Otherwise leaves
    /// <see cref="_consecutiveSendFailures"/>/<see cref="_backoffIndex"/> alone -- if the resumed send
    /// fails too, escalation continues from where the trip left off.
    /// </summary>
    private void EndBackoffProbeIfCurrent(int generation)
    {
        ResumeOutcome outcome;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // Stale probe from a superseded round -- resuming now would clear the gate for a round it
            // has no business ending.
            if (generation != _backoffGeneration)
                return;

            try
            {
                outcome = TryResumeSamplingLocked();
            }
            catch (Exception ex)
            {
                // A transient failure resuming native sampling (e.g. a P/Invoke blip in _native.Start)
                // must not wedge CP: this probe is the ONLY path that clears _sendBackoffActive, so an
                // escaping exception would leave it stuck true forever -- native stopped, every drain a
                // no-op, IsActive false -- with no further probe scheduled (the Scheduler's CatchAndLog
                // logs but does not retry). Reschedule under the SAME generation (still current -- checked
                // above), so a newer round that bumps _backoffGeneration still supersedes this retry, the
                // same generation-guarded reschedule the deferred-thread-profiling branch below uses.
                Log.Warn(ex, "[ContinuousProfiling] Backoff-probe resume threw; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                _scheduler.ExecuteOnce(() => EndBackoffProbeIfCurrent(generation), DeferredStartRetryInterval);
                return;
            }

            // A thread-profiling session is in-flight; leave the backoff gate armed (drain keeps
            // no-oping) and retry this same probe later instead of resuming into the mutual-exclusion
            // violation H1 described. The generation guard above still protects this retry.
            if (outcome == ResumeOutcome.DeferredThreadProfilingActive)
            {
                Log.Info("[ContinuousProfiling] Backoff-probe resume deferred: a thread-profiling session is active; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                _scheduler.ExecuteOnce(() => EndBackoffProbeIfCurrent(generation), DeferredStartRetryInterval);
                return;
            }

            // Not connected: don't resume the stop-the-world sampler (nowhere to send). Leave the backoff
            // gate armed with native paused; OnAgentConnected -> ResumeAfterReconnect resumes once an
            // endpoint resolves (it runs because _sendBackoffActive is still set). The trigger is a
            // reconnect, not a timer, so no reschedule here -- sampling must stay paused until then.
            if (outcome == ResumeOutcome.DeferredNotConnected)
            {
                Log.Debug("[ContinuousProfiling] Backoff-probe resume deferred: agent not connected; sampling stays paused until reconnect.");
                return;
            }

            // _sendBackoffActive is already cleared inside TryResumeSamplingLocked's Gate on the Resumed
            // path; nothing further to flip here.
        }

        if (outcome == ResumeOutcome.Resumed)
            Log.Info("[ContinuousProfiling] Resuming sampling after backoff.");
    }

    /// <summary>
    /// Called when a reconnect arrives while backing off; fully resets backoff state (same as a
    /// successful send) since the reconnect itself is the likely fix.
    /// </summary>
    private void ResumeAfterReconnect()
    {
        ResumeOutcome outcome;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // Re-check the gate under the lock. OnAgentConnected's check is a lock-free read, and a
            // deferred retry of this method (scheduled below) runs minutes later -- either way the round
            // this resume was meant to end may already have been ended by its own probe. _sendBackoffActive
            // is the authoritative "native sampling is currently paused" signal (_isActive stays true
            // throughout a backoff round), so without this a second resume would _native.Start an
            // already-running session and reset _lastDrainTimestamp again, understating the duration
            // window of the next profile sent.
            if (!_sendBackoffActive)
                return;

            try
            {
                outcome = TryResumeSamplingLocked();
            }
            catch (Exception ex)
            {
                // Symmetric with EndBackoffProbeIfCurrent's guard: the _native.Start() inside
                // TryResumeSamplingLocked is a P/Invoke that can throw. A throw escapes before that method
                // clears _sendBackoffActive (it clears only after a successful native start, inside the
                // Gate), so the flag stays true; this method also bumps _backoffGeneration only on the
                // Resumed path below, so a throw wouldn't invalidate the still-pending trip probe either.
                // Retry the reconnect resume later; the current backoff round's
                // probe also remains scheduled as a second safety net, and whichever resumes first
                // supersedes the other via the generation / _sendBackoffActive guards.
                Log.Warn(ex, "[ContinuousProfiling] Reconnect resume threw; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                _scheduler.ExecuteOnce(ResumeAfterReconnect, DeferredStartRetryInterval);
                return;
            }

            // A thread-profiling session is in-flight; leave the backoff state exactly as-is (still
            // backing off, same generation, pending probe still scheduled) and retry the reconnect
            // resume later instead of walking through the mutual-exclusion guard (H1).
            if (outcome == ResumeOutcome.DeferredThreadProfilingActive)
            {
                Log.Info("[ContinuousProfiling] Reconnect resume deferred: a thread-profiling session is active; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                _scheduler.ExecuteOnce(ResumeAfterReconnect, DeferredStartRetryInterval);
                return;
            }

            // Raced a disconnect between OnAgentConnected setting _isConnected and this read: leave the
            // backoff state intact (still backing off, the trip's pending probe still scheduled as a safety
            // net) and let the next connect retrigger this. No reschedule -- a reconnect is the trigger.
            if (outcome == ResumeOutcome.DeferredNotConnected)
            {
                Log.Debug("[ContinuousProfiling] Reconnect resume deferred: agent not connected; leaving backoff armed.");
                return;
            }

            if (outcome == ResumeOutcome.Resumed)
            {
                // _sendBackoffActive was already cleared inside TryResumeSamplingLocked's Gate; here we only
                // do the reconnect-specific bookkeeping the backoff-probe path doesn't.
                _consecutiveSendFailures = 0;
                _backoffIndex = 0;
                // Supersede the pending probe from the round this reconnect is ending early, so it can't
                // fire later and collapse a subsequent backoff round.
                _backoffGeneration++;
            }
        }

        if (outcome == ResumeOutcome.Resumed)
            Log.Info("[ContinuousProfiling] Reconnected while backing off; resuming sampling immediately.");
    }

    /// <summary>
    /// Resumes native sampling for a session that was armed while the agent was not yet connected (its
    /// native start was deferred in <see cref="StartLocked(int, int, System.Action, out string)"/>) or was
    /// paused on an earlier disconnect (<see cref="PauseNativeForDisconnect"/>). Invoked by
    /// <see cref="OnAgentConnected"/> once an endpoint resolves. Resumes through the mutual-exclusion Gate
    /// (inside <see cref="TryResumeSamplingLocked"/>) exactly like the backoff resume paths, so a resume can
    /// never race a thread-profiling start.
    /// </summary>
    private void ResumeAfterConnect()
    {
        ResumeOutcome outcome;
        // Whether this resume is the session's FIRST native start (a deferred start finally connecting) vs a
        // resume after a disconnect-pause in an already-started session. Captured under the lock, logged
        // outside it. Drives which Info line fires -- see the per-session _sessionNativeStartLogged contract.
        var firstNativeStart = false;
        var sampleIntervalMs = 0;
        var reportIntervalMs = 0;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // Re-check under the lock: a deferred retry (scheduled below) runs later, and the session may
            // have stopped or already resumed meanwhile. _awaitingConnect is the authoritative "armed but
            // native paused waiting for connect" signal (_isActive stays true throughout).
            if (!_awaitingConnect)
                return;

            try
            {
                outcome = TryResumeSamplingLocked();
            }
            catch (Exception ex)
            {
                // Symmetric with the backoff resume guards: the _native.Start() inside
                // TryResumeSamplingLocked is a P/Invoke that can throw. It clears _awaitingConnect only
                // after a successful start, so a throw leaves the gate armed; retry later.
                Log.Warn(ex, "[ContinuousProfiling] Connect resume threw; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                ScheduleConnectResumeRetryLocked();
                return;
            }

            // A thread-profiling session is in-flight; leave native paused (awaiting-connect gate armed) and
            // retry later instead of walking through the mutual-exclusion guard (same as the backoff paths).
            if (outcome == ResumeOutcome.DeferredThreadProfilingActive)
            {
                Log.Info("[ContinuousProfiling] Connect resume deferred: a thread-profiling session is active; retrying in {0} ms.", (int)DeferredStartRetryInterval.TotalMilliseconds);
                ScheduleConnectResumeRetryLocked();
                return;
            }

            // Raced a disconnect between OnAgentConnected setting _isConnected and this read: leave the
            // awaiting-connect gate armed and let the next connect retrigger this.
            if (outcome == ResumeOutcome.DeferredNotConnected)
            {
                Log.Debug("[ContinuousProfiling] Connect resume deferred: agent not connected; leaving native paused.");
                return;
            }

            // Resumed: _awaitingConnect is already cleared inside TryResumeSamplingLocked's Gate. Clear the
            // retry latch too so a still-pending (not-yet-fired) retry timer can't suppress a legitimate new
            // retry if a later disconnect re-arms the awaiting-connect state.
            _connectResumeRetryPending = false;

            // The first native start of a deferred session emits the canonical "Session started" line (the
            // integration-test contract); a later resume after a disconnect-pause logs a distinct line.
            firstNativeStart = !_sessionNativeStartLogged;
            _sessionNativeStartLogged = true;
            sampleIntervalMs = _activeIntervalMs;
            reportIntervalMs = _activeReportIntervalMs;
        }

        if (outcome == ResumeOutcome.Resumed)
        {
            if (firstNativeStart)
                Log.Info("[ContinuousProfiling] Session started; sampling every {0} ms, draining every {1} ms.", sampleIntervalMs, DrainPollIntervalMs(reportIntervalMs));
            else
                Log.Info("[ContinuousProfiling] Resumed native sampling after reconnect.");
        }
    }

    /// <summary>
    /// Schedules a single connect-resume retry if one is not already pending. Caller holds
    /// <see cref="_lifecycleLock"/>. Dedups so repeated deferrals (every drain tick and each connect while a
    /// thread-profiling session keeps the resume blocked) don't stack a new retry chain each time -- see
    /// <see cref="_connectResumeRetryPending"/>.
    /// </summary>
    private void ScheduleConnectResumeRetryLocked()
    {
        if (_connectResumeRetryPending)
            return;

        _connectResumeRetryPending = true;
        _scheduler.ExecuteOnce(ConnectResumeRetry, DeferredStartRetryInterval);
    }

    /// <summary>
    /// The scheduled connect-resume retry callback. Clears the pending latch (this retry has now fired) and
    /// re-attempts the resume; if that defers again it re-arms exactly one new retry via
    /// <see cref="ScheduleConnectResumeRetryLocked"/>, so at most one retry is ever outstanding.
    /// </summary>
    private void ConnectResumeRetry()
    {
        lock (_lifecycleLock)
        {
            _connectResumeRetryPending = false;
        }

        ResumeAfterConnect();
    }

    /// <summary>
    /// Pauses native sampling when the agent has lost its profiles endpoint while a session is actively
    /// sampling. Invoked only from <see cref="DrainOnce"/> (never the connect event thread), so it runs on
    /// the drain thread holding the <see cref="_drainInFlight"/> guard -- no concurrent ReadBatch can be
    /// touching native while <c>_native.Stop()</c> runs, the same safety
    /// <see cref="TripBackoffAndScheduleProbeLocked"/> relies on. Mirrors that backoff pause: stop native,
    /// then set <see cref="_awaitingConnect"/> (which flips <see cref="IsActive"/> false), in that order, so
    /// the invariant "native sampling running =&gt; IsActive true" holds throughout. No-op if native is not
    /// actually running (never connected so the start was deferred, already paused for backoff/connect, a
    /// stop is in progress, or a reconnect raced in). Resumes via <see cref="ResumeAfterConnect"/>.
    /// </summary>
    private void PauseNativeForDisconnect()
    {
        lock (_lifecycleLock)
        {
            // A stop/retune is tearing the session down, or already did; don't fight it. _stopSignaled is
            // set at the top of StopLocked before its native stop.
            if (_disposed || _stopSignaled)
                return;

            // Reconnected between the lock-free gate check in DrainOnce and acquiring the lock here -- the
            // endpoint is back, so leave native running.
            if (_isConnected)
                return;

            // Nowhere to send, and the native pause below drops its CPU baselines: forget every remembered stack so
            // a stack seen before the disconnect never absorbs CPU measured after the reconnect. The same goes for
            // the remembered unavailable-delta threads: every thread is a first visit again for the restarted native.
            ResetCpuAttributionState();

            // Only pause if native sampling is actually running. IsActive is exactly that -- _isActive and
            // not already paused for backoff or connect -- so an already-paused or never-started session
            // (its native start was deferred) is a no-op here.
            if (!IsActive)
                return;

            // Stop native BEFORE setting _awaitingConnect (which flips IsActive false), matching
            // TripBackoffAndScheduleProbeLocked's ordering: the visible-activity flag must not go false while
            // native is still sampling, or a start_profiler command could acquire the freed mutual-exclusion
            // gate and run the thread profiler concurrently with live CP sampling. Guarded like every native
            // call -- a throw must not skip the gate set below; the eventual resume's _native.Start
            // re-establishes a known state (a double Stop/Start is idempotent).
            try
            {
                var stopResult = _native.Stop();
                if (stopResult != 0)
                    Log.Warn("[ContinuousProfiling] Native stop reported failure (0x{0:X8}) while pausing sampling for disconnect; will resume on reconnect anyway.", stopResult);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "[ContinuousProfiling] Pausing native sampling for disconnect threw; will resume on reconnect anyway.");
            }

            _awaitingConnect = true;
            Log.Info("[ContinuousProfiling] Agent disconnected; pausing native sampling until reconnect.");
        }
    }

    private void SafeReportError()
    {
        try
        {
            _agentHealthReporter.ReportSupportabilityCountMetric(SupportabilityErrorMetric);
        }
        catch (Exception ex)
        {
            Log.Finest(ex, "[ContinuousProfiling] Failed to report the drain-error metric.");
        }
    }

    private string ServiceName => _configuration.ApplicationNames?.FirstOrDefault() ?? string.Empty;

    /// <summary>
    /// How often the managed drain polls native for a finished sweep: half the report interval. Native samples on
    /// its own thread with +/-20% jittered waits and the scheduler timer drifts against it, and the native queue
    /// holds only two sweeps -- a consumer polling at the report interval can fall behind and make native skip whole
    /// ticks ("both sample buffers full"). Polling at twice the rate keeps the consumer strictly faster than the
    /// producer; each non-empty poll ships exactly one sweep, and an empty poll costs one cheap native read.
    /// </summary>
    public static int DrainPollIntervalMs(int reportIntervalMs) => Math.Max(1, reportIntervalMs / 2);

    private static long ToUnixNano(DateTime utc) =>
        (utc.Ticks - UnixEpochTicks) * 100L; // 1 tick == 100 ns

    private long GetTimestamp() => TimestampProviderForTesting?.Invoke() ?? Stopwatch.GetTimestamp();

    private static long ElapsedNanos(long fromTimestamp, long toTimestamp)
    {
        if (fromTimestamp <= 0 || toTimestamp <= fromTimestamp)
            return 0;

        var seconds = (toTimestamp - fromTimestamp) / (double)Stopwatch.Frequency;
        return (long)(seconds * 1_000_000_000L);
    }

    protected override void OnConfigurationUpdated(ConfigurationUpdateSource configurationUpdateSource)
    {
        // It is *CRITICAL* that this method never do anything more complicated than clearing data and starting and ending subscriptions.
        // If this method ends up trying to send data synchronously (even indirectly via the EventBus or RequestBus) then the user's application will deadlock (!!!).
        // Defer all start/stop/retune work to the scheduler so nothing runs synchronously on the config-update event.
        _scheduler.ExecuteOnce(ApplyConfigChange, TimeSpan.Zero);
    }

    public override void Dispose()
    {
        lock (_lifecycleLock)
        {
            _disposed = true;

            if (_isActive)
                StopLocked();

            // Hard-reset backstop, independent of how StopLocked returned. StopLocked's concurrent-stop
            // timeout path (a second stop landing while another stop is wedged past the bounded wait)
            // returns early WITHOUT running the finally that clears _isActive/_activeIntervalMs and
            // disarms the trace-context seam. If Dispose relied on that unwind having run, a timed-out
            // stop would leave _isActive stuck true (permanently blocking ThreadProfilingService's
            // mutual-exclusion guard for the process lifetime) and ContinuousProfilingContext.Instance
            // armed (app threads keep P/Invoking SetTraceContext into the very sampler _native.Shutdown()
            // below is about to join). Disable() is idempotent, so running it again after a normal
            // StopLocked is harmless.
            _continuousProfilingContext.Disable();
            ContinuousProfilingContext.Instance = new ContinuousProfilingContext();
            _isActive = false;
            _activeIntervalMs = 0;
            _activeReportIntervalMs = 0;
            _awaitingConnect = false;
            _connectResumeRetryPending = false;

            // StopLocked already nulls the buffer when it runs; do it here too so a service that was
            // constructed but never started, or disposed while inactive, also drops the LOH reference.
            _drainBuffer = null;

            // Explicit, deterministic join of the native worker thread on normal teardown. The native
            // destructor also guards against a never-joined thread (defense in depth against
            // std::terminate), but Dispose is the clean path -- never let a failure here escape Dispose.
            try
            {
                // A non-zero result is a native shutdown failure that doesn't throw: the native worker
                // thread may not have joined cleanly (the destructor's safety-net join is the last line of
                // defense). Log it rather than tearing down silently.
                var shutdownResult = _native.Shutdown();
                if (shutdownResult != 0)
                    Log.Warn("[ContinuousProfiling] Native shutdown reported failure (0x{0:X8}); the native worker thread may not have joined cleanly.", shutdownResult);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[ContinuousProfiling] Failed to shut down the native profiler.");
            }
        }

        base.Dispose();
    }
}
