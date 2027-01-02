using Vortice.Direct3D11;

using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaFrame;

namespace FlyleafLib.MediaPlayer;

unsafe partial class Player
{
    const int MAX_DEQUEUE_RETRIES = 20; // (Ms) Tries to avoid re-buffering by waiting the decoder to catch up
    readonly object lockScreamerVASDAudio = new();
    volatile bool isScreamerVASDAudio;
    volatile bool stopScreamerVASDAudio;
    int screamerVASDAudioGen;

    volatile bool videoHotSwitchPending;
    volatile bool videoHotSwitchCommitted;
    readonly ManualResetEventSlim videoHotSwitchAck = new(false);
    readonly ManualResetEventSlim videoHotSwitchDone = new(true);

    bool HandleVideoHotSwitchBarrier(ref VideoFrame currentFrame, ref bool secondFieldFlag)
    {
        if (!videoHotSwitchPending)
            return false;

        // Release the old frame reference without clearing the swap chain, starting RenderIdleLoop,
        // stopping ScreamerVASDAudio, or mutating the active master clock.
        currentFrame = null;
        secondFieldFlag = false;
        videoHotSwitchAck.Set();
        videoHotSwitchDone.Wait();

        if (status != Status.Playing)
            return true;

        bool wasCommitted = videoHotSwitchCommitted;
        videoHotSwitchCommitted = false;

        int retries = wasCommitted ? 100 : 10;
        while (!vFrames.TryDequeue(out currentFrame) && retries-- > 0)
        {
            if (status != Status.Playing || !seeks.IsEmpty || decoderHasEnded)
                break;
            Thread.Sleep(2);
        }

        if (currentFrame != null && Renderer.RenderPlay(currentFrame, false))
            return true;

        if (currentFrame != null)
        {
            framesFailed++;
            currentFrame = null;
        }
        if (status == Status.Playing)
            requiresBuffering = true;
        return true;
    }

    /// <summary>Maximum milliseconds to wait for <c>ScreamerVASDAudio</c> to stop before aborting the wait.</summary>
    public const int StopAudioScreamerTimeoutMs = 2_000;

    /// <summary>Waits for the audio screamer loop flag to clear within a bounded timeout.</summary>
    public static bool WaitForAudioScreamerStop(
        Func<bool> isRunning,
        Func<long> nowMsProvider,
        Action<int> sleep,
        int timeoutMs = StopAudioScreamerTimeoutMs)
    {
        if (!isRunning())
            return true;

        long deadlineMs = nowMsProvider() + Math.Max(0, timeoutMs);
        while (isRunning())
        {
            if (nowMsProvider() >= deadlineMs)
                return false;
            sleep(2);
        }

        return true;
    }

    /// <summary>Returns whether the active audio stream belongs to a live demuxer.</summary>
    public static bool IsAudioStreamLive(bool onVideoDemuxer, bool videoDemuxerLive, bool audioDemuxerLive)
        => onVideoDemuxer ? videoDemuxerLive : audioDemuxerLive;
    volatile IExternalAudioClock externalAudioClock;
    volatile Func<long, bool> externalClockResyncHandler;
    long startTicks, lastSpeedChangeTicks;

    /// <summary>
    /// Optional external audio master clock (e.g., WinRT Dolby Atmos or WASAPI Exclusive IEC 61937 passthrough).
    /// When active, ScreamerVASD skips internal XAudio2 playback and synchronizes video frames against this clock.
    /// Clearing an active external clock safely wakes native audio playback when Flyleaf is playing.
    /// </summary>
    public IExternalAudioClock ExternalAudioClock
    {
        get => externalAudioClock;
        set
        {
            var prev = Interlocked.Exchange(ref externalAudioClock, value);
            if (prev != null && value == null && !IsDisposed)
                EnsureNativeAudioStarted();
        }
    }

    /// <summary>
    /// Optional callback invoked when video PTS and an active external audio clock diverge beyond
    /// <see cref="ExternalClockResyncGuard.DesyncThresholdMs"/>. Returns true if the host initiated resync.
    /// </summary>
    public Func<long, bool> ExternalClockResyncHandler
    {
        get => externalClockResyncHandler;
        set => externalClockResyncHandler = value;
    }

    /// <summary>Action returned by <see cref="ExternalClockResyncGuard"/>.</summary>
    public enum ExternalClockResyncAction
    {
        None,
        RequestResync,
        WaitForResync,
    }

    /// <summary>
    /// Rate-limited, retry-bounded resync guard preventing ScreamerVASD from stalling frame presentation
    /// or dropping seconds of decoded video when an external audio clock diverges from video PTS.
    /// </summary>
    public struct ExternalClockResyncGuard
    {
        public const int DesyncThresholdMs = 2_500;
        public const int ConvergedThresholdMs = 500;
        public const long CooldownTicks = 1_500L * 10_000;
        public const int MaxAttempts = 3;

        private int _attempts;
        private long _lastAttemptTicks;
        private bool _hasAttempt;

        public readonly int Attempts => _attempts;

        public void Reset()
        {
            _attempts = 0;
            _lastAttemptTicks = 0;
            _hasAttempt = false;
        }

        public ExternalClockResyncAction Evaluate(int vDistanceMs, long nowTicks, bool handlerAvailable)
        {
            int absMs = vDistanceMs == int.MinValue ? int.MaxValue : Math.Abs(vDistanceMs);
            if (absMs <= ConvergedThresholdMs)
            {
                Reset();
                return ExternalClockResyncAction.None;
            }

            if (!handlerAvailable || absMs <= DesyncThresholdMs)
                return ExternalClockResyncAction.None;

            if (_hasAttempt && nowTicks - _lastAttemptTicks < CooldownTicks)
                return ExternalClockResyncAction.WaitForResync;

            if (_attempts >= MaxAttempts)
                return ExternalClockResyncAction.None;

            _attempts++;
            _lastAttemptTicks = nowTicks;
            _hasAttempt = true;
            return ExternalClockResyncAction.RequestResync;
        }

        public void DeferPendingAttempt(long nowTicks)
        {
            if (_attempts > 0)
                _attempts--;
            _hasAttempt = true;
            _lastAttemptTicks = nowTicks;
        }
    }

    /// <summary>Action returned by <see cref="AudioGapRebufferGuard"/>.</summary>
    public enum AudioGapAction
    {
        None,
        RebufferWithResync,
        SuppressAudio,
    }

    /// <summary>
    /// Rate-limited, retry-bounded guard preventing ScreamerVASDAudio large timestamp gaps
    /// from forcing ScreamerVASD into an infinite requiresBuffering loop (silent fast-forward).
    /// </summary>
    public struct AudioGapRebufferGuard
    {
        public const int MaxResyncAttempts = 2;
        public const long CooldownTicks = 1_500L * 10_000;

        private int _attempts;
        private long _lastAttemptTicks;
        private bool _hasAttempt;

        public readonly int Attempts => _attempts;

        public void Reset()
        {
            _attempts = 0;
            _lastAttemptTicks = 0;
            _hasAttempt = false;
        }

        public AudioGapAction EvaluateLargeGap(long nowTicks)
        {
            if (_hasAttempt && nowTicks - _lastAttemptTicks < CooldownTicks)
                return AudioGapAction.SuppressAudio;

            if (_attempts >= MaxResyncAttempts)
                return AudioGapAction.SuppressAudio;

            _attempts++;
            _lastAttemptTicks = nowTicks;
            _hasAttempt = true;
            return AudioGapAction.RebufferWithResync;
        }
    }

    readonly object audioGapGuardLock = new();
    AudioGapRebufferGuard audioGapGuard;

    void ResetAudioGapGuard()
    {
        lock (audioGapGuardLock)
            audioGapGuard.Reset();
    }

