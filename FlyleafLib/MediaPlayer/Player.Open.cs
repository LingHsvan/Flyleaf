using FlyleafLib.MediaFramework.MediaDecoder;
using FlyleafLib.MediaFramework.MediaDemuxer;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaPlaylist;
using FlyleafLib.MediaFramework.MediaStream;

using static FlyleafLib.MediaFramework.MediaContext.DecoderContext;

namespace FlyleafLib.MediaPlayer;

unsafe partial class Player
{
    #region Events
    public event EventHandler<OpeningArgs>                              Opening; // Will be also used for subtitles
    public event EventHandler<OpenCompletedArgs>                        OpenCompleted; // Will be also used for subtitles
    public event EventHandler<OpenPlaylistItemCompletedArgs>            OpenPlaylistItemCompleted;
    public event EventHandler<OpenSessionCompletedArgs>                 OpenSessionCompleted;

    public event EventHandler<OpenAudioStreamCompletedArgs>             OpenAudioStreamCompleted;
    public event EventHandler<OpenVideoStreamCompletedArgs>             OpenVideoStreamCompleted;
    public event EventHandler<OpenSubtitlesStreamCompletedArgs>         OpenSubtitlesStreamCompleted;
    public event EventHandler<OpenDataStreamCompletedArgs>              OpenDataStreamCompleted;

    public event EventHandler<OpenExternalAudioStreamCompletedArgs>     OpenExternalAudioStreamCompleted;
    public event EventHandler<OpenExternalVideoStreamCompletedArgs>     OpenExternalVideoStreamCompleted;
    public event EventHandler<OpenExternalSubtitlesStreamCompletedArgs> OpenExternalSubtitlesStreamCompleted;

    public event EventHandler<OpeningVideoStreamArgs>                   OpeningVideoStream;

    public class OpeningVideoStreamArgs : EventArgs
    {
        public Player       Player              { get; set; }
        public VideoStream  VideoStream         { get; set; }
        public bool         HWAcceleration      { get; set; }

        /// <summary>Preferred decoder for this open when the player config has no explicit decoder.</summary>
        public string       PreferredDecoder    { get; set; }
    }

    private void OnOpening(OpeningArgs args = null)
        => Opening?.Invoke(this, args);
    private void OnOpenCompleted(OpenCompletedArgs args = null)
        => OpenCompleted?.Invoke(this, args);
    private void OnOpenSessionCompleted(OpenSessionCompletedArgs args = null)
        => OpenSessionCompleted?.Invoke(this, args);
    private void OnOpenPlaylistItemCompleted(OpenPlaylistItemCompletedArgs args = null)
        => OpenPlaylistItemCompleted?.Invoke(this, args);

    private void OnOpenAudioStreamCompleted(OpenAudioStreamCompletedArgs args = null)
        => OpenAudioStreamCompleted?.Invoke(this, args);
    private void OnOpenVideoStreamCompleted(OpenVideoStreamCompletedArgs args = null)
        => OpenVideoStreamCompleted?.Invoke(this, args);
    private void OnOpenSubtitlesStreamCompleted(OpenSubtitlesStreamCompletedArgs args = null)
        => OpenSubtitlesStreamCompleted?.Invoke(this, args);
    private void OnOpenDataStreamCompleted(OpenDataStreamCompletedArgs args = null)
        => OpenDataStreamCompleted?.Invoke(this, args);

    private void OnOpenExternalAudioStreamCompleted(OpenExternalAudioStreamCompletedArgs args = null)
        => OpenExternalAudioStreamCompleted?.Invoke(this, args);
    private void OnOpenExternalVideoStreamCompleted(OpenExternalVideoStreamCompletedArgs args = null)
        => OpenExternalVideoStreamCompleted?.Invoke(this, args);
    private void OnOpenExternalSubtitlesStreamCompleted(OpenExternalSubtitlesStreamCompletedArgs args = null)
        => OpenExternalSubtitlesStreamCompleted?.Invoke(this, args);

    private void OnOpeningVideoStream(OpeningVideoStreamArgs args = null)
        => OpeningVideoStream?.Invoke(this, args);
    #endregion

    #region Decoder Events
    private void Decoder_AudioCodecChanged(DecoderBase x)
    {
        Audio.Refresh();
        if (Audio.IsOpenedRealtime && Audio.Enabled)
            Audio.EnsureInitializedFromDecoder();
        if (!isAudioSwitch && Audio.IsDeviceReady && !isScreamerVASDAudio &&
            ShouldStartAudioScreamerAfterOpen(
                status,
                requiresBuffering,
                ExternalAudioActive,
                Audio.IsOpenedRealtime,
                Audio.Enabled,
                decoder.VideoStream != null))
            StartScreamerVASDAudio();
        UIAll();
    }
    private void Decoder_AudioFormatChanged(AudioDecoder x)
    {
        Audio.Initialize(true);
        if (!isAudioSwitch && Audio.IsDeviceReady && !isScreamerVASDAudio &&
            ShouldStartAudioScreamerAfterOpen(
                status,
                requiresBuffering,
                ExternalAudioActive,
                Audio.IsOpenedRealtime,
                Audio.Enabled,
                decoder.VideoStream != null))
            StartScreamerVASDAudio();
    }
    private void Decoder_VideoCodecChanged(DecoderBase x)
    {
        Video.Refresh();
        UIAll();
    }

    private void Decoder_OpenAudioStreamCompleted(object sender, OpenAudioStreamCompletedArgs e)
    {
        Audio.SetDelay(0);
        Audio.Refresh();
        if (Audio.IsOpenedRealtime && Audio.Enabled)
            Audio.EnsureInitializedFromDecoder();
        canPlay     = Video.IsOpened || Audio.IsOpenedRealtime;
        UpdateMainDemuxer();
        isLive      = MainDemuxer.IsLive;
        duration    = MainDemuxer.Duration;

        UIAdd(() =>
        {
            IsLive  = isLive;
            CanPlay = canPlay;
            Duration= duration;
        });
        UIAll();
    }
    private void Decoder_OpenVideoStreamCompleted(object sender, OpenVideoStreamCompletedArgs e)
    {
        Video.Refresh();
        canPlay     = Video.IsOpened || Audio.IsOpened;
        UpdateMainDemuxer();
        isLive      = MainDemuxer.IsLive;
        duration    = MainDemuxer.Duration;

        UIAdd(() =>
        {
            IsLive  = isLive;
            CanPlay = canPlay;
            Duration= duration;
        });
        UIAll();
    }
    private void Decoder_OpenSubtitlesStreamCompleted(object sender, OpenSubtitlesStreamCompletedArgs e)
    {
        Subtitles.SetDelay(0);
        Subtitles.Refresh();
        UIAll();

        if (IsPlaying && Subtitles.isOpened && Subtitles.Enabled && !SubtitlesDecoder.HasLyrics) // TBR (First run mainly with -from DecoderContext->OpenSuggestedSubtitles-> Task.Run causes late open, possible resync?)
        {
            lock (lockSubtitles)
                if (SubtitlesDecoder.OnVideoDemuxer)
                    SubtitlesDecoder.Start();
                else// if (!decoder.RequiresResync)
                {
                    SubtitlesDemuxer.Start();
                    SubtitlesDecoder.Start();
                }
        }
    }

    private void Decoder_OpenDataStreamCompleted(object sender, OpenDataStreamCompletedArgs e)
    {
        Data.Refresh();
        UIAll();
        if (Data.Enabled)
        {
            lock (lockSubtitles)
                if (DataDecoder.OnVideoDemuxer)
                    DataDecoder.Start();
                else// if (!decoder.RequiresResync)
                {
                    DataDemuxer.Start();
                    DataDecoder.Start();
                }
        }
    }

