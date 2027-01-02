using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaRemuxer;

namespace FlyleafLib.MediaFramework.MediaDecoder;

/* TODO
 *
 * Sample Rate Pre-Convert (Output)
 * Change to fixed 48KHz and let ffmpeg filters do the convert if required (xaudio2 might cause latency while doing it)
 *
 * Circular Buffer
 * - Safe re-allocation and check also actual frames in queue (as now during draining we can overwrite them)
 * - Locking with Audio.AddSamples during re-allocation and re-write old data to the new buffer and update the pointers in queue
 *
 * Filters
 * - Note: Performance issue (for seek/speed change). We can't drain the buffersrc and re-use the filtergraph without re-initializing it, is not supported
 * - Check if av_buffersrc_get_nb_failed_requests required
 * - Add Config for filter threads?
 * - Review Access Violation issue with dynaudnorm/loudnorm filters in combination with atempo (when changing speed to fast?)
 * - Use multiple atempo for better quality (for < 0.5 and > 2, use eg. 2 of sqrt(X) * sqrt(X) to achive this)
 * - Review locks / recode RunInternal to be able to continue from where it stopped (eg. ProcessFilter)
 *
 * Custom Frames Queue to notify when the queue is not full anymore (to avoid thread sleep which can cause delays)
 * Support more output formats/channels/sampleRates (and currently output to 32-bit, sample rate to 48Khz and not the same as input? - should calculate possible delays)
 */

public unsafe partial class AudioDecoder : DecoderBase
{
    // Runtime timestamp adjustment in ticks; also used by standalone decoder sessions.
    internal long Delay;

    // Sink's Format (after Decoder + Filter)
    public AVChannelLayout  ChannelLayout       { get => channelLayout; private set { channelLayout = value; } }
    AVChannelLayout channelLayout;
    public string           ChannelLayoutStr    { get; private set; }
    public AVSampleFormat   SampleFormat        { get; private set; } = AVSampleFormat.None;
    public int              SampleRate          { get; private set; }
    public int              SampleBytes         { get; private set; }
    public double           SampleRateTimebase  { get; private set; } // Ticks

    public Action<AudioDecoder>
                            FormatChanged       { get; set; }

    public AudioStream      AudioStream         => (AudioStream) Stream;
    public readonly
            VideoDecoder    VideoDecoder;
    public ConcurrentQueue<AudioFrame>
                            Frames              { get; protected set; } = new();

    static readonly int     cBufTimesSize       = 4; // Extra for draining / filters (speed)
    int                     cBufTimesCur        = 1;
    byte[]                  cBuf;
    int                     cBufPos;
    int                     cBufSamples;
    int                     cBufFrames;
    internal bool           resyncWithVideoRequired;
    long                    seekTargetTime = AV_NOPTS_VALUE;

    /// <summary>Cushion subtracted from an explicit audio seek target so frames just before the seek point are preserved (100ms).</summary>
    public const long       SeekResyncCushionTicks = 100L * 10_000;

    /// <summary>
    /// Computes the timestamp floor used to discard stale audio packets or frames during post-seek resynchronization.
    /// Combines <paramref name="videoStartTime"/> and an explicit <paramref name="audioSeekTargetTime"/> minus <see cref="SeekResyncCushionTicks"/>.
    /// </summary>
    public static long ResolveResyncTargetTicks(long videoStartTime, long audioSeekTargetTime)
    {
        long effectiveAudioTarget = audioSeekTargetTime != AV_NOPTS_VALUE
            ? Math.Max(0, audioSeekTargetTime - SeekResyncCushionTicks)
            : AV_NOPTS_VALUE;

        if (videoStartTime == AV_NOPTS_VALUE)
            return effectiveAudioTarget;
        if (effectiveAudioTarget == AV_NOPTS_VALUE)
            return videoStartTime;
        return Math.Max(videoStartTime, effectiveAudioTarget);
    }

    internal void SetSeekResyncTarget(long targetTicks)
    {
        Volatile.Write(ref seekTargetTime, targetTicks >= 0 ? targetTicks : AV_NOPTS_VALUE);
        if (targetTicks >= 0)
            resyncWithVideoRequired = true;
    }

