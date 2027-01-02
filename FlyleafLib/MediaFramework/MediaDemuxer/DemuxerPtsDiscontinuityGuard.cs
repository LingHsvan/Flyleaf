namespace FlyleafLib.MediaFramework.MediaDemuxer;

/// <summary>
/// Action returned by <see cref="DemuxerPtsDiscontinuityGuard.Evaluate"/> when inspecting an incoming packet timestamp.
/// </summary>
public enum DemuxerPtsDiscontinuityAction
{
    /// <summary>Accept the packet as-is and advance tracking state.</summary>
    Accept,

    /// <summary>
    /// Unref the prematurely jumped packet and reload the unindexed fragment near <see cref="DemuxerPtsDiscontinuityDecision.ExpectedNextPtsTicks"/>.
    /// </summary>
    RecoverSeek,

    /// <summary>
    /// A backward recovery seek rewound into the previously played fragment because the media contains a real timestamp hole;
    /// seek forward to the original jumped timestamp and stop retrying this anchor.
    /// </summary>
    SkipRewoundToForward,
}

/// <summary>
/// Decision produced by <see cref="DemuxerPtsDiscontinuityGuard.Evaluate"/>.
/// </summary>
/// <param name="Action">The action the demuxer should take for the current packet.</param>
/// <param name="ExpectedNextPtsTicks">The expected continuous PTS immediately after the last accepted packet (in 100ns ticks).</param>
/// <param name="SeekTargetTicks">Target timestamp for <see cref="DemuxerPtsDiscontinuityAction.RecoverSeek"/> or <see cref="DemuxerPtsDiscontinuityAction.SkipRewoundToForward"/> (in 100ns ticks).</param>
/// <param name="ExactBoundaryTicks">Midpoint boundary between the last accepted packet and the next fragment, used to align audio-only streams without dropping packets (in 100ns ticks).</param>
public readonly record struct DemuxerPtsDiscontinuityDecision(
    DemuxerPtsDiscontinuityAction Action,
    long ExpectedNextPtsTicks,
    long SeekTargetTicks,
    long ExactBoundaryTicks);

/// <summary>
/// Pure-logic guard against FFmpeg <c>mov</c> fragmented-MP4 (<c>sidx</c> / incremental <c>index_entries</c>)
/// jumping forward at a fragment boundary back to a previously visited high-water index after a backward seek.
/// </summary>
public struct DemuxerPtsDiscontinuityGuard
{
    /// <summary>Sentinel value representing an unset timestamp (matches <c>AV_NOPTS_VALUE</c>).</summary>
    public const long NoPts = long.MinValue;

    /// <summary>Minimum unrequested forward PTS jump (in 100ns ticks) considered a fragment-index discontinuity (2000ms).</summary>
    public const long ForwardJumpThresholdTicks = 2_000L * 10_000;

    /// <summary>Offset added to expected next PTS (in 100ns ticks) so <c>mov_seek_fragment</c> lands inside the unindexed next fragment (+50ms).</summary>
    public const long RecoveryOffsetTicks = 50L * 10_000;

    /// <summary>Tolerance (in 100ns ticks) within which a recovery attempt is deduplicated to prevent infinite loops (1500ms).</summary>
    public const long SameAnchorToleranceTicks = 1_500L * 10_000;

    /// <summary>Tolerance (in 100ns ticks) for B-frame PTS reordering so trailing lower-PTS frames do not pull the anchor backward (2000ms).</summary>
    public const long ReorderToleranceTicks = 2_000L * 10_000;

    /// <summary>Tolerance (in 100ns ticks) used to detect when a backward recovery seek landed back inside the previous fragment (500ms).</summary>
    public const long RewindToleranceTicks = 500L * 10_000;

    long highWaterPtsTicks;
    long lastPtsTicks;
    long lastDurationTicks;
    bool hasBackwardSeekBelowHighWater;
    long lastRecoveryAnchorTicks;
    bool recoveryPending;
    long recoveryMinValidPtsTicks;
    long recoveryOriginalJumpPtsTicks;
    int recoveryCount;
    bool initialized;

    /// <summary>Highest packet or seek timestamp observed in the current demuxer session (in 100ns ticks).</summary>
    public readonly long HighWaterPtsTicks => initialized ? highWaterPtsTicks : NoPts;

    /// <summary>Last anchored packet timestamp in the current continuous run (in 100ns ticks).</summary>
    public readonly long LastPtsTicks => initialized ? lastPtsTicks : NoPts;

    /// <summary>Duration of the last anchored packet (in 100ns ticks).</summary>
    public readonly long LastDurationTicks => initialized ? lastDurationTicks : 0;