    AudioGapAction EvaluateAudioGap(long nowMonoTicks, out int attempts)
    {
        lock (audioGapGuardLock)
        {
            var action = audioGapGuard.EvaluateLargeGap(nowMonoTicks);
            attempts = audioGapGuard.Attempts;
            return action;
        }
    }

    /// <summary>Whether an external audio backend currently owns playback synchronization.</summary>
    public bool ExternalAudioActive => ExternalAudioClock is { IsActive: true };

    /// <summary>
    /// Computes elapsed ticks since <paramref name="startTicks"/> scaled by <paramref name="speed"/>.
    /// Uses <paramref name="externalClock"/> when active; otherwise falls back to Stopwatch ticks.
    /// </summary>
    public static long ComputeElapsedTicks(
        long swElapsedTicks,
        double swFreqToTicks,
        IExternalAudioClock externalClock,
        long startTicks,
        double speed)
    {
        double effSpeed = speed > 0 ? speed : 1.0;
        if (externalClock is { IsActive: true })
            return (long)((externalClock.GetPositionTicks() - startTicks) / effSpeed);

        return (long)(swElapsedTicks * swFreqToTicks);
    }

    /// <summary>
    /// Re-anchors <paramref name="startTicks"/> from <paramref name="externalClock"/> when active and discontinuous,
    /// clearing <see cref="IExternalAudioClock.IsDiscontinuous"/> once consumed.
    /// </summary>
    public static bool TryReanchorExternalClock(
        IExternalAudioClock externalClock,
        long fallbackFrameTicks,
        ref long startTicks)
    {
        if (externalClock is not { IsActive: true, IsDiscontinuous: true })
            return false;

        long extPos = externalClock.GetPositionTicks();
        startTicks = extPos >= 0 ? extPos : Math.Max(0, fallbackFrameTicks);
        externalClock.IsDiscontinuous = false;
        return true;
    }

    /// <summary>
    /// Computes signed presentation distance in milliseconds between a video frame and the active master clock.
    /// </summary>
    public static int ComputeVideoDistanceMs(
        long frameTimestampTicks,
        long startTicks,
        long elapsedTicks,
        double speed)
    {
        double effSpeed = speed > 0 ? speed : 1.0;
        return (int)((((frameTimestampTicks - startTicks) / effSpeed) - elapsedTicks) / 10_000);
    }

    /// <summary>
    /// Invokes <paramref name="handler"/> for an external clock resync attempt. Returning <c>false</c> defers the
    /// attempt without consuming the retry budget, whereas throwing an exception keeps the attempt counted so
    /// repeated faults stop at <see cref="ExternalClockResyncGuard.MaxAttempts"/>.
    /// </summary>
    public static bool TryInvokeExternalClockResyncHandler(
        Func<long, bool> handler,
        long timestampTicks,
        ref ExternalClockResyncGuard guard,
        long nowMonoTicks,
        out bool threw,
        out Exception error)
    {
        threw = false;
        error = null;
        bool accepted = false;
        try
        {
            accepted = handler(timestampTicks);
        }
        catch (Exception ex)
        {
            threw = true;
            error = ex;
            return false;
        }

        if (!accepted)
            guard.DeferPendingAttempt(nowMonoTicks);

        return accepted;
    }

    /// <summary>
    /// Returns true when the latest external-clock activation state differs from the previously active master clock mode.
    /// </summary>
    public static bool ShouldTransitionMasterClock(bool latestIsExternal, bool wasExternalAudio)
        => latestIsExternal != wasExternalAudio;

    /// <summary>
    /// Returns true when lagging video should re-enter BufferVASD instead of dropping frames to catch up.
    /// When an external audio master clock is active, never bounce into BufferVASD (which does not seek forward).
    /// </summary>
    public static bool ShouldRebufferOnLateVideo(int vDistanceMs, bool isExternalClockActive)
        => vDistanceMs < -50 && !isExternalClockActive;

    /// <summary>
    /// Avoids immediately re-entering BufferVASD on minor late frames right after buffering completed,
    /// preventing rapid rebuffer/fast-forward loops while still recovering from catastrophic stalls.
    /// </summary>
    public static bool ShouldRebufferOnLateVideoAfterBuffer(int vDistanceMs, bool isExternalClockActive, long msSinceLastBufferCompleted)
    {
        if (isExternalClockActive)
            return false;

        if (msSinceLastBufferCompleted >= 0 && msSinceLastBufferCompleted < 500 && vDistanceMs > -2_000)
            return false;

        return ShouldRebufferOnLateVideo(vDistanceMs, false);
    }

    /// <summary>
    /// Returns true when switching between native XAudio2 and an external audio clock requires a full rebuffer.
    /// When a video frame is already ready, transition the master clock seamlessly in place without rebuffering.
    /// </summary>
    public static bool ShouldRebufferOnClockTransition(bool hasVideoFrame)
        => !hasVideoFrame;

    /// <summary>
    /// Returns true when video leading the clock beyond 2 seconds should re-enter BufferVASD.
    /// When an external audio master clock is active, keep waiting so the external clock can catch up naturally.
    /// </summary>
    public static bool ShouldRebufferOnEarlyVideo(int vDistanceMs, bool isExternalClockActive)
        => vDistanceMs > 2_000 && !isExternalClockActive;

    bool BufferVASD(SeekData dragSeek)
    {
        /* [Requires recoding]
         * We have three different statuses during A/V opening: Closed/Failed, Opening, Opened (Opened means filled from codec / valid format after 'analyze')
         *  we currently use isOpened only (as two statuses)
         */

        bool gotAudio       = !Audio.IsOpenedRealtime || !Audio.Enabled || ExternalAudioActive || Config.Playback.MaxLatency != 0;
        bool gotVideo       = false;
        bool shouldStop     = false;
        bool showOneFrame   = true;
        bool audioResyncTried = false;
        int  audioRetries   = 4;
        int  loops          = 0;

        if (CanTrace) Log.Trace("Buffering");

        while (isVideoSwitch && IsPlaying) Thread.Sleep(10);

        VideoDemuxer.Start();
        VideoDecoder.Start();

        if (Audio.IsOpenedRealtime && Audio.Enabled)
        {
            if (AudioDecoder.OnVideoDemuxer)
                AudioDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                AudioDemuxer.Start();
                AudioDecoder.Start();
            }
        }