    internal void ClearSeekResyncTarget()
        => Volatile.Write(ref seekTargetTime, AV_NOPTS_VALUE);

    public AudioDecoder(Config config, int uniqueId = -1, VideoDecoder syncDecoder = null) : base(config, uniqueId)
        => VideoDecoder = syncDecoder;

    protected override bool Setup()
    {
        AVCodec* codec = string.IsNullOrEmpty(Config.Audio._Codec) ? avcodec_find_decoder(Stream.CodecID) : avcodec_find_decoder_by_name(Config.Audio._Codec);
        if (codec == null)
        {
            Log.Error($"Codec not found ({(string.IsNullOrEmpty(Config.Audio._Codec) ? Stream.CodecID : Config.Audio._Codec)})");
            return false;
        }

        if (CanDebug) Log.Debug($"Using {avcodec_get_name_str(codec->id)} codec");

        codecCtx = avcodec_alloc_context3(codec); // Pass codec to use default settings
        if (codecCtx == null)
        {
            Log.Error($"Failed to allocate context");
            return false;
        }

        int ret = avcodec_parameters_to_context(codecCtx, Stream.AVStream->codecpar);
        if (ret < 0)
        {
            Log.Error($"Failed to pass parameters to context - {FFmpegEngine.ErrorCodeToMsg(ret)} ({ret})");
            return false;
        }

        codecCtx->pkt_timebase  = Stream.AVStream->time_base;
        codecCtx->codec_id      = codec->id; // avcodec_parameters_to_context will change this we need to set Stream's Codec Id (eg we change mp2 to mp3)

        var codecOpts = Config.Audio.CodecOpt;
        AVDictionary* avopt = null;
        foreach(var optKV in codecOpts)
            _ = av_dict_set(ref avopt, optKV.Key, optKV.Value, 0);

        ret = avcodec_open2(codecCtx, null, avopt == null ? null : &avopt);
        if (ret < 0)
        {
            if (avopt != null) av_dict_free(&avopt);
            Log.Error($"Failed to open codec - {FFmpegEngine.ErrorCodeToMsg(ret)} ({ret})");
            return false;
        }

        if (avopt != null)
        {
            AVDictionaryEntry *t = null;
            while ((t = av_dict_get(avopt, "", t, DictReadFlags.IgnoreSuffix)) != null)
                Log.Debug($"Ignoring codec option {BytePtrToStringUTF8(t->key)}");

            av_dict_free(&avopt);
        }

        return true;
    }
    
    protected override void DisposeInternal()
    {
        CancelRawBackpressureWait();
        Interlocked.Increment(ref rawFlushEpoch);
        lock (lockCodecCtx)
            FreePendingRawPacket();
        recordingMaxFrames = -1;
        DisposeFrames();
        DisposeFilters();

        filledFromCodec = false;
        expectingPts    = AV_NOPTS_VALUE;
        ClearSeekResyncTarget();
        SampleFormat       = AVSampleFormat.None;
        SampleRate         = 0;
        SampleBytes        = 0;
        SampleRateTimebase = 0;
        channelLayout      = default;
        ChannelLayoutStr   = null;
        try { RawPacketFlushed?.Invoke(); } catch { }
    }
    RawAudioPacketTap rawPacketTap;
    Func<CancellationToken, bool> rawPacketBackpressureWait;

    /// <summary>Optional callback invoked before FFmpeg decodes each audio packet. Returning true bypasses software decoding.</summary>
    public RawAudioPacketTap RawPacketTap
    {
        get => Volatile.Read(ref rawPacketTap);
        set
        {
            var previous = Interlocked.Exchange(ref rawPacketTap, value);
            if (!ReferenceEquals(previous, value))
                CancelRawBackpressureWait();
        }
    }

    /// <summary>Optional backpressure wait callback invoked before acquiring lockCodecCtx when RawPacketTap is set.</summary>
    public Func<CancellationToken, bool> RawPacketBackpressureWait
    {
        get => Volatile.Read(ref rawPacketBackpressureWait);
        set
        {
            var previous = Interlocked.Exchange(ref rawPacketBackpressureWait, value);
            if (!ReferenceEquals(previous, value))
                CancelRawBackpressureWait();
        }
    }