    /// <summary>Whether the session has performed a seek strictly below <see cref="HighWaterPtsTicks"/>.</summary>
    public readonly bool HasBackwardSeekBelowHighWater => initialized && hasBackwardSeekBelowHighWater;

    /// <summary>Whether a fragment recovery seek is currently awaiting its first post-recovery packet.</summary>
    public readonly bool RecoveryPending => initialized && recoveryPending;

    /// <summary>Total number of <see cref="DemuxerPtsDiscontinuityAction.RecoverSeek"/> decisions issued in this session.</summary>
    public readonly int RecoveryCount => initialized ? recoveryCount : 0;

    /// <summary>Resets all tracking state for a new input or stream.</summary>
    public void Reset()
    {
        highWaterPtsTicks = NoPts;
        lastPtsTicks = NoPts;
        lastDurationTicks = 0;
        hasBackwardSeekBelowHighWater = false;
        lastRecoveryAnchorTicks = NoPts;
        recoveryPending = false;
        recoveryMinValidPtsTicks = NoPts;
        recoveryOriginalJumpPtsTicks = NoPts;
        recoveryCount = 0;
        initialized = true;
    }

    /// <summary>Records a successful explicit seek so its first packet is exempted from discontinuity recovery.</summary>
    /// <param name="targetTicks">Requested seek timestamp in 100ns ticks.</param>
    public void OnSeek(long targetTicks)
    {
        EnsureInitialized();

        if (targetTicks != NoPts)
        {
            if (highWaterPtsTicks != NoPts)
            {
                if (targetTicks < highWaterPtsTicks)
                    hasBackwardSeekBelowHighWater = true;
                else
                    hasBackwardSeekBelowHighWater = false;

                if (targetTicks > highWaterPtsTicks)
                    highWaterPtsTicks = targetTicks;
            }
            else
            {
                highWaterPtsTicks = targetTicks;
            }
        }

        lastPtsTicks = NoPts;
        lastDurationTicks = 0;
        lastRecoveryAnchorTicks = NoPts;
        recoveryPending = false;
        recoveryMinValidPtsTicks = NoPts;
        recoveryOriginalJumpPtsTicks = NoPts;
    }

    /// <summary>
    /// Resets only the continuous-run anchor (for example after a companion video stream recovers on the same format context)
    /// without clearing <see cref="HighWaterPtsTicks"/> or <see cref="HasBackwardSeekBelowHighWater"/>.
    /// </summary>
    public void OnAnchorReset()
    {
        EnsureInitialized();
        lastPtsTicks = NoPts;
        lastDurationTicks = 0;
        recoveryPending = false;
        recoveryMinValidPtsTicks = NoPts;
        recoveryOriginalJumpPtsTicks = NoPts;
    }

    /// <summary>
    /// Synchronizes guard state after the secondary audio exact-boundary seek fails so the next packet
    /// re-anchors to the actual demuxer stream position without spurious rewind skips or retry loops.
    /// </summary>
    public void OnExactBoundarySeekFailed() => OnAnchorReset();

    /// <summary>
    /// Accepts a jumped packet after the underlying recovery seek itself failed, preventing repeated retries.
    /// </summary>
    /// <param name="packetPtsTicks">Packet timestamp in 100ns ticks.</param>
    /// <param name="durationTicks">Packet duration in 100ns ticks.</param>
    public void AcceptAfterRecoveryFailure(long packetPtsTicks, long durationTicks)
    {
        EnsureInitialized();
        recoveryPending = false;
        recoveryMinValidPtsTicks = NoPts;
        recoveryOriginalJumpPtsTicks = NoPts;

        if (packetPtsTicks != NoPts)
        {
            lastPtsTicks = packetPtsTicks;
            if (durationTicks > 0)
                lastDurationTicks = durationTicks;
            highWaterPtsTicks = highWaterPtsTicks == NoPts ? packetPtsTicks : Math.Max(highWaterPtsTicks, packetPtsTicks);
        }
    }