        if (Subtitles.isOpened && Subtitles.Enabled && !SubtitlesDecoder.HasLyrics)
        {
            lock (lockSubtitles)
            if (SubtitlesDecoder.OnVideoDemuxer)
                SubtitlesDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                SubtitlesDemuxer.Start();
                SubtitlesDecoder.Start();
            }
        }

        if (Data.isOpened && Data.Enabled)
        {
            if (DataDecoder.OnVideoDemuxer)
                DataDecoder.Start();
            else if (!decoder.RequiresResync)
            {
                DataDemuxer.Start();
                DataDecoder.Start();
            }
        }

        vFrame = null; aFrame = null; dFrame = null;

        if (Config.Playback.MaxLatency != 0)
        {
            lastSpeedChangeTicks = DateTime.UtcNow.Ticks;
            showOneFrame = false;
            speed = AudioDecoder.Speed = VideoDecoder.Speed = 1;
        }

        do
        {
            if (videoHotSwitchPending)
                return false;

            loops++;

            // A committed position or an interrupting seek can preempt the drag frame.
            if (dragSeek != null && !seeks.IsEmpty && IsSeekInterrupted(dragSeek))
                return false;

            if (showOneFrame && vFrames.Current != null)
            {
                ShowOneFrame();
                showOneFrame = false;
            }

            // Give the first frame a few iterations before moving to the next drag position.
            if ((!showOneFrame || loops > 8) && !seeks.IsEmpty)
                return false;

            if (!gotVideo && !showOneFrame && vFrames.TryDequeue(out vFrame))
                gotVideo = true;

            if (!gotAudio && (!Audio.IsOpenedRealtime || !Audio.Enabled || ExternalAudioActive))
                gotAudio = true;

            if (!gotAudio && aFrame == null && !AudioDecoder.Frames.IsEmpty)
                AudioDecoder.Frames.TryDequeue(out aFrame);

            if (gotVideo)
            {
                if (decoder.RequiresResync)
                {
                    decoder.Resync(vFrame.Timestamp);
                    aFrame = null;
                    audioResyncTried = true;
                }

                if (!gotAudio && aFrame != null && Audio.IsOpenedRealtime) // Could be closed from invalid sample rate
                {   // TODO: Peek last frame and even packets (during Ads we might get a lot of early/late invalida packets)
                    long aDeviceDelay = Audio.GetDeviceDelay();
                    const long LARGE_AUDIO_ALIGN_TICKS = 5_000L * 10_000;
                    long audioDelta = aFrame.Timestamp - aDeviceDelay - vFrame.Timestamp;

                    if (vFrame.Timestamp <= duration && Math.Abs(audioDelta) > LARGE_AUDIO_ALIGN_TICKS)
                    {
                        AudioDecoder.Frames.Clear();
                        aFrame = null;
                        if (!audioResyncTried && !AudioDecoder.OnVideoDemuxer)
                        {
                            if (CanWarn) Log.Warn($"[A] Buffer align gap ({TicksToTimeMini(audioDelta)}), resyncing audio to {TicksToTimeMini(vFrame.Timestamp)}");
                            decoder.Resync(vFrame.Timestamp);
                            audioResyncTried = true;
                            continue;
                        }

                        if (CanWarn) Log.Warn($"[A] Buffer align gap persists ({TicksToTimeMini(audioDelta)}), proceeding without blocking video");
                        gotAudio = true;
                    }
                    else
                    {
                        for (int i = 0; i < Math.Min(20, AudioDecoder.Frames.Count); i++)
                        {
                            if (aFrame == null
                                || aFrame.Timestamp - aDeviceDelay > vFrame.Timestamp
                                || vFrame.Timestamp > duration)
                            {
                                gotAudio = true;
                                break;
                            }

                            if (CanTrace) Log.Trace($"Drop aFrame {TicksToTimeMini(aFrame.Timestamp)}");
                            AudioDecoder.Frames.TryDequeue(out aFrame);
                        }

                        // Avoid infinite loop in case of all audio timestamps wrong
                        if (!gotAudio)
                        {
                            audioRetries--;

                            if (audioRetries < 1)
                            {
                                gotAudio = true;
                                aFrame = null;
                                Log.Warn($"Audio Exhausted 1");
                            }
                        }
                    }
                }
            }

            if (!IsPlaying || decoderHasEnded)
                shouldStop = true;
            else
            {
                if (!VideoDecoder.IsRunning && !isVideoSwitch)
                {
                    Log.Warn("Video Exhausted");
                    shouldStop= true;
                }

                if (gotVideo && !gotAudio && audioRetries > 0 && (!AudioDecoder.IsRunning || AudioDecoder.Demuxer.Status == MediaFramework.Status.QueueFull))
                {
                    if (CanWarn) Log.Warn($"Audio Exhausted 2 | {audioRetries}");

                    audioRetries--;

                    if (audioRetries < 1)
                        gotAudio  = true;
                }
            }

            Thread.Sleep(10);

        } while (!shouldStop && (!gotVideo || !gotAudio));

        if (shouldStop && !(decoderHasEnded && IsPlaying && vFrame != null))
        {
            Log.Info("Stopped");
            return false;
        }

        if (vFrame == null)
        {
            Log.Error("No Frames!");
            return false;
        }

        // Negative Buffer Duration during codec change (we don't dipose the cached frames or we receive them later) *skip waiting for now
        var bufDuration = GetBufferedDuration();
        if (bufDuration >= 0)
            while (seeks.IsEmpty && bufDuration < Config.Playback.MinBufferDuration && status == Status.Playing && VideoDemuxer.IsRunning && VideoDemuxer.Status != MediaFramework.Status.QueueFull)
            {
                Thread.Sleep(20);
                bufDuration = GetBufferedDuration();
                if (bufDuration < 0)
                    break;
            }

        if (!seeks.IsEmpty)
            return false;

        decoder.OpenedPlugin.OnBufferingCompleted();

        return true;
    }
    void ScreamerVASD(out DemuxReadFailure seekReadFailure)
    {
        /* [TODO]
         * SecondField goes to Renderer
         * isVideoSwitch should be removed as we use requiresBuffering all time for that?*
         * Warm up to avoid initial drop frames and get accurate FrameStatistics / refresh rate sync with monitor (cpu-gpu sync, possible with Dwm?)
         * We actually need +1 extra frame not for renderer but for the time that we TryDequeue 1 frame and at the same time we keep the LastFrame for the renderer
         *  If we swap it directly we will not need this anymore (however this could cause losing the LastFrame if the new one is corrupted/failed etc.)
         *  We could also get rid of vFrame (use only LastFrame) and no bother disposing it just keep the timestamp from renderframe until present
         */

        seekReadFailure = null;
        bool secondField = false; // To be transfered in renderer
        int dequeueRetries;
        int vDistanceMs, dDistanceMs;
        long elapsedTicks;
        bool refreshed = false;
        bool wasExternalAudio = false;
        long lastBufferCompletedMonoMs = -1;
        ExternalClockResyncGuard resyncGuard = default;
        ResetAudioGapGuard();
        SeekData seekData;
        List<SubtitlesFrame> textCues = [];

        try
        {
            while (status == Status.Playing)
            {
                SeekData dragSeek = null;
                // Seeks and then requiresBuffering.
                lock (seeks)
                    seeks.TryPop(out seekData);

                if (seekData != null)
                {
                    SeekStarted?.Invoke(this, seekData.ms);
                    Renderer.RenderIdleStart();
                    requiresBuffering = true;
                    ResetFrameStats();

                    if (sFramePrev != null || Subtitles.HasTextCues)
                    {
                        sFramePrev = null;
                        Renderer.SubsDispose();
                        Subtitles.ClearSubsText();
                    }

                    int seekResult = -1;
                    DemuxReadFailure readFailure = null;
                    try
                    {
                        lock (stepSeekLock)
                        {
                            decoder.PauseDecoders(); // Avoid packets between seek and frame retrieval.
                            StopScreamerVASDAudio();
                            ResetAudioGapGuard();
                            seekResult = ExecuteSeek(seekData, token =>
                            {
                                int seekTargetMs = seekData.accurate
                                    ? ResolveAccurateSeekDemuxTargetMs(seekData.ms, VideoDemuxer?.Name)
                                    : seekData.ms;
                                int result = decoder.Seek(seekTargetMs,
                                    seekData.forward, token, !seekData.accurate, out readFailure);
                                return result >= 0 && seekData.accurate
                                    ? decoder.GetVideoFrame(seekData.ms * (long)10000, token, out readFailure)
                                    : result;
                            });
                        }
                    }
                    finally { NotifySeekResult(seekResult >= 0 ? seekData.ms : -1, seekData); }

                    if (!IsPlaying)
                        break;
                    if (seekResult >= 0 && seekData.ShowDragFrame)
                        dragSeek = seekData;
                    if (!seeks.IsEmpty && (dragSeek == null || IsSeekInterrupted(dragSeek)))
                        continue;

                    if (seekResult < 0 && !IsSeekCancelled(seekData))
                    {
                        if (readFailure != null)
                        {
                            seekReadFailure = readFailure;
                            break;
                        }

                        if (CanWarn && seekResult != AVERROR_EOF)
                            Log.Warn("[V] Seek Failed");
                    }
                }

                if (videoHotSwitchPending && HandleVideoHotSwitchBarrier(ref vFrame, ref secondField))
                    continue;

                // Ensures we have rendered vFrame ready for present (startTicks/sw)
                if (requiresBuffering)
                {
                    Renderer.RenderIdleStart();

                    if (Stats && framesDisplayedDwmEnd > 0)
                    {
                        framesDisplayedDwmEnd   = Renderer.SwapChain.GetFrameStatistics().PresentCount - framesDisplayedDwmStart;
                        framesDisplayedDwm     += framesDisplayedDwmEnd;
                    }

                    if (VideoDemuxer.ReadFailure?.TimedOut == true)
                        break;

                    secondField = false;

                    OnBufferingStarted();
                    StopScreamerVASDAudio();
                    BufferVASD(dragSeek);

                    if (videoHotSwitchPending)
                    {
                        vFrame = null;
                        secondField = false;
                        videoHotSwitchAck.Set();
                        videoHotSwitchDone.Wait();
                        videoHotSwitchCommitted = false;
                        requiresBuffering = true;
                        continue;
                    }
                
                if (!seeks.IsEmpty)
                    continue;

                if (vFrame == null)
                {
                    if (decoderHasEnded)
                        OnBufferingCompleted();
                    else
                        Log.Warn("[V] Buffer Empty");

                    break;
                }

                requiresBuffering = false;
                Renderer.RenderIdleStop();

                // Prepare 2nd Frame (after ShowOneFrame)
                if (!Renderer.RenderPlay(vFrame, false)) // interlace 2nd frame probably here
                {
                    framesFailed++;
                    vFrame = null;
                    requiresBuffering = true;
                    continue;
                }

                if (Stats)
                    framesDisplayedDwmStart = Renderer.SwapChain.GetFrameStatistics().PresentCount;

                if (ExternalAudioClock is { IsActive: true } extClockStart)
                {
                    wasExternalAudio = true;
                    // 先暴露真实视频首帧 PTS 给 OnBufferingCompleted，以便外置后端按实际视频落点对齐
                    UpdateCurTime(vFrame.Timestamp, true);
                }
                else
                {
                    startTicks = vFrame.Timestamp;
                    wasExternalAudio = false;
                }
                OnBufferingCompleted();
                if (wasExternalAudio)
                {
                    if (ExternalAudioClock is { IsActive: true } extClockPost)
                    {
                        long extPos = extClockPost.GetPositionTicks();
                        startTicks = extPos >= 0 ? extPos : vFrame.Timestamp;
                        extClockPost.IsDiscontinuous = false;
                        UpdateCurTime(
                            Math.Abs(vFrame.Timestamp - startTicks) > 500L * 10_000
                                ? vFrame.Timestamp
                                : startTicks,
                            true);
                    }
                    else
                    {
                        startTicks = vFrame.Timestamp;
                        wasExternalAudio = false;
                        requiresBuffering = true;
                        continue;
                    }
                }
                resyncGuard.Reset();
                if (CanInfo) Log.Info($"[V] Started at {TicksToTimeMini(vFrame.Timestamp)}]" + (aFrame == null ? "" : $" [A: {TicksToTimeMini(aFrame.Timestamp)}]"));
                sw.Restart();
                lastBufferCompletedMonoMs = Environment.TickCount64;
                if (!wasExternalAudio && !isAudioSwitch && Audio.IsOpenedRealtime && Audio.Enabled && !ExternalAudioActive)
                    StartScreamerVASDAudio();
            }

            if (status != Status.Playing)
                break;

            // By the end of the loop we must have vFrame ready for present
            if (vFrame == null)
            {
                if (VideoDecoder.Status == MediaFramework.Status.Ended) // TBR: Transfer to Playback finally for all screamers*?
                {
                    Thread.Sleep(Math.Min((int)(VideoDemuxer.VideoStream.FrameDuration / 10000), 40)); // TBR: Last frame's duration | Pauses the rendering(*) | Let audio for proper closure?*

                    UpdateCurTime(
                        Math.Abs(VideoDemuxer.Duration - curTime) < 2 * VideoDemuxer.VideoStream.FrameDuration ?
                        VideoDemuxer.Duration :
                        curTime + VideoDemuxer.VideoStream.FrameDuration);

                    break;
                }

                Log.Warn("[V] Buffer Empty");
                requiresBuffering = true;
                continue;
            }

            // Valid for Present | -3 to 2 (5ms breath)
            var extClock = ExternalAudioClock;
            bool isExternalNow = extClock is { IsActive: true };
            if (isExternalNow != wasExternalAudio)
            {
                if (ShouldRebufferOnClockTransition(vFrame != null))
                {
                    requiresBuffering = true;
                    continue;
                }

                if (!TransitionMasterClockInPlace(extClock, isExternalNow, vFrame.Timestamp, ref wasExternalAudio, ref resyncGuard))
                {
                    requiresBuffering = true;
                    continue;
                }
                lastBufferCompletedMonoMs = Environment.TickCount64;
            }
            if (TryReanchorExternalClock(extClock, vFrame.Timestamp, ref startTicks))
            {
                sw.Restart();
                UpdateCurTime(startTicks, false);
            }
            elapsedTicks = ComputeElapsedTicks(sw.ElapsedTicks, SWFREQ_TO_TICKS, extClock, startTicks, speed);
            vDistanceMs  = ComputeVideoDistanceMs(vFrame.Timestamp, startTicks, elapsedTicks, speed);

            if (isExternalNow)
            {
                var resyncHandler = ExternalClockResyncHandler;
                long nowMonoTicks = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
                var resyncAction = resyncGuard.Evaluate(vDistanceMs, nowMonoTicks, resyncHandler != null);
                if (resyncAction == ExternalClockResyncAction.RequestResync)
                {
                    if (TryInvokeExternalClockResyncHandler(resyncHandler, vFrame.Timestamp, ref resyncGuard, nowMonoTicks, out bool threw, out var resyncEx))
                    {
                        if (CanWarn)
                            Log.Warn($"[V] External clock desync ({vDistanceMs}ms), requesting resync ({resyncGuard.Attempts}/{ExternalClockResyncGuard.MaxAttempts}) to {TicksToTimeMini(vFrame.Timestamp)}");
                        Thread.Sleep(10);
                        continue;
                    }
                    if (threw && CanWarn)
                        Log.Warn($"[V] External clock resync handler threw ({resyncGuard.Attempts}/{ExternalClockResyncGuard.MaxAttempts}): {resyncEx?.Message}");
                }
                else if (resyncAction == ExternalClockResyncAction.WaitForResync)
                {
                    Thread.Sleep(10);
                    continue;
                }
            }

            // CPU Drops to avoid dropping in GPU and also losing sync
            if (vDistanceMs < -3)
            {
                if (CanDebug) Log.Debug($"[V] Frame Dropped ({vDistanceMs})");

                vFrame      = null; // don't dispose (LastFrame)
                secondField = false;
                framesFailed++;

                long msSinceBuffer = lastBufferCompletedMonoMs >= 0
                    ? Environment.TickCount64 - lastBufferCompletedMonoMs
                    : -1;
                if (ShouldRebufferOnLateVideoAfterBuffer(vDistanceMs, isExternalNow, msSinceBuffer))// || GetBufferedDuration() < Config.Playback.MinBufferDuration / 2)
                {
                    requiresBuffering = true;
                    continue;
                }

                bool extClockChanged = false;
                do
                {
                    if (status != Status.Playing || !seeks.IsEmpty || (decoderHasEnded && vFrames.IsEmpty))
                        break;

                    var dropExtClock = ExternalAudioClock;
                    if ((dropExtClock is { IsActive: true }) != wasExternalAudio)
                    {
                        extClockChanged = true;
                        break;
                    }

                    dequeueRetries = MAX_DEQUEUE_RETRIES;
                    while (!isVideoSwitch && status == Status.Playing && seeks.IsEmpty && !vFrames.TryDequeue(out vFrame) && dequeueRetries-- > 0)
                    {
                        if (decoderHasEnded || (ExternalAudioClock is { IsActive: true }) != wasExternalAudio)
                            break;
                        Thread.Sleep(1);
                    }

                    if (vFrame == null)
                        break;

                    dropExtClock = ExternalAudioClock;
                    if ((dropExtClock is { IsActive: true }) != wasExternalAudio)
                    {
                        extClockChanged = true;
                        break;
                    }

                    long dropElapsedTicks = ComputeElapsedTicks(sw.ElapsedTicks, SWFREQ_TO_TICKS, dropExtClock, startTicks, speed);
                    int dropDistMs = ComputeVideoDistanceMs(vFrame.Timestamp, startTicks, dropElapsedTicks, speed);
                    if (dropDistMs >= 0)
                        break; // found

                    framesFailed++;
                    if (CanDebug) Log.Debug($"[V] Frame Dropped ({dropDistMs}:M)");
                    vFrame = null;
                } while (true);

                if (extClockChanged)
                {
                    var latestExtClock = ExternalAudioClock;
                    bool latestIsExternal = latestExtClock is { IsActive: true };
                    if (vFrame != null)
                    {
                        if (ShouldTransitionMasterClock(latestIsExternal, wasExternalAudio))
                        {
                            if (!TransitionMasterClockInPlace(latestExtClock, latestIsExternal, vFrame.Timestamp, ref wasExternalAudio, ref resyncGuard))
                            {
                                requiresBuffering = true;
                                continue;
                            }
                            lastBufferCompletedMonoMs = Environment.TickCount64;
                        }
                        if (!Renderer.RenderPlay(vFrame, secondField))
                        {
                            framesFailed++;
                            vFrame = null;
                            requiresBuffering = true;
                        }
                    }
                    else
                    {
                        requiresBuffering = true;
                    }
                    continue;
                }

                if (vFrame != null && !Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                    requiresBuffering = true;
                }

                continue;
            }

            // Thread Sleep in Parts | 60fps Idle Refresh | Restarts on Late Frame (2sec?)
            if (vDistanceMs > 2)
            {
                if (vDistanceMs > 11)
                {
                    if (status != Status.Playing)
                        break;

                    // Late Frame (e.g. HLS wrapped and that's a keyframe?* -we might need to avoid disposing vFrame here)
                    if (ShouldRebufferOnEarlyVideo(vDistanceMs, isExternalNow))
                    {
                        requiresBuffering = true;
                        Log.Warn($"[V] Late Frame ({vDistanceMs})");
                    }
                    else
                    {
                        if (isExternalNow)
                        {
                            long extNow = startTicks + (long)(elapsedTicks * (speed > 0 ? speed : 1.0));
                            if (extNow > curTime && extNow <= vFrame.Timestamp)
                                UpdateCurTime(extNow, false);
                        }

                        // Keep ~60fps Idle refresh | TBR: We could avoid preparing frame too early -for slow fps- (as we discard it here)
                        if (vDistanceMs > 16 && Renderer.RefreshPlay(secondField))
                        {
                            if (CanTrace) Log.Trace($"[V] Refreshing {TicksToTime(vFrame.Timestamp)}{(secondField ? " | SF" : "")}");
                            framesDisplayed++;
                            Interlocked.Increment(ref framesPresented);
                            refreshed = true;
                        }
                        // Sleep 10ms and recalculate distance
                        else
                            Thread.Sleep(10);
                    }

                    continue;
                }

                Thread.Sleep(vDistanceMs);
            }

            // Present Current | Render Next
            if (!refreshed)
            {
                if (CanTrace) Log.Trace($"[V] Presenting {TicksToTime(vFrame.Timestamp)}{(secondField ? " | SF" : "")}");

                if (Renderer.PresentPlay())
                {
                    framesDisplayed++;
                    Interlocked.Increment(ref framesPresented);
                    UpdateCurTime(vFrame.Timestamp, false);
                }
                else
                    framesFailed++;
            }
            else
                refreshed = false;

            if (Config.Playback.MaxLatency != 0)
                CheckLatency();

            if (Renderer.FieldType != VideoFrameFormat.Progressive && Config.Video.DoubleRate && !secondField)
            {
                secondField = true;
                vFrame.Timestamp += VideoDecoder.VideoStream.FrameDuration2;
                if (!Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                }
            }
            else
            {
                vFrame          = null; // don't dispose (LastFrame)
                secondField     = false;
                dequeueRetries  = MAX_DEQUEUE_RETRIES;
                while (!isVideoSwitch && !vFrames.TryDequeue(out vFrame) && dequeueRetries-- > 0)
                    Thread.Sleep(1);

                if (vFrame != null && !Renderer.RenderPlay(vFrame, secondField))
                {
                    framesFailed++;
                    vFrame = null;
                }
            }

            // Subs | Data (just transfered for now TBR - might lose sync with video above)
            double effSpeed = speed > 0 ? speed : 1.0;
            if (Subtitles.isOpened)
            {
                elapsedTicks = ComputeElapsedTicks(sw.ElapsedTicks, SWFREQ_TO_TICKS, extClock, startTicks, effSpeed);
                long subtitleTime = startTicks + (long)(elapsedTicks * effSpeed);
                if (sFramePrev is { } previous && subtitleTime >= previous.Timestamp + previous.duration * 10000L)
                {
                    Renderer.SubsClearBitmap();
                    sFramePrev = null;
                }

                // Text activation and expiration use the same clock so adjacent cues never stack.
                long bitmapDue = subtitleTime + (long)(30 * 10000L * effSpeed);
                while (!isSubsSwitch && SubtitlesDecoder.Frames.TryPeek(out var nextCue)
                    && nextCue.Timestamp <= (string.IsNullOrEmpty(nextCue.text) ? bitmapDue : subtitleTime))
                {
                    if (!SubtitlesDecoder.Frames.TryDequeue(out var cue))
                        break;

                    if (subtitleTime >= cue.Timestamp + cue.duration * 10000L)
                    {
                        SubtitlesDecoder.DisposeFrame(cue);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(cue.text))
                        textCues.Add(cue);
                    else if (!cue.SubmittedToOverlay)
                    {
                        if (cue.sub.num_rects > 0)
                            Renderer.SubsFillRects(cue);
                        else
                            Renderer.SubsClearBitmap();
                        sFramePrev = cue;
                    }
                }
                Subtitles.UpdateTextCues(subtitleTime, textCues);
                textCues.Clear();
            }

            if (Data.isOpened)
            {
                elapsedTicks = ComputeElapsedTicks(sw.ElapsedTicks, SWFREQ_TO_TICKS, extClock, startTicks, effSpeed);

                if (dFrame == null && !isDataSwitch)
                    DataDecoder.Frames.TryPeek(out dFrame);

                dDistanceMs = dFrame != null
                    ? (int)((((dFrame.Timestamp - startTicks) / effSpeed) - elapsedTicks) / 10000)
                    : int.MaxValue;

                if (dFrame != null)
                {
                    if (Math.Abs(dDistanceMs) < 30 || (dDistanceMs < -30))
                    {
                        OnDataFrame?.Invoke(this, dFrame);

                        dFrame = null;
                        DataDecoder.Frames.TryDequeue(out var devnull);
                    }
                    else if (dDistanceMs < -30)
                    {
                        if (CanDebug)
                            Log.Debug($"dDistanceMs = {dDistanceMs}");

                        dFrame = null;
                        DataDecoder.Frames.TryDequeue(out var devnull);
                    }
                }
            }

            } // while Playing
        }
        finally
        {
            if (videoHotSwitchPending)
                videoHotSwitchAck.Set();
        }

        vFrame = null;
        Renderer.RenderIdleStart(true);  // TBR: We force re-render of last frame as we are not sure if we actually presented (keep track?)
        StopScreamerVASDAudio();

        if (Stats)
        {
            Thread.Sleep(15); // wait for last present
            framesDisplayedDwmEnd   = SafeSubstract(Renderer.SwapChain.GetFrameStatistics().PresentCount, framesDisplayedDwmStart);
            framesDisplayedDwm     += framesDisplayedDwmEnd;
            //Video.fpsCurrent        = 0;
            UI(() =>
            {
                Video.FramesDisplayed   = framesDisplayedDwm + showFrameCount;
                Video.FramesDropped     = SafeSubstract(framesFailed + framesDisplayed, framesDisplayedDwm);
                //Video.FPSCurrent        = Video.fpsCurrent;
            });

            if (CanInfo) Log.Info($"[V] Finished at {TicksToTimeMini(curTime)} | [Presented: {framesDisplayedDwm + showFrameCount}] [Dropped (CPU): {framesFailed}] [Dropped (GPU): {SafeSubstract(framesDisplayed, framesDisplayedDwm)}]]");
        }
        else if (CanInfo) Log.Info($"[V] Finished at {TicksToTimeMini(curTime)}");

    }
    private void CheckLatency()
    {
        long curLatency = GetBufferedDuration();

        if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Frames: {vFrames.Count} Packets: {vPackets.Count} Speed: {speed}");

        if (curLatency <= Config.Playback.MinLatency) // We've reached the down limit (back to speed x1)
        {
            ChangeSpeedWithoutBuffering(1, curLatency);
            return;
        }
        else if (curLatency < Config.Playback.MaxLatency)
            return;

        var newSpeed = Math.Max(Math.Round((double)curLatency / Config.Playback.MaxLatency, 1, MidpointRounding.ToPositiveInfinity), 1.1);

        if (newSpeed > 4) // TBR: dispose only as much as required to avoid rebuffering
        {
            decoder.Flush();
            vFrame = null; // don't dispose (LastFrame)
            requiresBuffering = true;
            if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Clearing queue");
            return;
        }

        ChangeSpeedWithoutBuffering(newSpeed, curLatency);
    }
    void ChangeSpeedWithoutBuffering(double newSpeed, long curLatency)
    {
        if (speed == newSpeed)
            return;

        long curTicks = DateTime.UtcNow.Ticks;

        if (newSpeed != 1 && curTicks - lastSpeedChangeTicks < Config.Playback.LatencySpeedChangeInterval)
            return;

        lastSpeedChangeTicks = curTicks;

        if (CanDebug) Log.Debug($"[Latency {curLatency/10000}ms] Speed changed x{speed} -> x{newSpeed}");

        //if (aFrame != null) AudioDecoder.FixSample(aFrame, newSpeed); // Requires lock
        speed = AudioDecoder.Speed = VideoDecoder.Speed = newSpeed;
        startTicks  = curTime;
        sw.Restart();
    }

    long GetBufferedDuration() // No speed aware
        => (vFrames.Count + vPackets.Count) * VideoDecoder.VideoStream.FrameDuration;

    /// <summary>
    /// Returns true when switching master clock modes requires stopping any running <c>ScreamerVASDAudio</c>
    /// thread before mutating <c>startTicks</c>, <c>aFrame</c>, or the playback stopwatch.
    /// </summary>
    public static bool ShouldStopAudioScreamerForClockTransition(bool latestIsExternal, bool wasExternalAudio)
        => latestIsExternal != wasExternalAudio;

    void ScreamerVASDAudio(int gen)
    {
        long bufferTicks, delayTicks, elapsedTicks, waitTicks;
        long desyncMs       = 0;    // use Ms to avoid rescale inaccuracy
        long expectingPts   = NoTs; // Will be set on resync
        bool shouldResync   = true;
        AudioFrame curFrame = Interlocked.Exchange(ref aFrame, null);

        const long MIN_PLAY_BUFFER  = 40_0000;      // Start fill (TBR: allow some space from MAX to avoid filling all time?*)
        const long MAX_PLAY_BUFFER  = 80_0000;      // Stop  fill (try to keep it low so we can easier switch speed?*)
        const long MIN_DEC_BUFFER   = 19_0000;      // Resync when enough decoded buffer (related to MaxAudioFrame, keep it low for now)
        const long MAX_DESYNC_MS    = 50;           // A small gap between frames can create audio desync (use Ms instead to allow small diff for rescale Tb inaccuracy)
        const long LARGE_GAP_LATE   = 90_000_0000;  // Resync Late Gap - Avoid reset as it will cause infinite loops
        const long LARGE_GAP_EARLY  = -5_000_0000;  // Resync Early Gap

        try
        {
            while (!stopScreamerVASDAudio && Volatile.Read(ref screamerVASDAudioGen) == gen)
            {
                if (ExternalAudioActive || !Audio.IsOpenedRealtime || !Audio.Enabled)
                    break;

                bufferTicks = Audio.GetBufferedDuration();
                bool hadCritical = Audio.HasCriticalError;
                if ((hadCritical || bufferTicks > 3_0000) && Audio.CheckRenderStallAndRecover())
                {
                    shouldResync = true;
                    continue;
                }

                if (ShouldPauseAudioScreamerForUnavailableDevice(
                    Audio.IsDeviceReady, hadCritical, Audio.HasCriticalError, Audio.HasFailedInitialization))
                {
                    if (decoderHasEnded && curFrame == null && AudioDecoder.Frames.IsEmpty)
                        break;
                    shouldResync = true;
                    Thread.Sleep(50);
                    continue;
                }

                if (curFrame == null)
                    AudioDecoder.Frames.TryDequeue(out curFrame);

                if (curFrame == null)
                {
                    if (decoderHasEnded)
                        break;

                    Thread.Sleep(10);
                    continue;
                }

                int sampleBytes = AudioDecoder.SampleBytes;
                double sampleRateTb = AudioDecoder.SampleRateTimebase;
                if (sampleBytes <= 0 || sampleRateTb <= 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                if (!shouldResync)
                {
                    if (bufferTicks > MIN_PLAY_BUFFER)      // Play Buffer has enough samples
                        Thread.Sleep(10);
                    else if (bufferTicks < 3_0000 && Config.Playback.MaxLatency == 0) // Low Play Buffer (risk of using latency on next buffer submit)
                        shouldResync = true;
                    else if (bufferTicks <= MIN_PLAY_BUFFER)// Re-filling an already filled buffer | We consider continues (no waitTicks check) however desyncMs will catch it
                    {
                        desyncMs += (curFrame.Timestamp - expectingPts) / 10000;
                        FillBuffer();
                    }
                }
                else
                {
                    if (bufferTicks > 3_0000)
                    {
                        Thread.Sleep(Math.Min((int)(bufferTicks / 10000), 10));
                        continue;
                    }

                    delayTicks  = Audio.GetDeviceDelay();
                    elapsedTicks= (long)(sw.ElapsedTicks * SWFREQ_TO_TICKS);
                    double effSpeed = speed > 0 ? speed : 1.0;
                    waitTicks   = (long)((curFrame.Timestamp - startTicks) / effSpeed) - (elapsedTicks + delayTicks); // TODO: crash on AllocateCircularBuffer

                    // Guard large A/V gaps with bounded resync retries so broken audio timestamps never loop requiresBuffering forever.
                    if (waitTicks > LARGE_GAP_LATE || waitTicks < LARGE_GAP_EARLY)
                    {
                        if (ExternalAudioActive || stopScreamerVASDAudio)
                            break;

                        AudioDecoder.Frames.Clear();
                        curFrame = null;
                        long nowMonoTicks = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
                        var gapAction = EvaluateAudioGap(nowMonoTicks, out int gapAttempts);
                        if (gapAction == AudioGapAction.RebufferWithResync)
                        {
                            Log.Warn($"[A] {(waitTicks > LARGE_GAP_LATE ? "Too Late" : "Too Early")} Frame ({TicksToTimeMini(waitTicks)}), requesting resync ({gapAttempts}/{AudioGapRebufferGuard.MaxResyncAttempts})");
                            if (!AudioDecoder.OnVideoDemuxer)
                                decoder.RequiresResync = true;
                            requiresBuffering = true;
                            break;
                        }

                        if (CanDebug) Log.Debug($"[A] Suppressing out-of-range frame ({TicksToTimeMini(waitTicks)})");
                        bool audioLive = IsAudioStreamLive(
                            AudioDecoder.OnVideoDemuxer,
                            VideoDemuxer != null && (VideoDemuxer.IsLive || VideoDemuxer.IsHLSLive),
                            AudioDemuxer != null && (AudioDemuxer.IsLive || AudioDemuxer.IsHLSLive));
                        if (waitTicks < LARGE_GAP_EARLY && !audioLive)
                        {
                            long liveAudioTargetTicks = startTicks + (long)((elapsedTicks + delayTicks) * effSpeed);
                            if (liveAudioTargetTicks > 0)
                                AudioDecoder.SetSeekResyncTarget(liveAudioTargetTicks);
                            Thread.Sleep(5);
                            continue;
                        }
                        Thread.Sleep(50);
                        continue;
                    }
                    else if (waitTicks > 10_0000) // Not yet
                    {
                        Thread.Sleep(Math.Min(10, Math.Max(1, (int)(waitTicks / 10_000))));
                        continue;
                    }
                    else if (waitTicks < -10_0000) // Drop frames to get closer
                    {
                        var dropsBefore = Audio.framesDropped;
                        Audio.framesDropped++;
                        while (AudioDecoder.Frames.TryDequeue(out curFrame) && curFrame != null)
                        {
                            Audio.framesDropped++;
                            waitTicks = (long)((curFrame.Timestamp - startTicks) / effSpeed) - (elapsedTicks + delayTicks);
                            if (waitTicks >= -10_0000)
                                break;
                        }

                        if (CanDebug) Log.Debug($"[A] Frames Dropped (Drops: {Audio.framesDropped - dropsBefore}, Total: {Audio.framesDropped})");

                        if (curFrame == null || Math.Abs(waitTicks) > 10_0000)
                            continue;
                    }

                    // Calc decoded duration (must be enough to avoid crackling) | TBR: lock with speed?
                    var frames = AudioDecoder.Frames.ToArray();
                    long decodedDuration = 0;
                    for (int i = 0; i < frames.Length; i++)
                    {
                        if (frames[i] == null)
                            continue;
                        decodedDuration += (long)((frames[i].dataLen / sampleBytes) * sampleRateTb);
                        if (decodedDuration > MIN_DEC_BUFFER)
                            break;
                    }

                    if (decodedDuration < MIN_DEC_BUFFER)
                    {
                        if (CanDebug) Log.Debug($"[A] Resync requires more buffer ({TicksToTimeMini(decodedDuration)})");
                        Thread.Sleep(2);
                        continue;
                    }

                    shouldResync = false;
                    ResetAudioGapGuard();

                    // Small Adjustement (for early frames)
                    if (waitTicks > 1_0000)
                        Thread.Sleep((int)(waitTicks / 10000));

                    // TBR: We miss samples we add so GetBufferedDuration is not accurate (mainly with filters/speed etc... might happen?)
                    // Ensure XAudio has empty buffer (we restart with device latency/delay)
                    //if (bufferTicks > 0)
                    //    while (Audio.GetBufferedDuration() > 0)
                    //        Thread.Sleep(1);
                    Audio.ClearBuffer();

                    if (CanInfo) Log.Info($"[A] Resynced at {TicksToTimeMini(curFrame.Timestamp)} [Diff: {TicksToTimeMini((long)((curFrame.Timestamp - startTicks) / speed) - delayTicks)} | {TicksToTimeMini((long)(sw.ElapsedTicks * SWFREQ_TO_TICKS))}]");

                    // Fill Enough Samples
                    desyncMs = 0;
                    FillBuffer();
                }

                void FillBuffer()
                {
                    if (curFrame == null)
                        return;

                    int fillSampleBytes = AudioDecoder.SampleBytes;
                    double fillSampleRateTb = AudioDecoder.SampleRateTimebase;
                    if (fillSampleBytes <= 0 || fillSampleRateTb <= 0)
                        return;

                    if (!Audio.AddSamples(curFrame))
                    {
                        shouldResync = true;
                        return;
                    }
                    expectingPts = curFrame.Timestamp + (long)(speed * curFrame.dataLen / fillSampleBytes * fillSampleRateTb);
                    curFrame = null;
                    while (ShouldContinueFillingAudioBuffer(Audio.GetBufferedDuration(), MAX_PLAY_BUFFER, Audio.HasCriticalError, Audio.IsDeviceReady)
                        && AudioDecoder.Frames.TryDequeue(out curFrame) && curFrame != null)
                    {
                        desyncMs += (curFrame.Timestamp - expectingPts) / 10000;
                        if (!Audio.AddSamples(curFrame))
                        {
                            shouldResync = true;
                            return;
                        }
                        expectingPts = curFrame.Timestamp + (long)(speed * curFrame.dataLen / fillSampleBytes * fillSampleRateTb);
                        curFrame = null;

                        if (desyncMs > MAX_DESYNC_MS)
                            break;
                    }

                    if (desyncMs > MAX_DESYNC_MS)
                    {
                        Log.Warn($"[A] Desynced ({TicksToTimeMini(desyncMs * 10000)})");
                        shouldResync = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[A] ScreamerVASDAudio error: {ex}");
        }
        finally
        {
            if (Volatile.Read(ref screamerVASDAudioGen) == gen)
            {
                aFrame = null;
                isScreamerVASDAudio = false;
                Audio.ClearBuffer();
            }
        }

        if (CanInfo) Log.Info($"[A] Finished at {TicksToTimeMini(curTime)}");
    }
    /// <summary>
    /// Determines whether <c>ScreamerVASDAudio</c> should pause without draining decoded frames while the audio device is unavailable.
    /// </summary>
    public static bool ShouldPauseAudioScreamerForUnavailableDevice(
        bool isDeviceReady,
        bool hadCriticalError,
        bool hasCriticalError,
        bool hasFailedInitialization)
        => !isDeviceReady && (hadCriticalError || hasCriticalError || hasFailedInitialization);

    /// <summary>
    /// Determines whether <c>FillBuffer</c> may dequeue another decoded audio frame for submission.
    /// </summary>
    public static bool ShouldContinueFillingAudioBuffer(
        long bufferedDurationTicks,
        long maxPlayBufferTicks,
        bool hasCriticalError,
        bool isDeviceReady)
        => isDeviceReady && !hasCriticalError && bufferedDurationTicks < maxPlayBufferTicks;

    /// <summary>
    /// Actions planned by <see cref="PlanEnsureNativeAudioStarted"/> to restore native XAudio2 playback.
    /// </summary>
    public readonly record struct EnsureNativeAudioPlan(
        bool StartDemuxerAndDecoder,
        bool EnsureAudioDeviceInitialized,
        bool StartAudioScreamer);

    /// <summary>
    /// Evaluates which native audio pipeline components must be started or initialized to resume XAudio2 playback.
    /// </summary>
    public static EnsureNativeAudioPlan PlanEnsureNativeAudioStarted(
        Status status,
        bool requiresBuffering,
        bool externalAudioActive,
        bool audioOpenedRealtime,
        bool audioEnabled,
        bool audioDecoderDisposed,
        bool audioDecoderRunning,
        bool onVideoDemuxer,
        bool audioDemuxerDisposed,
        bool audioDemuxerRunning,
        bool audioDeviceReady,
        bool videoOpened,
        bool screamerAudioRunning)
    {
        if (status != Status.Playing || externalAudioActive || !audioOpenedRealtime || !audioEnabled)
            return default;

        bool startDemuxerAndDecoder = (!audioDecoderDisposed && !audioDecoderRunning)
            || (!onVideoDemuxer && !audioDemuxerDisposed && !audioDemuxerRunning);
        bool ensureVoice = !audioDeviceReady;
        bool startScreamer = !requiresBuffering && videoOpened && !screamerAudioRunning && audioDeviceReady;
        return new EnsureNativeAudioPlan(startDemuxerAndDecoder, ensureVoice, startScreamer);
    }

    /// <summary>
    /// Ensures native audio demuxing, decoding, XAudio2 voice initialization, and the ScreamerVASDAudio thread
    /// are active after transitioning away from an external audio clock. Does not restart an already running thread.
    /// </summary>
    public bool EnsureNativeAudioStarted()
    {
        if (IsDisposed || Audio == null || decoder == null)
            return false;

        var prePlan = PlanEnsureNativeAudioStarted(
            status,
            requiresBuffering,
            ExternalAudioActive,
            Audio.IsOpenedRealtime,
            Audio.Enabled,
            AudioDecoder.Disposed,
            AudioDecoder.IsRunning,
            AudioDecoder.OnVideoDemuxer,
            AudioDemuxer.Disposed,
            AudioDemuxer.IsRunning,
            Audio.IsDeviceReady,
            decoder.VideoStream != null,
            isScreamerVASDAudio && !stopScreamerVASDAudio);

        if (prePlan.StartDemuxerAndDecoder && !decoder.Interrupt)
        {
            if (!AudioDecoder.OnVideoDemuxer && !AudioDemuxer.Disposed && !AudioDemuxer.IsRunning)
                AudioDemuxer.Start();
            if (!AudioDecoder.Disposed && !AudioDecoder.IsRunning)
                AudioDecoder.Start();
        }

        if (prePlan.EnsureAudioDeviceInitialized)
            Audio.EnsureInitializedFromDecoder();

        lock (lockScreamerVASDAudio)
        {
            var lockedPlan = PlanEnsureNativeAudioStarted(
                status,
                requiresBuffering,
                ExternalAudioActive,
                Audio.IsOpenedRealtime,
                Audio.Enabled,
                AudioDecoder.Disposed,
                AudioDecoder.IsRunning,
                AudioDecoder.OnVideoDemuxer,
                AudioDemuxer.Disposed,
                AudioDemuxer.IsRunning,
                Audio.IsDeviceReady,
                decoder.VideoStream != null,
                isScreamerVASDAudio && !stopScreamerVASDAudio);

            if (lockedPlan.StartAudioScreamer)
                StartScreamerVASDAudioLocked();

            return isScreamerVASDAudio && !stopScreamerVASDAudio;
        }
    }

    bool TransitionMasterClockInPlace(
        IExternalAudioClock extClock,
        bool isExternalNow,
        long frameTimestampTicks,
        ref bool wasExternalAudio,
        ref ExternalClockResyncGuard resyncGuard)
    {
        if (ShouldStopAudioScreamerForClockTransition(isExternalNow, wasExternalAudio) && !StopScreamerVASDAudio())
            return false;

        if (isExternalNow)
        {
            wasExternalAudio = true;
            long extPos = extClock.GetPositionTicks();
            startTicks = extPos >= 0 ? extPos : frameTimestampTicks;
            extClock.IsDiscontinuous = false;
            sw.Restart();
            resyncGuard.Reset();
            ResetAudioGapGuard();
            UpdateCurTime(startTicks, false);
        }
        else
        {
            wasExternalAudio = false;
            startTicks = frameTimestampTicks;
            aFrame = null;
            sw.Restart();
            resyncGuard.Reset();
            ResetAudioGapGuard();
            EnsureNativeAudioStarted();
        }

        return true;
    }
    void StartScreamerVASDAudio()
    {
        lock (lockScreamerVASDAudio)
            StartScreamerVASDAudioLocked();
    }
    void StartScreamerVASDAudioLocked()
    {
        if (!Audio.IsOpenedRealtime || !Audio.Enabled || ExternalAudioActive || !Audio.IsDeviceReady)
            return;

        if (!StopScreamerVASDAudioLocked(clearAlignedFrame: false))
            return;

        int gen = Interlocked.Increment(ref screamerVASDAudioGen);
        stopScreamerVASDAudio = false;
        isScreamerVASDAudio = true;
        Thread t = new(() => ScreamerVASDAudio(gen)) // try-catch
        {
            #if DEBUG
            Name            = $"[#{PlayerId}] [A] Playback",
            #endif
            IsBackground    = true
        };
        t.Start();
    }
    bool StopScreamerVASDAudio()
    {
        lock (lockScreamerVASDAudio)
            return StopScreamerVASDAudioLocked();
    }
    bool StopScreamerVASDAudioLocked(bool clearAlignedFrame = true)
    {
        stopScreamerVASDAudio = true;
        bool stopped = WaitForAudioScreamerStop(
            () => isScreamerVASDAudio,
            () => Environment.TickCount64,
            Thread.Sleep,
            StopAudioScreamerTimeoutMs);

        if (!stopped)
        {
            Log.Warn($"[A] StopScreamerVASDAudio timed out after {StopAudioScreamerTimeoutMs}ms; keeping stop signal active");
            return false;
        }

        if (clearAlignedFrame)
            aFrame = null;
        stopScreamerVASDAudio = false;
        return true;
    }

    #region Frame Statistics
    long framesPresented;
    internal long FramesPresented => Interlocked.Read(ref framesPresented);
    uint showFrameCount, framesFailed, framesDisplayed, framesDisplayedDwm, framesDisplayedDwmStart, framesDisplayedDwmEnd;
    internal void ResetFrameStats()
    {
        Interlocked.Exchange(ref framesPresented, 0);
        if (Stats)
        {
            /*Video.fpsCurrent = */showFrameCount = framesFailed = framesDisplayed = framesDisplayedDwm = framesDisplayedDwmEnd = 0;
            UI(() => /*Video.FPSCurrent = */Video.FramesDropped = Video.FramesDisplayed = 0);
        }
    }
    internal (uint, uint) FramesDisplayedDropped()
    {
        var presentCount = Renderer.SwapChain.GetFrameStatistics().PresentCount;
        var framesDisplayedDwmCur = framesDisplayedDwm + SafeSubstract(presentCount, framesDisplayedDwmStart);
        return (framesDisplayedDwmCur + showFrameCount, SafeSubstract(framesFailed + framesDisplayed + 1, framesDisplayedDwmCur));
    }
    static uint SafeSubstract(uint a, uint b) => a >= b ? a - b : 0;

    // we consider those during status == Status.Playing (for Engine) | We could expose public those?
    //internal uint FramesDisplayedTotal  => renderer.GetStats().PresentCount;
    //internal uint FramesDisplayed       => framesDisplayedDwm + SafeSubstract(renderer.GetStats().PresentCount, framesDisplayedDwmStart) + showFrameCount;
    //internal uint FramesDropped         => SafeSubstract(framesFailed + framesDisplayed + 1, FramesDisplayed - showFrameCount); // +1 for Current
    #endregion
}