    /// <summary>Raised when the audio decoder flushes queued packets (e.g., on seek).</summary>
    public event Action RawPacketFlushed;

    /// <summary>Raised when the audio decoder finishes draining at end-of-stream while a raw packet tap is attached.</summary>
    public event Action RawPacketEndOfStream;

    /// <summary>Determines whether <see cref="RawPacketEndOfStream"/> should be raised upon exiting the decode loop.</summary>
    public static bool ShouldRaiseRawPacketEndOfStream(Status status, bool hasRawPacketTap)
        => status == Status.Ended && hasRawPacketTap;

    readonly object lockRawBackpressure = new();
    CancellationTokenSource rawBackpressureCts;

    void CancelRawBackpressureWait()
    {
        CancellationTokenSource cts;
        lock (lockRawBackpressure)
            cts = rawBackpressureCts;
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Determines whether the decoder should enter <see cref="RawPacketBackpressureWait"/> after publishing its cancellation token.
    /// </summary>
    public static bool ShouldEnterRawBackpressureWait(Status status, bool hasRawPacketTap, bool hasBackpressureWait)
        => status == Status.QueueFull && hasRawPacketTap && hasBackpressureWait;

    protected override void OnStatusChanged(Status status)
    {
        if (status != Status.Running && status != Status.QueueFull)
            CancelRawBackpressureWait();
    }

    /// <summary>Decision after reacquiring <c>lockCodecCtx</c> following a raw-tap video resync wait.</summary>
    public enum ResyncWaitOutcome
    {
        /// <summary>Continue processing the packet with the raw packet tap.</summary>
        Proceed,

        /// <summary>Drop the packet because a flush, stop, dispose, stream close, or tap detach occurred.</summary>
        DropStaleOrStopped,

        /// <summary>Park the packet as <c>pendingRawPacket</c> while paused so resuming never loses audio.</summary>
        ParkPendingRawPacket,
    }

    /// <summary>Evaluates post-wait state for raw-tap packets without falling through into software decoding.</summary>
    public static ResyncWaitOutcome EvaluateRawTapPostWait(
        int flushEpochBefore,
        int flushEpochAfter,
        Status status,
        bool disposed,
        bool hasAudioStream,
        bool hasRawPacketTap)
    {
        if (flushEpochAfter != flushEpochBefore || disposed || !hasAudioStream || !hasRawPacketTap)
            return ResyncWaitOutcome.DropStaleOrStopped;
        if (status == Status.Stopped || status == Status.Stopping)
            return ResyncWaitOutcome.DropStaleOrStopped;
        if (status == Status.Pausing || status == Status.Paused)
            return ResyncWaitOutcome.ParkPendingRawPacket;
        return ResyncWaitOutcome.Proceed;
    }

    /// <summary>Returns whether a decoded audio frame remains valid after releasing and reacquiring <c>lockCodecCtx</c>.</summary>
    public static bool ShouldContinueDecodedFrameAfterResyncWait(
        int flushEpochBefore,
        int flushEpochAfter,
        Status status,
        bool disposed,
        bool hasAudioStream)
        => flushEpochAfter == flushEpochBefore
           && !disposed
           && hasAudioStream
           && status != Status.Stopped
           && status != Status.Stopping
           && status != Status.Pausing
           && status != Status.Paused;

    AVPacket* pendingRawPacket;
    bool hasPendingRawPacket;
    int rawFlushEpoch;

    void FreePendingRawPacket()
    {
        Volatile.Write(ref hasPendingRawPacket, false);
        if (pendingRawPacket == null)
            return;

        fixed (AVPacket** ptr = &pendingRawPacket)
        {
            av_packet_unref(*ptr);
            av_packet_free(ptr);
        }
    }

    public void DisposeFrames() => Frames = new();
    public void Flush()
    {
        CancelRawBackpressureWait();
        lock (lockActions)
            lock (lockCodecCtx)
            {
                if (Disposed)
                    return;

                if (Status == Status.Ended)
                    Status = Status.Stopped;
                else if (Status == Status.Draining)
                    Status = Status.Stopping;

                Interlocked.Increment(ref rawFlushEpoch);
                FreePendingRawPacket();
                resyncWithVideoRequired = !VideoDecoder.Disposed;
                expectingPts = AV_NOPTS_VALUE;
                DisposeFrames();
                if (codecCtx != null)
                    avcodec_flush_buffers(codecCtx);
                if (filterGraph != null)
                    SetupFilters();
            }

        try { RawPacketFlushed?.Invoke(); } catch { }
    }

    protected override void RunInternal()
    {
        int allowedErrors   = Config.Audio.MaxErrors;
        int sleepMs         = EffectiveMaxFrames > 5 && Config.Playback.MaxLatency == 0 ? 10 : 4;
        int ret;
        AVPacket *packet;

        do
        {
            // Wait until Queue not Full or Stopped
            if (Frames.Count >= EffectiveMaxFrames)
            {
                lock (lockStatus)
                    if (Status == Status.Running)
                        Status = Status.QueueFull;

                while (Frames.Count >= EffectiveMaxFrames && Status == Status.QueueFull)
                    Thread.Sleep(sleepMs);

                lock (lockStatus)
                {
                    if (Status != Status.QueueFull)
                        break;

                    Status = Status.Running;
                }
            }

            if (RawPacketTap != null && RawPacketBackpressureWait is { } waitBackpressure)
            {
                bool shouldWait = false;
                lock (lockStatus)
                {
                    if (Status == Status.Running)
                    {
                        Status = Status.QueueFull;
                        shouldWait = true;
                    }
                }

                if (shouldWait)
                {
                    bool ready = false;
                    bool cancelled = false;
                    using var waitCts = new CancellationTokenSource();
                    lock (lockRawBackpressure)
                        rawBackpressureCts = waitCts;
                    try
                    {
                        if (ShouldEnterRawBackpressureWait(Status, RawPacketTap != null, RawPacketBackpressureWait != null))
                            ready = waitBackpressure(waitCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }
                    catch (Exception ex)
                    {
                        if (CanDebug) Log.Debug($"RawPacketBackpressureWait exception: {ex.Message}");
                    }
                    finally
                    {
                        cancelled |= waitCts.IsCancellationRequested;
                        lock (lockRawBackpressure)
                            if (ReferenceEquals(rawBackpressureCts, waitCts))
                                rawBackpressureCts = null;
                    }

                    lock (lockStatus)
                    {
                        if (Status != Status.QueueFull)
                            break;

                        Status = Status.Running;
                    }

                    if (!ready && cancelled)
                        continue;
                }
            }

            // While Packets Queue Empty (Ended | Quit if Demuxer stopped | Wait until we get packets)
            if (!Volatile.Read(ref hasPendingRawPacket) && demuxer.AudioPackets.Count == 0)
            {
                CriticalArea = true;

                lock (lockStatus)
                    if (Status == Status.Running) Status = Status.QueueEmpty;

                while (demuxer.AudioPackets.Count == 0 && Status == Status.QueueEmpty)
                {
                    if (demuxer.Status == Status.Ended)
                    {
                        lock (lockStatus)
                        {
                            // TODO: let the demuxer push the draining packet
                            Log.Debug("Draining");
                            Status = Status.Draining;
                            var drainPacket = av_packet_alloc();
                            drainPacket->data = null;
                            drainPacket->size = 0;
                            demuxer.AudioPackets.Enqueue(drainPacket);
                        }

                        break;
                    }
                    else if (!demuxer.IsRunning)
                    {
                        if (CanDebug) Log.Debug($"Demuxer is not running [Demuxer Status: {demuxer.Status}]");

                        int retries = 5;

                        while (retries > 0)
                        {
                            retries--;
                            Thread.Sleep(10);
                            if (demuxer.IsRunning) break;
                        }

                        lock (demuxer.lockStatus)
                        lock (lockStatus)
                        {
                            if (demuxer.IsRunning)
                                continue;

                            if (demuxer.Status == Status.Pausing || demuxer.Status == Status.Paused)
                                Status = Status.Pausing;
                            else if (demuxer.Status != Status.Ended)
                                Status = Status.Stopping;
                            else
                                continue;
                        }

                        break;
                    }

                    Thread.Sleep(sleepMs);
                }

                lock (lockStatus)
                {
                    CriticalArea = false;
                    if (Status != Status.QueueEmpty && Status != Status.Draining) break;
                    if (Status != Status.Draining) Status = Status.Running;
                }
            }

            packet = null;
            bool replayedPending = false;
            Monitor.Enter(lockCodecCtx);
            try
            {
                if (Status == Status.Stopped)
                    continue;

                if (pendingRawPacket != null)
                {
                    packet = pendingRawPacket;
                    pendingRawPacket = null;
                    Volatile.Write(ref hasPendingRawPacket, false);
                    replayedPending = true;
                }
                else
                {
                    packet = demuxer.AudioPackets.Dequeue();
                }
                if (packet == null)
                    continue;

                // Never fall through into avcodec_send_packet for a packet parked for RawPacketTap if the tap was detached.
                if (replayedPending && RawPacketTap == null)
                    continue;

                if (isRecording && !replayedPending)
                {
                    if (!recGotKeyframe && VideoDecoder.StartRecordTime != AV_NOPTS_VALUE && (long)(packet->pts * AudioStream.Timebase) - demuxer.StartTime > VideoDecoder.StartRecordTime)
                        recGotKeyframe = true;

                    if (recGotKeyframe)
                        curRecorder.Write(av_packet_clone(packet), !OnVideoDemuxer);
                }

                if (RawPacketTap != null && packet->data != null && packet->size > 0)
                {
                    if (resyncWithVideoRequired)
                    {
                        long explicitTarget = Volatile.Read(ref seekTargetTime);
                        int flushEpochBeforeWait = Volatile.Read(ref rawFlushEpoch);
                        if (explicitTarget == AV_NOPTS_VALUE)
                        {
                            Monitor.Exit(lockCodecCtx);
                            while (Status == Status.Running && VideoDecoder.StartTime == AV_NOPTS_VALUE && VideoDecoder.IsRunning && resyncWithVideoRequired && Volatile.Read(ref seekTargetTime) == AV_NOPTS_VALUE && RawPacketTap != null)
                                Thread.Sleep(10);
                            Monitor.Enter(lockCodecCtx);
                        }

                        var postWaitOutcome = EvaluateRawTapPostWait(
                            flushEpochBeforeWait,
                            Volatile.Read(ref rawFlushEpoch),
                            Status,
                            Disposed,
                            AudioStream != null,
                            RawPacketTap != null);

                        if (postWaitOutcome == ResyncWaitOutcome.DropStaleOrStopped)
                            continue;

                        // Keep the dequeued raw packet across transient pauses so resuming never drops audio.
                        if (postWaitOutcome == ResyncWaitOutcome.ParkPendingRawPacket)
                        {
                            FreePendingRawPacket();
                            pendingRawPacket = packet;
                            Volatile.Write(ref hasPendingRawPacket, true);
                            packet = null;
                            continue;
                        }

                        long syncFloor = ResolveResyncTargetTicks(VideoDecoder.StartTime, Volatile.Read(ref seekTargetTime));
                        if (resyncWithVideoRequired && syncFloor != AV_NOPTS_VALUE)
                        {
                            long syncRawTs = packet->pts != AV_NOPTS_VALUE ? packet->pts : packet->dts;
                            if (syncRawTs != AV_NOPTS_VALUE && AudioStream != null)
                            {
                                long endTs = (long)((syncRawTs + Math.Max(0, packet->duration)) * AudioStream.Timebase) - demuxer.StartTime + Delay;
                                if (endTs < syncFloor)
                                {
                                    if (CanTrace) Log.Trace($"Drops raw packet {TicksToTime(endTs)} (< target: {TicksToTime(syncFloor)})");
                                    av_packet_unref(packet);
                                    av_packet_free(&packet);
                                    continue;
                                }
                                resyncWithVideoRequired = false;
                                ClearSeekResyncTarget();
                            }
                        }
                    }

                    if (RawPacketTap is not { } tap)
                        continue;

                    {
                        var copied = new byte[packet->size];
                        new ReadOnlySpan<byte>(packet->data, packet->size).CopyTo(copied);
                        long rawTs = packet->pts != AV_NOPTS_VALUE ? packet->pts : packet->dts;
                        long tsTicks = rawTs != AV_NOPTS_VALUE && AudioStream != null
                            ? (long)(rawTs * AudioStream.Timebase) - demuxer.StartTime
                            : AV_NOPTS_VALUE;
                        int tbNum = AudioStream?.AVStream != null ? AudioStream.AVStream->time_base.Num : 1;
                        int tbDen = AudioStream?.AVStream != null ? AudioStream.AVStream->time_base.Den : 1000;
                        var rawPacket = new RawAudioPacket(
                            copied,
                            packet->pts,
                            packet->dts,
                            packet->duration,
                            tsTicks,
                            tbNum,
                            tbDen,
                            AudioStream?.CodecID ?? AVCodecID.None,
                            AudioStream?.SampleRate ?? 0,
                            AudioStream?.Channels ?? 0);

                        if (tap(in rawPacket))
                        {
                            av_packet_unref(packet);
                            av_packet_free(&packet);
                            continue;
                        }
                    }
                }

                ret = avcodec_send_packet(codecCtx, packet);
                av_packet_unref(packet);
                av_packet_free(&packet);

                if (ret != 0 && ret != AVERROR(EAGAIN))
                {
                    if (ret == AVERROR_EOF)
                    {
                        Status = Status.Ended;
                        break;
                    }
                    else
                    {
                        allowedErrors--;
                        if (CanWarn) Log.Warn($"{FFmpegEngine.ErrorCodeToMsg(ret)} ({ret})");

                        if (allowedErrors == 0) { Log.Error("Too many errors!"); Status = Status.Stopping; break; }

                        continue;
                    }
                }

                while (true)
                {
                    ret = avcodec_receive_frame(codecCtx, frame);
                    if (ret != 0)
                    {
                        av_frame_unref(frame);

                        if (ret == AVERROR_EOF && filterGraph != null)
                        {
                            lock (lockSpeed)
                            {
                                DrainFilters();
                                Status = Status.Ended;
                            }
                        }

                        break;
                    }

                    if (frame->best_effort_timestamp != AV_NOPTS_VALUE)
                        frame->pts = frame->best_effort_timestamp;
                    else if (frame->pts == AV_NOPTS_VALUE)
                    {
                        if (expectingPts == AV_NOPTS_VALUE)
                        {
                            av_frame_unref(frame);
                            continue;
                        }

                        frame->pts = expectingPts;
                    }

                    codecChanged = AudioStream.SampleFormat != codecCtx->sample_fmt || AudioStream.SampleRate != codecCtx->sample_rate || AudioStream.ChannelLayout.u.mask != codecCtx->ch_layout.u.mask;

                    if (!filledFromCodec || codecChanged)
                    {
                        if (codecChanged && filledFromCodec)
                        {
                            Log.Warn($"Codec changed {AudioStream.SampleRate / 1000:g} kHz / {AudioStream.ChannelLayoutStr} / {AudioStream.SampleFormat.ToString().ToLower()} => {codecCtx->sample_rate / 1000:g} kHz / {GetChannelLayoutStr(codecCtx->ch_layout)} / {codecCtx->sample_fmt.ToString().ToLower()}");
                            DisposeFrames();    // as we reset XAudio we need to avoid feeding those
                        }

                        DisposeFilters();

                        filledFromCodec         = true;
                        AudioStream.Refresh(this, frame);
                        codecChanged            = false;
                        resyncWithVideoRequired = !VideoDecoder.Disposed;
                        streamSampleRateTimebase= new() { Num = 1, Den = codecCtx->sample_rate};
                        gapOffsetTb             = av_rescale_q((long)TimeSpan.FromMilliseconds(40).TotalMicroseconds, TIME_BASE_Q, AudioStream.AVStream->time_base);

                        lock (lockSpeed)
                            ret = SetupFilters();

                        CodecChanged?.Invoke(this);

                        if (ret != 0)
                        {
                            Status = Status.Stopping;
                            av_frame_unref(frame);
                            break;
                        }
                    }

                    if (resyncWithVideoRequired)
                    {
                        long explicitTarget = Volatile.Read(ref seekTargetTime);
                        int flushEpochBeforeWait = Volatile.Read(ref rawFlushEpoch);
                        if (explicitTarget == AV_NOPTS_VALUE)
                        {
                            Monitor.Exit(lockCodecCtx);
                            // TODO: in case of long distance will spin (CPU issue), possible reseek?
                            while (Status == Status.Running && VideoDecoder.StartTime == AV_NOPTS_VALUE && VideoDecoder.IsRunning && resyncWithVideoRequired && Volatile.Read(ref seekTargetTime) == AV_NOPTS_VALUE)
                                Thread.Sleep(10);
                            Monitor.Enter(lockCodecCtx);
                        }

                        if (!ShouldContinueDecodedFrameAfterResyncWait(
                                flushEpochBeforeWait,
                                Volatile.Read(ref rawFlushEpoch),
                                Status,
                                Disposed,
                                AudioStream != null))
                        {
                            av_frame_unref(frame);
                            break;
                        }

                        long syncFloor = ResolveResyncTargetTicks(VideoDecoder.StartTime, Volatile.Read(ref seekTargetTime));
                        long ts = (long)((frame->pts + frame->duration) * AudioStream.Timebase) - demuxer.StartTime + Delay;

                        if (syncFloor != AV_NOPTS_VALUE && ts < syncFloor)
                        {
                            if (CanTrace) Log.Trace($"Drops {TicksToTime(ts)} (< target: {TicksToTime(syncFloor)})");
                            av_frame_unref(frame);
                            continue;
                        }
                        else
                        {
                            resyncWithVideoRequired = false;
                            ClearSeekResyncTarget();
                        }
                    }

                    lock (lockSpeed)
                        ProcessFilters();

                    av_frame_unref(frame);
                }
            } catch (Exception ex)
            {
                Log.Debug(ex.ToString());
            } finally
            {
                if (packet != null)
                {
                    av_packet_unref(packet);
                    av_packet_free(&packet);
                }
                Monitor.Exit(lockCodecCtx);
            }
        } while (Status == Status.Running);

        if (isRecording) { StopRecording(); recCompleted(MediaType.Audio); }

        if (Status == Status.Draining) Status = Status.Ended;

        if (ShouldRaiseRawPacketEndOfStream(Status, RawPacketTap != null))
        {
            try { RawPacketEndOfStream?.Invoke(); } catch { }
        }
    }
    
    Queue<byte[]> cBufHistory = [];
    private void AllocateCircularBuffer(int samples, int maxFrames)
    {
        /* TBR
        * 1. If we change to different in/out sample rates we need to calculate delay
        * 2. By destorying the cBuf can create critical issues while the audio decoder reads the data? (add lock) | we need to copy the lost data and change the pointers
        * 3. cBufTimesSize cause filters can pass the limit when we need to use lockSpeed
        */

        samples     = Math.Max(10000, samples); // 10K samples to ensure that currently we will not re-allocate?
        int size    = maxFrames * samples * SampleBytes * cBufTimesSize;
        
        if (cBuf != null)
        {
            if (CanDebug) Log.Debug($"Re-allocating circular buffer ({samples} > {cBufSamples}) with {size}bytes");

            cBufHistory.Enqueue(cBuf);
            if (cBufHistory.Count > 3)
                cBufHistory.Dequeue();
        }
        
        cBuf        = new byte[size];
        cBufPos     = 0;
        cBufSamples = samples;
        cBufFrames  = maxFrames;

    }

    #region Recording
    internal Action<MediaType>
            recCompleted;
    Remuxer curRecorder;
    bool    recGotKeyframe;
    internal bool isRecording;
    volatile int recordingMaxFrames = -1;

    internal int EffectiveMaxFrames
    {
        get
        {
            int limit = recordingMaxFrames;
            return limit == -1 ? Config.Audio.MaxFrames : limit;
        }
    }

    internal void StartRecording(Remuxer remuxer, int maxFrames)
    {
        if (Disposed || isRecording) return;

        curRecorder        = remuxer;
        recordingMaxFrames = maxFrames;
        isRecording        = true;
        recGotKeyframe  = VideoDecoder.Disposed || VideoDecoder.Stream == null;
    }
    internal void StopRecording()
    {
        isRecording = false;
        recordingMaxFrames = -1;
    }
    #endregion
}