    /// <summary>
    /// Evaluates an incoming packet timestamp and determines whether to accept it or issue a fragment recovery seek.
    /// </summary>
    /// <param name="packetPtsTicks">Packet PTS (or DTS fallback) converted to 100ns ticks.</param>
    /// <param name="durationTicks">Packet duration converted to 100ns ticks.</param>
    /// <param name="isLive">True for live streams, which are always exempted.</param>
    /// <param name="fallbackDurationTicks">Fallback duration (in 100ns ticks) when <see cref="LastDurationTicks"/> is zero.</param>
    public DemuxerPtsDiscontinuityDecision Evaluate(
        long packetPtsTicks,
        long durationTicks,
        bool isLive,
        long fallbackDurationTicks = 40L * 10_000)
    {
        EnsureInitialized();

        if (isLive || packetPtsTicks == NoPts)
            return new(DemuxerPtsDiscontinuityAction.Accept, NoPts, NoPts, NoPts);

        if (recoveryPending && recoveryMinValidPtsTicks != NoPts && packetPtsTicks < recoveryMinValidPtsTicks)
        {
            long forwardTarget = recoveryOriginalJumpPtsTicks;
            recoveryPending = false;
            lastPtsTicks = NoPts;
            lastDurationTicks = 0;
            recoveryMinValidPtsTicks = NoPts;
            recoveryOriginalJumpPtsTicks = NoPts;
            return new(DemuxerPtsDiscontinuityAction.SkipRewoundToForward, NoPts, forwardTarget, NoPts);
        }

        if (lastPtsTicks == NoPts)
        {
            long prevHighWater = highWaterPtsTicks;
            lastPtsTicks = packetPtsTicks;
            if (durationTicks > 0)
                lastDurationTicks = durationTicks;

            highWaterPtsTicks = prevHighWater == NoPts ? packetPtsTicks : Math.Max(prevHighWater, packetPtsTicks);
            if (hasBackwardSeekBelowHighWater && prevHighWater != NoPts && packetPtsTicks >= prevHighWater)
                hasBackwardSeekBelowHighWater = false;

            recoveryPending = false;
            recoveryMinValidPtsTicks = NoPts;
            recoveryOriginalJumpPtsTicks = NoPts;
            return new(DemuxerPtsDiscontinuityAction.Accept, NoPts, NoPts, NoPts);
        }

        long effectiveDur = lastDurationTicks > 0 ? lastDurationTicks : Math.Max(0, fallbackDurationTicks);
        long expectedNext = lastPtsTicks + effectiveDur;
        bool isForwardJump = packetPtsTicks > expectedNext && (packetPtsTicks - expectedNext) > ForwardJumpThresholdTicks;
        bool belowHighWater = hasBackwardSeekBelowHighWater && highWaterPtsTicks != NoPts && expectedNext < highWaterPtsTicks;
        bool advancedPastLastRecovery = !recoveryPending
            && lastRecoveryAnchorTicks != NoPts
            && lastPtsTicks >= lastRecoveryAnchorTicks
            && expectedNext > lastRecoveryAnchorTicks;
        bool alreadyAttempted = lastRecoveryAnchorTicks != NoPts
            && !advancedPastLastRecovery
            && Math.Abs(expectedNext - lastRecoveryAnchorTicks) <= SameAnchorToleranceTicks;

        if (isForwardJump && belowHighWater && !alreadyAttempted)
        {
            long recoverTarget = expectedNext + RecoveryOffsetTicks;
            if (recoverTarget >= packetPtsTicks)
                recoverTarget = expectedNext;

            long exactBoundary = lastPtsTicks + Math.Max(1, effectiveDur / 2);
            lastRecoveryAnchorTicks = expectedNext;
            recoveryPending = true;
            recoveryMinValidPtsTicks = lastPtsTicks - RewindToleranceTicks;
            recoveryOriginalJumpPtsTicks = packetPtsTicks;
            recoveryCount++;
            // Keep lastPtsTicks on the old anchor so if recovery still lands on the same high-water PTS
            // the next Evaluate call hits alreadyAttempted and stops looping.
            return new(DemuxerPtsDiscontinuityAction.RecoverSeek, expectedNext, recoverTarget, exactBoundary);
        }

        long previousHighWater = highWaterPtsTicks;
        recoveryPending = false;
        recoveryMinValidPtsTicks = NoPts;
        recoveryOriginalJumpPtsTicks = NoPts;

        if (packetPtsTicks >= lastPtsTicks)
        {
            lastPtsTicks = packetPtsTicks;
            if (durationTicks > 0)
                lastDurationTicks = durationTicks;
        }
        else if (lastPtsTicks - packetPtsTicks > ReorderToleranceTicks)
        {
            lastPtsTicks = packetPtsTicks;
            if (durationTicks > 0)
                lastDurationTicks = durationTicks;
        }
        else if (lastDurationTicks == 0 && durationTicks > 0)
        {
            lastDurationTicks = durationTicks;
        }

        highWaterPtsTicks = previousHighWater == NoPts ? lastPtsTicks : Math.Max(previousHighWater, lastPtsTicks);
        if (hasBackwardSeekBelowHighWater && previousHighWater != NoPts && lastPtsTicks >= previousHighWater && !isForwardJump)
            hasBackwardSeekBelowHighWater = false;

        return new(DemuxerPtsDiscontinuityAction.Accept, expectedNext, NoPts, NoPts);
    }

    void EnsureInitialized()
    {
        if (!initialized)
            Reset();
    }
}