    private void Decoder_OpenExternalAudioStreamCompleted(object sender, OpenExternalAudioStreamCompletedArgs e)
    {
        if (!e.Success)
        {
            canPlay = Video.IsOpened || Audio.IsOpened;
            UIAdd(() => CanPlay = canPlay);
            UIAll();
        }
    }
    private void Decoder_OpenExternalVideoStreamCompleted(object sender, OpenExternalVideoStreamCompletedArgs e)
    {
        if (!e.Success)
        {
            canPlay = Video.IsOpened || Audio.IsOpened;
            UIAdd(() => CanPlay = canPlay);
            UIAll();
        }
    }
    private void Decoder_OpenExternalSubtitlesStreamCompleted(object sender, OpenExternalSubtitlesStreamCompletedArgs e)
    {
        if (e.Success)
            lock (lockSubtitles) ReSync(decoder.SubtitlesStream, decoder.GetCurTimeMs());
        else if (Subtitles.isOpened && decoder.SubtitlesStream == null)
        {
            Subtitles.Reset();
            UIAll();
        }
    }
    #endregion

    #region Open Implementation
    private OpenCompletedArgs OpenInternal(object url_iostream, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
    {
        OpenCompletedArgs args = new();
        long openVersion = OpenCancellationVersion;

        try
        {
            if (url_iostream == null)
            {
                args.Error = "Invalid empty/null input";
                return args;
            }

            if (CanInfo) Log.Info($"Opening {url_iostream}");

            Initialize(Status.Opening, false); // TBR: (false) Avoid initializing the decoder twice (might cause issues)
            var args2 = decoder.Open(url_iostream, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles);

            args.Url        = args2.Url;
            args.IOStream   = args2.IOStream;
            args.Error      = args2.Error;

            if (!args.Success)
            {
                bool cancelled = IsOpenCancelled(args.Error, openVersion);
                status      = cancelled ? Status.Stopped : Status.Failed;
                lastError   = cancelled ? null : args.Error;
            }
            else if (CanPlay)
            {
                status = Status.Paused;

                if (Config.Playback.AutoPlay)
                    Play();
            }
            else if (!defaultVideo && !defaultAudio && MainDemuxer != null)
            {
                isLive  = MainDemuxer.IsLive;
                duration= MainDemuxer.Duration;
                UIAdd(() =>
                {
                    IsLive  = isLive;
                    Duration= duration;
                });
            }

            UIAdd(() =>
            {
                LastError   = lastError;
                Status      = status;
            });

            UIAll();

            return args;

        } catch (Exception e)
        {
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            if (!args.Success) FinalizeOpenCancellation(ref args.Error, openVersion);
            OnOpenCompleted(args);
        }
    }
    private OpenCompletedArgs OpenSubtitles(string url)
    {
        OpenCompletedArgs args = new(url, null, null, true);

        try
        {
            if (CanInfo) Log.Info($"Opening subtitles {url}");

            if (!Video.IsOpened && (!Audio.IsOpened || GetUrlExtention(url) != "lrc"))
            {
                args.Error = "Subtitles require video or an open audio track with LRC lyrics";
                return args;
            }

            Subtitles.SetEnabled(true);
            args.Error = decoder.OpenSubtitles(url).Error;

            if (args.Success)
                ReSync(decoder.SubtitlesStream);

            return args;

        } catch (Exception e)
        {
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            OnOpenCompleted(args);
        }
    }

    /// <summary>
    /// Opens a new media file (audio/subtitles/video)
    /// </summary>
    /// <param name="url">Media file's url</param>
    /// <param name="defaultPlaylistItem">Whether to open the first/default item in case of playlist</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    /// <param name="forceSubtitles">Forces input url to be handled as subtitles</param>
    /// <returns></returns>
    public OpenCompletedArgs Open(string url, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true, bool forceSubtitles = false)
    {
        if (forceSubtitles || ExtensionsSubtitles.Contains(GetUrlExtention(url)))
        {
            OnOpening(new() { Url = url, IsSubtitles = true});
            return OpenSubtitles(url);
        }
        else
        {
            OnOpening(new() { Url = url });
            return OpenInternal(url, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles);
        }
    }

    /// <summary>
    /// Opens a new media file (audio/subtitles/video) without blocking
    /// You can get the results from <see cref="OpenCompleted"/>
    /// </summary>
    /// <param name="url">Media file's url</param>
    /// <param name="defaultPlaylistItem">Whether to open the first/default item in case of playlist</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    /// <param name="forceSubtitles">Queues the URL as subtitles regardless of its extension, preserving the current main input.</param>
    public void OpenAsync(string url, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true, bool forceSubtitles = false)
        => OpenAsyncPush(url, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles, forceSubtitles);

    /// <summary>
    /// Opens a new media I/O stream (audio/video) without blocking
    /// </summary>
    /// <param name="iostream">Media stream</param>
    /// <param name="defaultPlaylistItem">Whether to open the first/default item in case of playlist</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    /// <returns></returns>
    public OpenCompletedArgs Open(Stream iostream, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
    {
        OnOpening(new() { IOStream = iostream });
        return OpenInternal(iostream, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles);
    }

    /// <summary>
    /// Opens a new media I/O stream (audio/video) without blocking
    /// You can get the results from <see cref="OpenCompleted"/>
    /// </summary>
    /// <param name="iostream">Media stream</param>
    /// <param name="defaultPlaylistItem">Whether to open the first/default item in case of playlist</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    public void OpenAsync(Stream iostream, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
        => OpenAsyncPush(iostream, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles);

    /// <summary>
    /// Opens a new media session
    /// </summary>
    /// <param name="session">Media session</param>
    /// <returns></returns>
    public OpenSessionCompletedArgs Open(Session session)
    {
        OpenSessionCompletedArgs args = new(session);
        long openVersion = OpenCancellationVersion;

        try
        {
            Playlist.Selected?.AddTag(GetCurrentSession(), playerSessionTag);

            Initialize(Status.Opening, true, session.isReopen);
            args.Error = decoder.Open(session).Error;

            if (!args.Success || !CanPlay)
            {
                bool cancelled = !args.Success && IsOpenCancelled(args.Error, openVersion);
                status = cancelled ? Status.Stopped : Status.Failed;
                lastError = cancelled ? null : args.Error;
            }
            else
            {
                status = Status.Paused;

                if (Config.Playback.AutoPlay)
                    Play();
            }

            UIAdd(() =>
            {
                LastError   = lastError;
                Status      = status;
            });

            UIAll();

            return args;
        } catch (Exception e)
        {
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            if (!args.Success) FinalizeOpenCancellation(ref args.Error, openVersion);
            OnOpenSessionCompleted(args);
        }
    }

    /// <summary>
    /// Opens a new media session without blocking
    /// </summary>
    /// <param name="session">Media session</param>
    public void OpenAsync(Session session) => OpenAsyncPush(session);

    /// <summary>
    /// Opens a playlist item <see cref="Playlist.Items"/>
    /// </summary>
    /// <param name="item">The playlist item to open</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    /// <returns></returns>
    public OpenPlaylistItemCompletedArgs Open(PlaylistItem item, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
    {
        OpenPlaylistItemCompletedArgs args = new(item, Playlist.Selected);
        long openVersion = OpenCancellationVersion;

        try
        {
            Playlist.Selected?.AddTag(GetCurrentSession(), playerSessionTag);

            Initialize(Status.Opening, true, true);

            // TODO: Config.Playback.Reopen? to reopen session if (item.OpenedCounter > 0)
            args = decoder.Open(item, defaultVideo, defaultAudio, defaultSubtitles);

            if (!args.Success)
            {
                bool cancelled = IsOpenCancelled(args.Error, openVersion);
                status = cancelled ? Status.Stopped : Status.Failed;
                lastError = cancelled ? null : args.Error;
            }
            else if (CanPlay)
            {
                status = Status.Paused;

                if (Config.Playback.AutoPlay)
                    Play();
                // TODO: else Show on frame?
            }
            else if (!defaultVideo && !defaultAudio)
            {
                isLive  = MainDemuxer.IsLive;
                duration= MainDemuxer.Duration;
                UIAdd(() =>
                {
                    IsLive  = isLive;
                    Duration= duration;
                });
            }

            UIAdd(() =>
            {
                LastError   = lastError;
                Status      = status;
            });

            UIAll();

            return args;

        } catch (Exception e)
        {
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            if (!args.Success) FinalizeOpenCancellation(ref args.Error, openVersion);
            OnOpenPlaylistItemCompleted(args);
        }
    }

    /// <summary>
    /// Opens a playlist item <see cref="Playlist.Items"/> without blocking
    /// You can get the results from <see cref="OpenPlaylistItemCompleted"/>
    /// </summary>
    /// <param name="item">The playlist item to open</param>
    /// <param name="defaultVideo">Whether to open the default video stream from plugin suggestions</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="defaultSubtitles">Whether to open the default subtitles stream from plugin suggestions</param>
    /// <returns></returns>
    public void OpenAsync(PlaylistItem item, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
        => OpenAsyncPush(item, defaultVideo, defaultAudio, defaultSubtitles);

    /// <summary>
    /// Determines whether the XAudio2 audio playback thread should start after opening or resyncing an audio stream.
    /// </summary>
    public static bool ShouldStartAudioScreamerAfterOpen(
        Status status,
        bool requiresBuffering,
        bool externalAudioActive,
        bool audioOpened,
        bool audioEnabled,
        bool videoOpened)
        => status == Status.Playing
           && !requiresBuffering
           && !externalAudioActive
           && audioOpened
           && audioEnabled
           && videoOpened;

    /// <summary>
    /// Stops native XAudio2 audio playback and closes Flyleaf's audio decoder/demuxer without stopping video.
    /// </summary>
    public void DisableAudioForExternalClock()
    {
        bool enabledChanged;
        bool shouldDisable;
        // Serialize audio thread stop + audioEnabled update with StartScreamerVASDAudio to close the TOCTOU window,
        // then raise notifications and run Audio.Disable() outside lockScreamerVASDAudio to avoid lock-order deadlocks.
        lock (lockScreamerVASDAudio)
        {
            enabledChanged = Audio.TrySetEnabledField(false);
            StopScreamerVASDAudioLocked();
            shouldDisable = Audio.IsOpenedRealtime;
        }

        if (enabledChanged)
            Audio.RaiseEnabledChanged();

        if (shouldDisable)
            Audio.Disable();
    }

    static ExternalStreamOpenedArgs CreateExternalStreamArgs(ExternalStream extStream, string error = null)
        => extStream is ExternalVideoStream ev ? new OpenExternalVideoStreamCompletedArgs(ev, error: error)
         : extStream is ExternalAudioStream ea ? new OpenExternalAudioStreamCompletedArgs(ea, error: error)
         : new OpenExternalSubtitlesStreamCompletedArgs(extStream as ExternalSubtitlesStream, error: error);

    /// <summary>
    /// Opens an external stream (audio/subtitles/video)
    /// </summary>
    /// <param name="extStream">The external stream to open</param>
    /// <param name="resync">Whether to force resync with other streams</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    /// <param name="streamIndex">-2: None, -1: Suggested/Default, X: Specified embedded stream index</param>
    /// <returns></returns>
    public ExternalStreamOpenedArgs Open(ExternalStream extStream, bool resync = true, bool defaultAudio = true, int streamIndex = -1)
    {
        /* TODO
         *
         * Decoder.Stop() should not be called on video input switch as it will close the other inputs as well (audio/subs)
         * If the input is from different plugin we don't dispose the current plugin (eg.  switching between recent/history plugin with torrents) (?)
         */

        ExternalStreamOpenedArgs args = null;

        try
        {
            int syncMs = extStream is ExternalAudioStream && decoder.VideoStream != null
                ? (int)Math.Max(0, curTime / 10_000)
                : decoder.GetCurTimeMs();

            if (LastError != null)
            {
                lastError = null;
                UI(() => LastError = lastError);
            }

            if (extStream is ExternalAudioStream)
            {
                StopScreamerVASDAudio();
                if (decoder.VideoStream == null)
                    requiresBuffering = true;

                isAudioSwitch = true;
                try
                {
                    Audio.SetEnabled(true);
                    args = decoder.Open(extStream, false, streamIndex);

                    if (!args.Success)
                        return args;

                    if (resync)
                    {
                        if (decoder.VideoStream != null)
                            syncMs = (int)Math.Max(0, curTime / 10_000);
                        ReSync(decoder.AudioStream, syncMs);
                    }

                    if (VideoDemuxer.VideoStream == null)
                    {
                        isLive = MainDemuxer.IsLive;
                        duration = MainDemuxer.Duration;
                    }

                    if (Audio.IsOpenedRealtime && Audio.Enabled)
                        Audio.EnsureInitializedFromDecoder();
                }
                finally
                {
                    isAudioSwitch = false;
                }

                // Clear any prior fMP4 boundary gap suppression so the newly opened external track starts fresh.
                ResetAudioGapGuard();

                if (ShouldStartAudioScreamerAfterOpen(
                        status,
                        requiresBuffering,
                        ExternalAudioActive,
                        Audio.IsOpenedRealtime,
                        Audio.Enabled,
                        decoder.VideoStream != null))
                    StartScreamerVASDAudio();
            }
            else if (extStream is ExternalVideoStream)
            {
                bool shouldPlay = false;
                if (IsPlaying)
                {
                    shouldPlay = true;
                    Pause();
                }

                Initialize(Status.Opening, false, true);
                args = decoder.Open(extStream, defaultAudio, streamIndex);

                if (!args.Success || !CanPlay)
                    return args;

                decoder.PauseDecoders();
                decoder.Seek(syncMs, false, false);
                decoder.GetVideoFrame(syncMs * (long)10000);
                VideoDemuxer.Start();
                AudioDemuxer.Start();
                SubtitlesDemuxer.Start();
                DataDemuxer.Start();
                decoder.PauseOnQueueFull();

                // Initialize will Reset those and is posible that Codec Changed will not be called (as they are not chaning necessary)
                Decoder_OpenAudioStreamCompleted(null, null);
                Decoder_OpenSubtitlesStreamCompleted(null, null);

                if (shouldPlay)
                    Play();
                else
                    ShowOneFrame();
            }
            else // ExternalSubtitlesStream
            {
                if (!Video.IsOpened && (!Audio.IsOpened || GetUrlExtention(extStream.Url ?? "") != "lrc"))
                {
                    args = CreateExternalStreamArgs(extStream, "Subtitles require video or an open audio track with LRC lyrics");
                    return args;
                }

                Subtitles.SetEnabled(true);
                args = decoder.Open(extStream, false, streamIndex);
            }

            return args;

        } catch (Exception e)
        {
            args ??= CreateExternalStreamArgs(extStream);
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            if (args != null)
            {
                if (extStream is ExternalVideoStream)
                    OnOpenExternalVideoStreamCompleted((OpenExternalVideoStreamCompletedArgs)args);
                else if (extStream is ExternalAudioStream)
                    OnOpenExternalAudioStreamCompleted((OpenExternalAudioStreamCompletedArgs)args);
                else
                    OnOpenExternalSubtitlesStreamCompleted((OpenExternalSubtitlesStreamCompletedArgs)args);
            }
        }
    }

    int videoHotSwitchActive;

    internal static long ResolveHotSwitchLiveClockTicks(IExternalAudioClock externalClock, long fallbackCurTimeTicks)
    {
        if (externalClock is { IsActive: true })
        {
            long extPosTicks = externalClock.GetPositionTicks();
            if (extPosTicks >= 0)
                return extPosTicks;
        }

        return Math.Max(0, fallbackCurTimeTicks);
    }

    /// <summary>
    /// Prebuffers <paramref name="extVideo"/> on a staging demuxer without interrupting playback, then
    /// atomically swaps <see cref="VideoDemuxer"/> and <see cref="VideoDecoder"/> while keeping audio
    /// and the active master clock untouched.
    /// </summary>
    public unsafe VideoHotSwitchResult HotSwitchVideoStream(ExternalVideoStream extVideo, CancellationToken cancellationToken = default)
    {
        if (extVideo == null || string.IsNullOrWhiteSpace(extVideo.Url))
            return VideoHotSwitchResult.Ineligible;
        if (cancellationToken.IsCancellationRequested)
            return VideoHotSwitchResult.Cancelled;

        if (!IsEligibleForVideoHotSwitch())
            return VideoHotSwitchResult.Ineligible;

        while (Interlocked.CompareExchange(ref videoHotSwitchActive, 1, 0) != 0)
        {
            if (cancellationToken.IsCancellationRequested || IsDisposed)
                return VideoHotSwitchResult.Cancelled;
            Thread.Sleep(10);
        }

        Demuxer stagingDemuxer = null;
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return VideoHotSwitchResult.Cancelled;
            if (!IsEligibleForVideoHotSwitch())
                return VideoHotSwitchResult.Ineligible;

            // Phase 1: lock-free background open, keyframe planning, and prebuffering.
            stagingDemuxer = new Demuxer(Config.Demuxer, MediaType.Video, PlayerId, useAVSPackets: true, synchronizeCollections: false);
            stagingDemuxer.Interrupter.OperationCancellation = cancellationToken;

            var formatOptions = decoder.BuildInputFormatOptions(stagingDemuxer, extVideo, extVideo.Cookies);
            var openErr = stagingDemuxer.Open(extVideo.Url, null, formatOptions);
            if (cancellationToken.IsCancellationRequested)
                return VideoHotSwitchResult.Cancelled;
            if (openErr != null)
            {
                if (CanWarn) Log.Warn($"[VideoHotSwitch] Staging open failed: {openErr}");
                return VideoHotSwitchResult.Failed;
            }

            if (stagingDemuxer.IsLive || stagingDemuxer.IsHLSLive)
                return VideoHotSwitchResult.Ineligible;

            foreach (var embStream in stagingDemuxer.VideoStreams)
                embStream.ExternalStream = extVideo;

            var stagingVideo = decoder.SuggestVideo(stagingDemuxer.VideoStreams);
            if (stagingVideo == null)
                return VideoHotSwitchResult.Failed;

            stagingDemuxer.EnableStream(stagingVideo);

            const int maxRelocations = 2;
            const long minForwardPrebufferTicks = 1_500L * 10_000;
            const long tailGuardTicks = 2_000L * 10_000;
            const long pausedPrebufferTicks = 500L * 10_000;
            const long maxBackwardPrebufferTicks = 6_000L * 10_000;

            for (int attempt = 0; attempt <= maxRelocations; attempt++)
            {
                if (cancellationToken.IsCancellationRequested || IsDisposed)
                    return VideoHotSwitchResult.Cancelled;
                if (status is not (Status.Playing or Status.Paused) || taskOpenAsyncRuns)
                    return VideoHotSwitchResult.Cancelled;

                int genBefore = Volatile.Read(ref seekGeneration);
                bool isPlayingNow = status == Status.Playing;
                long curTimeTicks = Math.Max(0, Volatile.Read(ref curTime));
                long durationTicks = duration > 0 ? duration : stagingDemuxer.Duration;
                double curSpeed = double.IsFinite(speed) && speed > 0 ? speed : 1.0;
                long leadTicks = Demuxer.ComputeStagingLeadTicks(curSpeed);
                bool tryForward = isPlayingNow && (durationTicks <= 0 || curTimeTicks + leadTicks < durationTicks - tailGuardTicks);
                bool alignedOnForwardKeyframe = false;

                if (tryForward)
                {
                    long fwdTargetTicks = stagingDemuxer.StartTime + curTimeTicks + leadTicks;
                    int sret = stagingDemuxer.Seek(fwdTargetTicks, forward: true, streamIndex: -1, cancellationToken: cancellationToken, failure: out _);
                    if (cancellationToken.IsCancellationRequested)
                        return VideoHotSwitchResult.Cancelled;

                    if (sret >= 0)
                    {
                        if (!PrebufferStaging(stagingDemuxer, minForwardPrebufferTicks, genBefore, cancellationToken, out var prebufResult))
                            return prebufResult;

                        if (Volatile.Read(ref seekGeneration) != genBefore)
                        {
                            if (attempt < maxRelocations) continue;
                            return VideoHotSwitchResult.Cancelled;
                        }

                        var firstPkt = stagingDemuxer.VideoPackets.Peek();
                        long keyPtsTicks = -1;
                        if (firstPkt != null)
                        {
                            long rawPts = firstPkt->pts != NoTs ? firstPkt->pts : firstPkt->dts;
                            if (rawPts != NoTs)
                                keyPtsTicks = (long)(rawPts * stagingVideo.Timebase) - stagingDemuxer.StartTime;
                        }

                        long liveCurTicks = Math.Max(0, Volatile.Read(ref curTime));
                        if (firstPkt != null && Demuxer.ShouldWaitForForwardKeyframe(keyPtsTicks, liveCurTicks, curSpeed))
                        {
                            long commitLeadTicks = (long)(Demuxer.MinForwardKeyframeWaitTicks * curSpeed);
                            bool waitBroken = false;
                            while (true)
                            {
                                if (cancellationToken.IsCancellationRequested || IsDisposed)
                                    return VideoHotSwitchResult.Cancelled;
                                if (status == Status.Paused)
                                {
                                    waitBroken = true;
                                    break;
                                }
                                if (status != Status.Playing || taskOpenAsyncRuns)
                                    return VideoHotSwitchResult.Cancelled;
                                if (Volatile.Read(ref seekGeneration) != genBefore)
                                {
                                    waitBroken = true;
                                    break;
                                }

                                curSpeed = double.IsFinite(speed) && speed > 0 ? speed : 1.0;
                                commitLeadTicks = (long)(Demuxer.MinForwardKeyframeWaitTicks * curSpeed);
                                liveCurTicks = Math.Max(0, Volatile.Read(ref curTime));
                                if (liveCurTicks >= keyPtsTicks - commitLeadTicks)
                                    break;

                                Thread.Sleep(15);
                            }

                            if (waitBroken)
                            {
                                if (Volatile.Read(ref seekGeneration) != genBefore)
                                {
                                    if (attempt < maxRelocations) continue;
                                    return VideoHotSwitchResult.Cancelled;
                                }
                                // Transitioned to paused while waiting for the forward keyframe; fall back to backward seek below.
                                isPlayingNow = status == Status.Playing;
                            }
                            else
                            {
                                alignedOnForwardKeyframe = true;
                            }
                        }
                    }
                }

                if (!alignedOnForwardKeyframe)
                {
                    curTimeTicks = Math.Max(0, Volatile.Read(ref curTime));
                    long backTargetTicks = stagingDemuxer.StartTime + curTimeTicks;
                    int sret = stagingDemuxer.Seek(backTargetTicks, forward: false, streamIndex: -1, cancellationToken: cancellationToken, failure: out _);
                    if (cancellationToken.IsCancellationRequested)
                        return VideoHotSwitchResult.Cancelled;
                    if (sret < 0)
                        return VideoHotSwitchResult.Failed;

                    long firstPktPts = -1;
                    var prePeek = stagingDemuxer.VideoPackets.Peek();
                    if (prePeek != null)
                    {
                        long rawPts = prePeek->pts != NoTs ? prePeek->pts : prePeek->dts;
                        if (rawPts != NoTs)
                            firstPktPts = (long)(rawPts * stagingVideo.Timebase) - stagingDemuxer.StartTime;
                    }

                    long gopGapTicks = firstPktPts >= 0 && curTimeTicks > firstPktPts ? curTimeTicks - firstPktPts : 0;
                    long desiredTail = isPlayingNow ? minForwardPrebufferTicks : pausedPrebufferTicks;
                    long desiredBuffer = Math.Clamp(gopGapTicks + desiredTail, desiredTail, maxBackwardPrebufferTicks);

                    if (!PrebufferStaging(stagingDemuxer, desiredBuffer, genBefore, cancellationToken, out var prebufResult))
                        return prebufResult;

                    if (Volatile.Read(ref seekGeneration) != genBefore)
                    {
                        if (attempt < maxRelocations) continue;
                        return VideoHotSwitchResult.Cancelled;
                    }
                }

                // Phase 2: millisecond-level atomic swap (zero network I/O, audio pipeline untouched).
                bool retryForSeek = false;
                lock (seeks)
                {
                    if (taskSeekRuns || !seeks.IsEmpty)
                        retryForSeek = true;
                }
                if (retryForSeek || Volatile.Read(ref seekGeneration) != genBefore)
                {
                    if (attempt < maxRelocations) continue;
                    return VideoHotSwitchResult.Cancelled;
                }

                if (cancellationToken.IsCancellationRequested || IsDisposed || taskOpenAsyncRuns)
                    return VideoHotSwitchResult.Cancelled;

                bool commitAsPlaying;
                lock (lockActions)
                {
                    if (cancellationToken.IsCancellationRequested || IsDisposed || taskOpenAsyncRuns)
                        return VideoHotSwitchResult.Cancelled;
                    if (status is not (Status.Playing or Status.Paused))
                        return VideoHotSwitchResult.Cancelled;
                    commitAsPlaying = status == Status.Playing;
                }

                if (commitAsPlaying)
                {
                    var oldExtVideo = Playlist?.Selected?.ExternalVideoStream;
                    bool committed = false;
                    bool adopted = false;
                    videoHotSwitchCommitted = false;
                    videoHotSwitchAck.Reset();
                    videoHotSwitchDone.Reset();
                    videoHotSwitchPending = true;
                    try
                    {
                        if (!videoHotSwitchAck.Wait(300) && taskPlayRuns)
                        {
                            if (CanWarn) Log.Warn("[VideoHotSwitch] Timed out waiting for playback thread barrier ack");
                            return VideoHotSwitchResult.Failed;
                        }

                        if (cancellationToken.IsCancellationRequested || IsDisposed || status != Status.Playing || taskOpenAsyncRuns)
                            return VideoHotSwitchResult.Cancelled;

                        lock (seeks)
                        {
                            if (taskSeekRuns || !seeks.IsEmpty)
                                return VideoHotSwitchResult.Cancelled;
                        }

                        VideoDecoder.Pause();
                        VideoDemuxer.Pause();
                        var oldVideoStream = VideoDemuxer.VideoStream;
                        VideoDecoder.Dispose(); // Never call ClearScreen during hot swap.

                        lock (VideoDemuxer.lockActions)
                        lock (VideoDemuxer.lockFmtCtx)
                            adopted = VideoDemuxer.AdoptFrom(stagingDemuxer);

                        if (!adopted)
                        {
                            bool restored = oldVideoStream != null && !VideoDemuxer.Disposed && VideoDecoder.Open(oldVideoStream);
                            return restored ? VideoHotSwitchResult.Failed : VideoHotSwitchResult.Ineligible;
                        }

                        if (!VideoDecoder.Open(VideoDemuxer.VideoStream))
                            return VideoHotSwitchResult.Ineligible;

                        VideoDecoder.Speed = speed;
                        VideoDemuxer.Start();
                        VideoDecoder.Start();

                        long catchupDeadlineMs = Environment.TickCount64 + 400;
                        while (Environment.TickCount64 < catchupDeadlineMs)
                        {
                            if (cancellationToken.IsCancellationRequested || IsDisposed || status != Status.Playing)
                                break;

                            var nextFrame = vFrames.PeekNext();
                            if (nextFrame != null)
                            {
                                long liveNow = ResolveHotSwitchLiveClockTicks(ExternalAudioClock, Volatile.Read(ref curTime));
                                long minKeep = liveNow - 60L * 10_000;
                                if (nextFrame.Timestamp < minKeep && Environment.TickCount64 < catchupDeadlineMs - 40)
                                {
                                    vFrames.TryDequeue(out _);
                                    continue;
                                }
                                break;
                            }

                            if (VideoDecoder.Status == MediaFramework.Status.Ended)
                                break;

                            Thread.Sleep(2);
                        }

                        committed = true;
                    }
                    finally
                    {
                        videoHotSwitchCommitted = committed;
                        videoHotSwitchPending = false;
                        videoHotSwitchDone.Set();
                    }

                    if (!committed)
                        return VideoHotSwitchResult.Failed;

                    FinalizeVideoHotSwitch(extVideo, oldExtVideo);
                    return VideoHotSwitchResult.Succeeded;
                }
                else
                {
                    var oldExtVideo = Playlist?.Selected?.ExternalVideoStream;
                    long targetTicks = Math.Max(0, Volatile.Read(ref curTime));
                    bool renderIdleStopped = false;
                    bool committed = false;
                    try
                    {
                        Renderer.RenderIdleStop();
                        renderIdleStopped = true;

                        if (cancellationToken.IsCancellationRequested || IsDisposed || status != Status.Paused || taskOpenAsyncRuns)
                            return VideoHotSwitchResult.Cancelled;

                        lock (seeks)
                        {
                            if (taskSeekRuns || !seeks.IsEmpty)
                                return VideoHotSwitchResult.Cancelled;
                        }

                        VideoDecoder.Pause();
                        VideoDemuxer.Pause();
                        var oldVideoStream = VideoDemuxer.VideoStream;
                        VideoDecoder.Dispose(); // Never call ClearScreen during hot swap.

                        bool adopted;
                        lock (VideoDemuxer.lockActions)
                        lock (VideoDemuxer.lockFmtCtx)
                            adopted = VideoDemuxer.AdoptFrom(stagingDemuxer);

                        if (!adopted)
                        {
                            bool restored = oldVideoStream != null && !VideoDemuxer.Disposed && VideoDecoder.Open(oldVideoStream);
                            return restored ? VideoHotSwitchResult.Failed : VideoHotSwitchResult.Ineligible;
                        }

                        if (!VideoDecoder.Open(VideoDemuxer.VideoStream))
                            return VideoHotSwitchResult.Ineligible;

                        VideoDecoder.Speed = speed;

                        if (decoder.GetVideoFrame(targetTicks, cancellationToken, out _) >= 0 && vFrames.PeekNext() is { } upgraded)
                        {
                            vFrames.TryDequeue(out _);
                            Renderer.RenderRequest(upgraded);
                        }
                        else
                        {
                            ShowOneFrame();
                        }

                        VideoDemuxer.Start();
                        VideoDecoder.Start();
                        decoder.PauseOnQueueFull();
                        committed = true;
                    }
                    finally
                    {
                        if (renderIdleStopped)
                            Renderer.RenderIdleStart(true);
                    }

                    if (!committed)
                        return VideoHotSwitchResult.Failed;

                    FinalizeVideoHotSwitch(extVideo, oldExtVideo);
                    return VideoHotSwitchResult.Succeeded;
                }
            }

            return VideoHotSwitchResult.Cancelled;
        }
        catch (Exception ex)
        {
            if (CanWarn) Log.Warn($"[VideoHotSwitch] Unexpected error: {ex.Message}");
            return cancellationToken.IsCancellationRequested ? VideoHotSwitchResult.Cancelled : VideoHotSwitchResult.Failed;
        }
        finally
        {
            stagingDemuxer?.Dispose();
            Interlocked.Exchange(ref videoHotSwitchActive, 0);
        }
    }

    bool IsEligibleForVideoHotSwitch()
        => !IsDisposed
           && Video.IsOpened
           && VideoDemuxer != null
           && !VideoDemuxer.Disposed
           && !VideoDemuxer.IsLive
           && !VideoDemuxer.IsHLSLive
           && !AudioDecoder.OnVideoDemuxer
           && !SubtitlesDecoder.OnVideoDemuxer
           && !DataDecoder.OnVideoDemuxer
           && status is Status.Playing or Status.Paused
           && !ReversePlayback
           && !Config.Playback.ZeroLatency
           && !taskOpenAsyncRuns;

    bool PrebufferStaging(
        Demuxer staging,
        long minBufferedTicks,
        int genBefore,
        CancellationToken cancellationToken,
        out VideoHotSwitchResult failureResult)
    {
        failureResult = VideoHotSwitchResult.Succeeded;
        staging.Start();

        long deadlineMs = Environment.TickCount64 + 8_000;
        while (Environment.TickCount64 < deadlineMs)
        {
            if (cancellationToken.IsCancellationRequested || IsDisposed)
            {
                staging.Pause();
                failureResult = VideoHotSwitchResult.Cancelled;
                return false;
            }
            if (Volatile.Read(ref seekGeneration) != genBefore)
            {
                staging.Pause();
                return true;
            }
            if (staging.BufferedDuration >= minBufferedTicks
                || staging.Status is MediaFramework.Status.Ended or MediaFramework.Status.QueueFull
                || !staging.IsRunning)
                break;

            Thread.Sleep(15);
        }

        staging.Pause();
        if (cancellationToken.IsCancellationRequested || IsDisposed)
        {
            failureResult = VideoHotSwitchResult.Cancelled;
            return false;
        }
        if (staging.ReadFailure != null || staging.VideoPackets.IsEmpty)
        {
            failureResult = VideoHotSwitchResult.Failed;
            return false;
        }
        if (staging.BufferedDuration < minBufferedTicks
            && staging.Status is not (MediaFramework.Status.Ended or MediaFramework.Status.QueueFull))
        {
            failureResult = VideoHotSwitchResult.Failed;
            return false;
        }

        return true;
    }

    void FinalizeVideoHotSwitch(ExternalVideoStream extVideo, ExternalVideoStream oldExtVideo)
    {
        if (oldExtVideo != null && !ReferenceEquals(oldExtVideo, extVideo))
            oldExtVideo.Enabled = false;
        extVideo.Enabled = true;

        if (Playlist?.Selected != null)
            Playlist.Selected.ExternalVideoStream = extVideo;
        if (VideoDemuxer.Duration > 0 && duration != VideoDemuxer.Duration)
        {
            duration = VideoDemuxer.Duration;
            UI(() => Duration = duration);
        }

        Video.Refresh();
        UIAll();
        OnOpenExternalVideoStreamCompleted(new OpenExternalVideoStreamCompletedArgs(extVideo, oldExtVideo));
    }

    /// <summary>
    /// Opens an external stream (audio/subtitles/video) without blocking
    /// You can get the results from <see cref="OpenExternalAudioStreamCompleted"/>, <see cref="OpenExternalVideoStreamCompleted"/>, <see cref="OpenExternalSubtitlesStreamCompleted"/>
    /// </summary>
    /// <param name="extStream">The external stream to open</param>
    /// <param name="resync">Whether to force resync with other streams</param>
    /// <param name="defaultAudio">Whether to open the default audio stream from plugin suggestions</param>
    public void OpenAsync(ExternalStream extStream, bool resync = true, bool defaultAudio = true)
        => OpenAsyncPush(extStream, resync, defaultAudio);

    /// <summary>
    /// Opens an embedded stream (audio/subtitles/video)
    /// </summary>
    /// <param name="stream">An existing Player's media stream</param>
    /// <param name="resync">Whether to force resync with other streams</param>
    /// <param name="defaultAudio">Whether to re-suggest audio based on the new video stream (has effect only on VideoStream)</param>
    /// <returns></returns>
    public StreamOpenedArgs Open(StreamBase stream, bool resync = true, bool defaultAudio = true)
    {
        if (stream is VideoStream)
        {
            lock (stepSeekLock)
                return OpenStreamInternal(stream, resync, defaultAudio);
        }

        return OpenStreamInternal(stream, resync, defaultAudio);
    }
    public StreamOpenedArgs OpenStreamInternal(StreamBase stream, bool resync = true, bool defaultAudio = true)
    {
        // TBR: There is no logic of Initiliaze (at least as a switch?*) or close of the current stream

        StreamOpenedArgs args = new();

        try
        {
            long delay = DateTime.UtcNow.Ticks;
            long fromEnd = duration - curTime;

            if (stream.Demuxer.Type == MediaType.Video)
            {
                isVideoSwitch = true;
                requiresBuffering = true;
            }

            if (stream is AudioStream astream)
            {
                Audio.SetEnabled(true);
                args = decoder.OpenAudioStream(astream);
            }
            else if (stream is VideoStream vstream)
                args = decoder.OpenVideoStream(vstream, defaultAudio);
            else if (stream is SubtitlesStream sstream)
            {
                Subtitles.SetEnabled(true);
                args = decoder.OpenSubtitlesStream(sstream);
            }
            else if (stream is DataStream dstream)
            {
                Data.SetEnabled(true);
                args = decoder.OpenDataStream(dstream);
            }

            if (resync && (Duration > 0 || stream.Demuxer.IsHLSLive))
            {
                // Wait for at least X packets before seek to update the HLS context first_time
                if (stream.Demuxer.IsHLSLive)
                {
                    var curDemuxer = stream.Demuxer;

                    int retries = 1000; // 20sec ? | For audio check also VideoPackets
                    while (stream.Demuxer.IsRunning && stream.Demuxer.GetPacketsPtr(stream.Type).Count < 3 && retries-- > 0)
                        Thread.Sleep(20);

                    ReSync(stream, (int)((duration - fromEnd - (DateTime.UtcNow.Ticks - delay)) / 10000));
                }
                else
                    ReSync(stream, (int) (curTime / 10000), true);
            }
            else
                isVideoSwitch = false;

            return args;

        } catch (Exception e)
        {
            args.Error = !args.Success ? args.Error + "\r\n" + e.Message : e.Message;
            return args;
        } finally
        {
            if (stream is VideoStream)
                OnOpenVideoStreamCompleted((OpenVideoStreamCompletedArgs)args);
            else if (stream is AudioStream)
                OnOpenAudioStreamCompleted((OpenAudioStreamCompletedArgs)args);
            else if (stream is SubtitlesStream)
                OnOpenSubtitlesStreamCompleted((OpenSubtitlesStreamCompletedArgs)args);
            else
                OnOpenDataStreamCompleted((OpenDataStreamCompletedArgs)args);
        }
    }

    /// <summary>
    /// Opens an embedded stream (audio/subtitles/video) without blocking
    /// You can get the results from <see cref="OpenAudioStreamCompleted"/>, <see cref="OpenVideoStreamCompleted"/>, <see cref="OpenSubtitlesStreamCompleted"/>
    /// </summary>
    /// <param name="stream">An existing Player's media stream</param>
    /// <param name="resync">Whether to force resync with other streams</param>
    /// <param name="defaultAudio">Whether to re-suggest audio based on the new video stream (has effect only on VideoStream)</param>
    public void OpenAsync(StreamBase stream, bool resync = true, bool defaultAudio = true)
        => OpenAsyncPush(stream, resync, defaultAudio);

    /// <summary>
    /// Gets a session that can be re-opened later on with <see cref="Open(Session)"/>
    /// </summary>
    /// <param name="item">The current selected playlist item if null</param>
    /// <returns></returns>
    public Session GetSession(PlaylistItem item = null)
        => Playlist.Selected != null && (item == null || item.Index == Playlist.Selected.Index)
        ? GetCurrentSession()
        : item != null && item.GetTag(playerSessionTag) != null ? (Session)item.GetTag(playerSessionTag) : null;
    string playerSessionTag = "_session";
    private Session GetCurrentSession()
    {
        Session session     = new();
        var item            = Playlist.Selected;

        session.Url         = Playlist.Url;
        session.PlaylistItem= item.Index;

        if (item.ExternalAudioStream != null)
            session.ExternalAudioStream = item.ExternalAudioStream.Index;

        if (item.ExternalVideoStream != null)
            session.ExternalVideoStream = item.ExternalVideoStream.Index;

        if (item.ExternalSubtitlesStream != null)
            session.ExternalSubtitlesUrl = item.ExternalSubtitlesStream.Url;
        else if (decoder.SubtitlesStream != null)
            session.SubtitlesStream = decoder.SubtitlesStream.StreamIndex;

        if (decoder.AudioStream != null)
            session.AudioStream = decoder.AudioStream.StreamIndex;

        if (decoder.VideoStream != null)
            session.VideoStream = decoder.VideoStream.StreamIndex;

        session.CurTime         = CurTime;
        session.AudioDelay      = Audio.Delay;
        session.SubtitlesDelay  = Subtitles.Delay;

        return session;
    }

    public void OpenNextItem()
        => OpenNextPrevItem(Playlist.NextItem);

    public void OpenPrevItem()
        => OpenNextPrevItem(Playlist.PrevItem);

    internal void OpenNextPrevItem(PlaylistItem item)
    {
        if (item == null)
            return;

        if (item.OpenedCounter > 0)
        {
            var session = GetSession(item);
            session.isReopen = true;
            session.CurTime = 0;

            // TBR: in case of disabled audio/video/subs it will save the session with them to be disabled

            // TBR: This can cause issues and it might not useful either
            //if (session.CurTime < 60 * (long)1000 * 10000)
            //    session.CurTime = 0;

            OpenAsync(session);
        }
        else
            OpenAsync(item);
    }

    internal void ReSync(StreamBase stream, int syncMs = -1, bool accurate = false)
    {
        /* TODO
         * TBR: Audio only might have issues
         * HLS live resync on stream switch should be from the end not from the start (could have different cache/duration)
         */

        if (stream == null) return;
        //if (stream == null || (syncMs == 0 || (syncMs == -1 && decoder.GetCurTimeMs() == 0))) return; // Avoid initial open resync?

        if (stream.Demuxer.Type == MediaType.Video)
        {
            isVideoSwitch       = true;
            isAudioSwitch       = true;
            isSubsSwitch        = true;
            isDataSwitch        = true;
            requiresBuffering   = true;

            decoder.PauseDecoders();
            if (accurate && Video.IsOpened)
            {
                decoder.Seek(syncMs, false, false);
                decoder.GetVideoFrame(syncMs * (long)10000); // TBR: syncMs should not be -1 here
            }
            else
                decoder.Seek(syncMs, false, false);

            isAudioSwitch   = false;
            isVideoSwitch   = false;
            sFramePrev      = null;
            isSubsSwitch    = false;
            dFrame          = null;
            isDataSwitch    = false;

            if (!IsPlaying)
            {
                decoder.PauseDecoders();
                decoder.GetVideoFrame();
                ShowOneFrame();
            }
            else
            {
                Renderer.SubsDispose();
                Subtitles.ClearSubsText();
            }
        }
        else
        {
            if (stream.Demuxer.Type == MediaType.Audio)
            {
                bool fromAudioSwitch = isAudioSwitch;
                StopScreamerVASDAudio();

                long audioSyncMs = (!VideoDemuxer.Disposed && VideoDemuxer.hlsCtx != null)
                    ? VideoDemuxer.CurPackets.FirstTimestamp / 10000
                    : (syncMs >= 0 ? syncMs : -1);

                isAudioSwitch = true;
                try
                {
                    decoder.SeekAudio(audioSyncMs);
                }
                finally
                {
                    isAudioSwitch = fromAudioSwitch;
                }

                if (!fromAudioSwitch && ShouldStartAudioScreamerAfterOpen(
                        status,
                        requiresBuffering,
                        ExternalAudioActive,
                        Audio.IsOpenedRealtime,
                        Audio.Enabled,
                        decoder.VideoStream != null))
                    StartScreamerVASDAudio();
                
            }
            else if (stream.Demuxer.Type == MediaType.Subs)
            {
                if (SubtitlesDecoder.HasLyrics)
                {
                    if (!IsPlaying)
                        Subtitles.UpdateLyrics(CurTime);
                    return;
                }

                isSubsSwitch = true;
                decoder.SeekSubtitles();
                Renderer.SubsDispose();
                sFramePrev = null;
                Subtitles.ClearSubsText();
                isSubsSwitch = false;
            }
            else
            {
                isDataSwitch = true;
                decoder.SeekData();
                dFrame = null;
                isDataSwitch = false;
            }

            if (IsPlaying)
            {
                stream.Demuxer.Start();
                decoder.GetDecoderPtr(stream.Type).Start();
            }
        }
    }
    #endregion

    #region OpenAsync Implementation
    private void OpenAsync()
    {
        lock (lockActions)
            if (taskOpenAsyncRuns)
                return;

        taskOpenAsyncRuns = true;

        Task.Run(() =>
        {
            if (IsDisposed)
                return;

            while (true)
            {
                if (openInputs.TryPop(out var data))
                {
                    openInputs.Clear();
                    decoder.Interrupt = true;
                    OpenInternal(data.url_iostream, data.defaultPlaylistItem, data.defaultVideo, data.defaultAudio, data.defaultSubtitles);
                }
                else if (openSessions.TryPop(out data))
                {
                    openSessions.Clear();
                    decoder.Interrupt = true;
                    Open(data.session);
                }
                else if (openItems.TryPop(out data))
                {
                    openItems.Clear();
                    decoder.Interrupt = true;
                    Open(data.playlistItem, data.defaultVideo, data.defaultAudio, data.defaultSubtitles);
                }
                else if (openVideo.TryPop(out data))
                {
                    openVideo.Clear();
                    if (data.extStream != null)
                        Open(data.extStream, data.resync, data.defaultAudio);
                    else
                        Open(data.stream, data.resync, data.defaultAudio);
                }
                else if (openAudio.TryPop(out data))
                {
                    openAudio.Clear();
                    if (data.extStream != null)
                        Open(data.extStream, data.resync);
                    else
                        Open(data.stream, data.resync);
                }
                else if (openSubtitles.TryPop(out data))
                {
                    openSubtitles.Clear();
                    if (data.url_iostream != null)
                        OpenSubtitles(data.url_iostream.ToString());
                    else if (data.extStream != null)
                        Open(data.extStream, data.resync);
                    else if (data.stream != null)
                        Open(data.stream, data.resync);
                }
                else
                {
                    lock (lockActions)
                    {
                        if (openInputs.IsEmpty && openSessions.IsEmpty && openItems.IsEmpty && openVideo.IsEmpty && openAudio.IsEmpty && openSubtitles.IsEmpty)
                        {
                            taskOpenAsyncRuns = false;
                            break;
                        }
                    }
                }
            }
        });
    }

    private void OpenAsyncPush(object url_iostream, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true, bool forceSubtitles = false)
    {
        lock (lockActions)
        {
            if (url_iostream is string url_iostream_str)
            {
                // convert Windows lnk file to targetPath
                if (Path.GetExtension(url_iostream_str).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    var targetPath = GetLnkTargetPath(url_iostream_str);
                    if (targetPath != null)
                        url_iostream = targetPath;
                }
            }

            if ((url_iostream is string) && (forceSubtitles || ExtensionsSubtitles.Contains(GetUrlExtention(url_iostream.ToString()))))
            {
                OnOpening(new() { Url = url_iostream.ToString(), IsSubtitles = true});
                openSubtitles.Push(new OpenAsyncData(url_iostream));
            }
            else
            {
                Interlocked.Increment(ref openCancellationVersion);
                decoder.Interrupt = true;

                if (url_iostream is string)
                    OnOpening(new() { Url = url_iostream.ToString() });
                else
                    OnOpening(new() { IOStream = (Stream)url_iostream });

                openInputs.Push(new OpenAsyncData(url_iostream, defaultPlaylistItem, defaultVideo, defaultAudio, defaultSubtitles));
            }

            OpenAsync();
        }
    }
    private void OpenAsyncPush(Session session)
    {
        lock (lockActions)
        {
            if (!openInputs.IsEmpty)
                return;

            Interlocked.Increment(ref openCancellationVersion);
            decoder.Interrupt = true;
            openSessions.Clear();
            openSessions.Push(new OpenAsyncData(session));

            OpenAsync();
        }
    }
    private void OpenAsyncPush(PlaylistItem playlistItem, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
    {
        lock (lockActions)
        {
            if (!openInputs.IsEmpty || !openSessions.IsEmpty)
                return;

            Interlocked.Increment(ref openCancellationVersion);
            decoder.Interrupt = true;
            openItems.Push(new OpenAsyncData(playlistItem, defaultVideo, defaultAudio, defaultSubtitles));

            OpenAsync();
        }
    }
    private void OpenAsyncPush(ExternalStream extStream, bool resync = true, bool defaultAudio = true, int streamIndex = -1)
    {
        lock (lockActions)
        {
            if (!openInputs.IsEmpty || !openItems.IsEmpty || !openSessions.IsEmpty)
                return;

            if (extStream is ExternalAudioStream)
            {
                openAudio.Clear();
                openAudio.Push(new OpenAsyncData(extStream, resync, false, streamIndex));
            }
            else if (extStream is ExternalVideoStream)
            {
                openVideo.Clear();
                openVideo.Push(new OpenAsyncData(extStream, resync, defaultAudio, streamIndex));
            }
            else
            {
                openSubtitles.Clear();
                openSubtitles.Push(new OpenAsyncData(extStream, resync, false, streamIndex));
            }

            OpenAsync();
        }
    }
    private void OpenAsyncPush(StreamBase stream, bool resync = true, bool defaultAudio = true)
    {
        lock (lockActions)
        {
            if (!openInputs.IsEmpty || !openItems.IsEmpty || !openSessions.IsEmpty)
                return;

            if (stream is AudioStream)
            {
                openAudio.Clear();
                openAudio.Push(new OpenAsyncData(stream, resync));
            }
            else if (stream is VideoStream)
            {
                openVideo.Clear();
                openVideo.Push(new OpenAsyncData(stream, resync, defaultAudio));
            }
            else
            {
                openSubtitles.Clear();
                openSubtitles.Push(new OpenAsyncData(stream, resync));
            }

            OpenAsync();
        }
    }

    ConcurrentStack<OpenAsyncData> openInputs   = new();
    ConcurrentStack<OpenAsyncData> openSessions = new();
    ConcurrentStack<OpenAsyncData> openItems    = new();
    ConcurrentStack<OpenAsyncData> openVideo    = new();
    ConcurrentStack<OpenAsyncData> openAudio    = new();
    ConcurrentStack<OpenAsyncData> openSubtitles= new();
    #endregion
}

public enum VideoHotSwitchResult
{
    Succeeded,
    Ineligible,
    Cancelled,
    Failed,
}

public class OpeningArgs
{
    public string       Url;
    public Stream       IOStream;
    public bool         IsSubtitles;
}

public class OpenCompletedArgs
{
    public string       Url;
    public Stream       IOStream;
    public string       Error;
    public bool         Success => Error == null;
    public bool         IsSubtitles;

    public OpenCompletedArgs(string url = null, Stream iostream = null, string error = null, bool isSubtitles = false) { Url = url; IOStream = iostream; Error = error; IsSubtitles = isSubtitles; }
}

class OpenAsyncData
{
    public object url_iostream;
    public Session session;
    public PlaylistItem playlistItem;
    public ExternalStream extStream;
    public int streamIndex;
    public StreamBase stream;
    public bool resync;
    public bool defaultPlaylistItem;
    public bool defaultAudio;
    public bool defaultVideo;
    public bool defaultSubtitles;

    public OpenAsyncData(object url_iostream, bool defaultPlaylistItem = true, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
        { this.url_iostream = url_iostream; this.defaultPlaylistItem = defaultPlaylistItem; this.defaultVideo = defaultVideo; this.defaultAudio = defaultAudio; this.defaultSubtitles = defaultSubtitles; }
    public OpenAsyncData(Session session) => this.session = session;
    public OpenAsyncData(PlaylistItem playlistItem, bool defaultVideo = true, bool defaultAudio = true, bool defaultSubtitles = true)
        { this.playlistItem = playlistItem; this.defaultVideo = defaultVideo; this.defaultAudio = defaultAudio; this.defaultSubtitles = defaultSubtitles; }
    public OpenAsyncData(ExternalStream extStream, bool resync = true, bool defaultAudio = true, int streamIndex = -1)
        { this.extStream = extStream; this.resync = resync; this.defaultAudio = defaultAudio; this.streamIndex = streamIndex; }
    public OpenAsyncData(StreamBase stream, bool resync = true, bool defaultAudio = true)
        { this.stream = stream; this.resync = resync; this.defaultAudio = defaultAudio; }
}
