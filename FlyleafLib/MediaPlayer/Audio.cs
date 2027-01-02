using Vortice.Multimedia;
using Vortice.XAudio2;

using static Vortice.XAudio2.XAudio2;

using FlyleafLib.MediaFramework.MediaContext;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaFramework.MediaStream;

namespace FlyleafLib.MediaPlayer;

/// <summary>The format of an active XAudio2 voice.</summary>
public sealed record AudioVoiceFormat(int SampleRate, string ChannelLayout, int? BitsPerSample = null, bool? FloatingPoint = null);

/// <summary>Describes the normalized PCM format submitted to an XAudio2 source voice.</summary>
public readonly record struct AudioPcmFormatSpec(int SampleRate, int BitsPerSample, int Channels, int ChannelMask, bool IsFloat)
{
    /// <summary>Gets whether the format has positive sample rate, bit depth, and channel count.</summary>
    public bool IsValid => SampleRate > 0 && BitsPerSample > 0 && Channels > 0;
}

/// <summary>Initialization strategy chosen by <see cref="AudioVoiceLifecycle"/>.</summary>
public enum AudioVoiceInitPlan
{
    /// <summary>Skip initialization because prerequisites are not met.</summary>
    Skip,

    /// <summary>Reuse the existing XAudio2 engine, mastering voice, and source voice.</summary>
    ReuseAll,

    /// <summary>Reuse the existing XAudio2 engine and mastering voice and recreate only the source voice.</summary>
    RecreateSourceVoice,

    /// <summary>Dispose and rebuild the XAudio2 engine, mastering voice, and source voice.</summary>
    FullRebuild,
}

/// <summary>
/// Pure-logic lifecycle coordinator for XAudio2 voice creation, reuse, and decoder-driven recovery
/// (for example when switching from an external clock route back to native XAudio2 audio).
/// </summary>
public sealed class AudioVoiceLifecycle
{
    /// <summary>Gets whether an XAudio2 engine and mastering voice are currently active.</summary>
    public bool HasEngine { get; private set; }

    /// <summary>Gets whether an XAudio2 source voice is currently active.</summary>
    public bool HasSourceVoice { get; private set; }

    /// <summary>Gets the device identifier associated with the active mastering voice.</summary>
    public string ActiveDeviceId { get; private set; } = string.Empty;

    /// <summary>Gets the PCM format configured on the active source voice.</summary>
    public AudioPcmFormatSpec ActiveFormat { get; private set; }

    /// <summary>Gets whether the last voice initialization attempt failed and is latched for backoff.</summary>
    public bool HasFailedInitialization { get; private set; }

    /// <summary>Gets the normalized device identifier associated with the latched initialization failure.</summary>
    public string FailedDeviceId { get; private set; } = string.Empty;

    /// <summary>Gets the PCM format associated with the latched initialization failure.</summary>
    public AudioPcmFormatSpec FailedFormat { get; private set; }

    /// <summary>Gets whether both the engine and source voice are ready with a valid format.</summary>
    public bool IsDeviceReady => HasEngine && HasSourceVoice && ActiveFormat.IsValid;

    /// <summary>
    /// Returns true when initialization already failed for the same normalized device identifier and PCM format.
    /// </summary>
    public bool IsInitializationFailedFor(string requestedDeviceId, AudioPcmFormatSpec format)
        => HasFailedInitialization
           && format.IsValid
           && FailedFormat == format
           && string.Equals(FailedDeviceId, requestedDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>Clears the latched initialization failure so subsequent initialization attempts may proceed.</summary>
    public void ClearFailureLatch()
    {
        HasFailedInitialization = false;
        FailedDeviceId = string.Empty;
        FailedFormat = default;
    }

    /// <summary>
    /// Returns true when initialization should proceed. Format-change callbacks from an active decoder are allowed
    /// even before <c>Decoder_OpenAudioStreamCompleted</c> sets <paramref name="isOpened"/>.
    /// </summary>
    public static bool ShouldAllowInitialize(bool isOpened, bool fromFormatChanged, bool decoderActive)
        => isOpened || (fromFormatChanged && decoderActive);

    /// <summary>Selects the minimal XAudio2 voice initialization plan for the requested device and format.</summary>
    public static AudioVoiceInitPlan PlanInitialization(
        bool hasEngine,
        bool hasSourceVoice,
        string activeDeviceId,
        string requestedDeviceId,
        AudioPcmFormatSpec currentFormat,
        AudioPcmFormatSpec targetFormat,
        bool forceFullRebuild = false)
    {
        if (!targetFormat.IsValid)
            return AudioVoiceInitPlan.Skip;

        if (!hasEngine || forceFullRebuild || !string.Equals(activeDeviceId ?? string.Empty, requestedDeviceId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            return AudioVoiceInitPlan.FullRebuild;

        if (hasSourceVoice && currentFormat == targetFormat)
            return AudioVoiceInitPlan.ReuseAll;

        return AudioVoiceInitPlan.RecreateSourceVoice;
    }

    /// <summary>
    /// Executes voice initialization using <see cref="ShouldAllowInitialize"/> and <see cref="PlanInitialization"/>.
    /// Falls back from <see cref="AudioVoiceInitPlan.ReuseAll"/> and <see cref="AudioVoiceInitPlan.RecreateSourceVoice"/> to <see cref="AudioVoiceInitPlan.FullRebuild"/> on error.
    /// </summary>
    public AudioVoiceInitPlan Initialize(
        bool isOpened,
        bool fromFormatChanged,
        bool decoderActive,
        AudioPcmFormatSpec targetFormat,
        string requestedDeviceId,
        bool forceFullRebuild,
        Action onReuseAll,
        Action<AudioPcmFormatSpec> onRecreateSourceVoice,
        Action<string, AudioPcmFormatSpec> onFullRebuild)
    {
        if (!ShouldAllowInitialize(isOpened, fromFormatChanged, decoderActive))
            return AudioVoiceInitPlan.Skip;

        var plan = PlanInitialization(
            HasEngine,
            HasSourceVoice,
            ActiveDeviceId,
            requestedDeviceId,
            ActiveFormat,
            targetFormat,
            forceFullRebuild);
        if (plan == AudioVoiceInitPlan.Skip)
            return AudioVoiceInitPlan.Skip;

        string normalizedDevice = requestedDeviceId ?? string.Empty;
        try
        {
            if (plan == AudioVoiceInitPlan.ReuseAll)
            {
                try
                {
                    onReuseAll();
                }
                catch
                {
                    plan = AudioVoiceInitPlan.FullRebuild;
                    onFullRebuild(normalizedDevice, targetFormat);
                }
            }
            else if (plan == AudioVoiceInitPlan.RecreateSourceVoice)
            {
                try
                {
                    onRecreateSourceVoice(targetFormat);
                }
                catch
                {
                    plan = AudioVoiceInitPlan.FullRebuild;
                    onFullRebuild(normalizedDevice, targetFormat);
                }
            }
            else
            {
                onFullRebuild(normalizedDevice, targetFormat);
            }

            HasEngine = true;
            HasSourceVoice = true;
            ActiveDeviceId = normalizedDevice;
            ActiveFormat = targetFormat;
            ClearFailureLatch();
            return plan;
        }
        catch
        {
            ResetActiveState();
            HasFailedInitialization = true;
            FailedDeviceId = normalizedDevice;
            FailedFormat = targetFormat;
            throw;
        }
    }

    /// <summary>
    /// Ensures XAudio2 is initialized from the active decoder if <paramref name="isOpened"/> and <paramref name="enabled"/>
    /// are true while the device is not yet ready and initialization is not latched as failed for the same device and format.
    /// </summary>
    public AudioVoiceInitPlan EnsureInitializedFromDecoder(
        bool isOpened,
        bool enabled,
        bool decoderActive,
        AudioPcmFormatSpec decoderFormat,
        string requestedDeviceId,
        Action onReuseAll,
        Action<AudioPcmFormatSpec> onRecreateSourceVoice,
        Action<string, AudioPcmFormatSpec> onFullRebuild)
    {
        if (!isOpened || !enabled || IsDeviceReady || !decoderActive || !decoderFormat.IsValid)
            return AudioVoiceInitPlan.Skip;

        if (IsInitializationFailedFor(requestedDeviceId, decoderFormat))
            return AudioVoiceInitPlan.Skip;

        ClearFailureLatch();

        return Initialize(
            isOpened: true,
            fromFormatChanged: true,
            decoderActive: true,
            targetFormat: decoderFormat,
            requestedDeviceId: requestedDeviceId,
            forceFullRebuild: false,
            onReuseAll: onReuseAll,
            onRecreateSourceVoice: onRecreateSourceVoice,
            onFullRebuild: onFullRebuild);
    }

    /// <summary>Clears active engine, voice, device, and format tracking state without clearing the failure latch.</summary>
    internal void ResetActiveState()
    {
        HasEngine = false;
        HasSourceVoice = false;
        ActiveDeviceId = string.Empty;
        ActiveFormat = default;
    }

    /// <summary>Clears active engine, voice, device, format, and failure-latch tracking state.</summary>
    public void Reset()
    {
        ResetActiveState();
        ClearFailureLatch();
    }
}

/// <summary>
/// Pure-logic detector for silent XAudio2 render stalls (buffers remain queued while <c>SamplesPlayed</c> stops advancing).
/// Triggers a bounded, cooldown-gated full engine rebuild and resets its budget once live playback resumes.
/// </summary>
public struct AudioRenderStallDetector
{
    /// <summary>Duration in milliseconds that queued buffers must stay frozen before triggering recovery.</summary>
    public const long StallThresholdMs = 350;

    /// <summary>Minimum interval in milliseconds between consecutive automatic recovery rebuilds.</summary>
    public const long RecoveryCooldownMs = 1_000;

    /// <summary>Maximum consecutive automatic recovery rebuilds before stopping until samples advance again.</summary>
    public const int MaxRecoveries = 3;

    bool trackingStall;
    long stallSinceMs;
    ulong lastSamplesPlayed;
    bool hasLastSamples;
    bool hasRecovery;
    long lastRecoveryMs;
    int recoveryCount;

    /// <summary>Gets the number of consecutive stall recoveries issued since samples last advanced.</summary>
    public readonly int RecoveryCount => recoveryCount;

    /// <summary>
    /// Evaluates the latest voice state snapshot and returns true when a full XAudio2 engine rebuild should run.
    /// </summary>
    public bool Evaluate(long nowMs, uint buffersQueued, ulong samplesPlayed)
    {
        if (buffersQueued == 0)
        {
            trackingStall = false;
            lastSamplesPlayed = samplesPlayed;
            hasLastSamples = true;
            return false;
        }

        if (!hasLastSamples || samplesPlayed > lastSamplesPlayed)
        {
            if (hasLastSamples && samplesPlayed > lastSamplesPlayed)
                recoveryCount = 0;
            lastSamplesPlayed = samplesPlayed;
            hasLastSamples = true;
            trackingStall = false;
            return false;
        }

        if (!trackingStall)
        {
            trackingStall = true;
            stallSinceMs = nowMs;
            return false;
        }

        if (nowMs - stallSinceMs < StallThresholdMs)
            return false;

        if (recoveryCount >= MaxRecoveries)
            return false;

        if (hasRecovery && nowMs - lastRecoveryMs < RecoveryCooldownMs)
            return false;

        recoveryCount++;
        hasRecovery = true;
        lastRecoveryMs = nowMs;
        trackingStall = false;
        return true;
    }

    /// <summary>Clears stall tracking state and last sample baseline while keeping recovery budget and cooldown.</summary>
    public void ResetTrackingOnly()
    {
        trackingStall = false;
        stallSinceMs = 0;
        lastSamplesPlayed = 0;
        hasLastSamples = false;
    }

    /// <summary>Clears all stall tracking state, recovery budget, and cooldown.</summary>
    public void Reset()
    {
        ResetTrackingOnly();
        hasRecovery = false;
        lastRecoveryMs = 0;
        recoveryCount = 0;
    }
}

public class Audio : NotifyPropertyChanged
{
    /// <summary>The PCM format submitted to XAudio2.</summary>
    public AudioVoiceFormat SourceVoiceFormat { get; private set; }
    /// <summary>The rate and layout of the active XAudio2 mastering voice.</summary>
    public AudioVoiceFormat MasteringVoiceFormat { get; private set; }

    /// <summary>Whether audio processing is enabled for this player.</summary>
    public bool Enabled
    {
        get => decoder.audioEnabled;
        set
        {
            if (!Set(ref decoder.audioEnabled, value)) return;
            if (value) Enable(); else Disable();
        }
    }
    internal void SetEnabled(bool enabled) => Set(ref decoder.audioEnabled, enabled, true, nameof(Enabled));
    internal bool TrySetEnabledField(bool enabled)
    {
        if (decoder.audioEnabled == enabled)
            return false;
        decoder.audioEnabled = enabled;
        return true;
    }
    internal void RaiseEnabledChanged() => Raise(nameof(Enabled));
    public void Toggle() => Enabled = !Enabled;

    public event EventHandler<AudioFrame> SamplesAdded;

    #region Properties
    /// <summary>
    /// Embedded Streams
    /// </summary>
    public ObservableCollection<AudioStream>
                    Streams         => decoder?.VideoDemuxer.AudioStreams; // TBR: We miss AudioDemuxer embedded streams

    /// <summary>The currently opened audio stream. Notifies when its format is refreshed.</summary>
    public AudioStream Stream => IsOpened ? decoder.AudioStream : null;

    /// <summary>Duration of queued packets for the opened audio stream, in ticks.</summary>
    public long BufferedDuration
    {
        get => Stream?.Demuxer.AudioPackets.BufferedDuration ?? 0;
        internal set => Set(ref bufferedDuration, value);
    }
    long bufferedDuration;

    public int      StreamIndex     { get => streamIndex;       internal set => Set(ref _StreamIndex, value); }
    int _StreamIndex, streamIndex = -1;

    /// <summary>
    /// Whether the input has audio and it is configured
    /// </summary>
    public bool     IsOpened        { get => isOpened;          internal set => Set(ref _IsOpened, value); }
    internal bool   _IsOpened, isOpened;

    /// <summary>Gets whether the audio output engine and source voice are currently ready for sample submission.</summary>
    public bool IsDeviceReady
    {
        get
        {
            lock (locker)
                return !engineCriticalError && xaudio2 != null && masteringVoice != null && sourceVoice != null && waveFormat.SampleRate > 0;
        }
    }

    /// <summary>Gets whether the active XAudio2 engine reported a critical error requiring full rebuild.</summary>
    public bool HasCriticalError => engineCriticalError;

    /// <summary>Gets the formatted error from the last XAudio2 critical error callback, or null if none.</summary>
    public string LastCriticalError => Volatile.Read(ref lastCriticalError);

    /// <summary>Gets the number of buffers currently queued on the active XAudio2 source voice.</summary>
    public uint BuffersQueued
    {
        get
        {
            lock (locker)
            {
                if (engineCriticalError || sourceVoice == null)
                    return 0u;
                try { return sourceVoice.State.BuffersQueued; }
                catch { return 0u; }
            }
        }
    }

    /// <summary>Gets the total samples played reported by the active XAudio2 source voice.</summary>
    public ulong SamplesPlayed
    {
        get
        {
            lock (locker)
            {
                if (engineCriticalError || sourceVoice == null)
                    return 0UL;
                try { return sourceVoice.State.SamplesPlayed; }
                catch { return 0UL; }
            }
        }
    }

    /// <summary>Gets whether the last XAudio2 initialization attempt failed and is currently latched.</summary>
    public bool HasFailedInitialization
    {
        get
        {
            lock (locker)
                return voiceLifecycle.HasFailedInitialization;
        }
    }

    /// <summary>Gets the formatted error from the last failed XAudio2 initialization attempt, or null if none.</summary>
    public string LastInitializationError
    {
        get
        {
            lock (locker)
                return lastInitializationError;
        }
    }

    /// <summary>Clears any latched XAudio2 initialization failure so subsequent recovery attempts may retry the same device and format.</summary>
    public void ClearInitializationFailureLatch()
    {
        lock (locker)
        {
            voiceLifecycle.ClearFailureLatch();
            lastInitializationError = null;
        }
    }

    /// <summary>Disposes the active XAudio2 engine and clears failure latches so the next initialization performs a full rebuild.</summary>
    public void InvalidateEngineForFullRebuild()
    {
        lock (locker)
            DisposeCore(clearFailureLatch: true);
    }

    /// <summary>Disposes the active XAudio2 engine and immediately rebuilds it from the active decoder when format metadata is valid.</summary>
    public void ForceFullRebuildFromDecoder()
    {
        lock (locker)
        {
            DisposeCore(clearFailureLatch: true);
            if (!IsOpenedRealtime || !Enabled)
                return;

            var audioDec = decoder?.AudioDecoder;
            if (decoder?.AudioStream == null || audioDec == null || audioDec.Disposed)
                return;

            if (audioDec.SampleRate <= 0 || audioDec.ChannelLayout.nb_channels <= 0 || audioDec.SampleFormat == AVSampleFormat.None)
                return;

            InitializeCore(fromFormatChanged: true, fromDecoderRecovery: false, forceFullRebuild: true);
        }
    }

    internal bool CheckRenderStallAndRecover()
    {
        lock (locker)
        {
            if (!IsOpenedRealtime || !Enabled)
                return false;

            bool hadCritical = engineCriticalError;
            bool stalled = false;
            uint queued = 0;
            ulong played = 0;
            if (!hadCritical && sourceVoice != null)
            {
                try
                {
                    var st = sourceVoice.State;
                    queued = st.BuffersQueued;
                    played = st.SamplesPlayed;
                    stalled = renderStallDetector.Evaluate(Environment.TickCount64, queued, played);
                }
                catch (Exception ex)
                {
                    hadCritical = true;
                    MarkEngineCriticalError("CheckRenderStall", ex);
                }
            }

            if (!hadCritical && !stalled)
                return false;

            string reason = hadCritical
                ? (Volatile.Read(ref lastCriticalError) ?? "XAudio2CriticalError")
                : $"render stall (queued={queued}, played={played}, attempt={renderStallDetector.RecoveryCount}/{AudioRenderStallDetector.MaxRecoveries})";
            player.Log.Warn($"[A] Rebuilding XAudio2 engine due to {reason}");

            DisposeCore(clearFailureLatch: false);
            voiceLifecycle.ClearFailureLatch();
            lastInitializationError = null;

            var audioDec = decoder?.AudioDecoder;
            if (decoder?.AudioStream != null && audioDec != null && !audioDec.Disposed
                && audioDec.SampleRate > 0 && audioDec.ChannelLayout.nb_channels > 0 && audioDec.SampleFormat != AVSampleFormat.None)
            {
                InitializeCore(fromFormatChanged: true, fromDecoderRecovery: false, forceFullRebuild: true);
            }

            return IsDeviceReady;
        }
    }

    /// <summary>Gets whether an audio stream is opened immediately without waiting for UI-dispatched property updates.</summary>
    public bool IsOpenedRealtime
        => Volatile.Read(ref isOpened) || (decoder?.AudioStream != null && decoder.AudioDecoder != null && !decoder.AudioDecoder.Disposed);

    /// <summary>Gets the opened audio stream index immediately without waiting for UI-dispatched property updates.</summary>
    public int StreamIndexRealtime
    {
        get
        {
            int idx = Volatile.Read(ref streamIndex);
            if (idx >= 0)
                return idx;
            var st = decoder?.AudioStream;
            return st != null && decoder?.AudioDecoder != null && !decoder.AudioDecoder.Disposed ? st.StreamIndex : -1;
        }
    }

    public string   Codec           { get => codec;             internal set => Set(ref _Codec, value); }
    internal string _Codec, codec;

    ///// <summary>
    ///// Audio bitrate (Kbps)
    ///// </summary>
    public double   BitRate         { get => bitRate;           internal set => Set(ref _BitRate, value); }
    internal double _BitRate, bitRate;

    public int      Bits            { get => bits;              internal set => Set(ref _Bits, value); }
    internal int    _Bits, bits;

    public int      Channels        { get => channels;          internal set => Set(ref _Channels, value); }
    internal int    _Channels, channels;

    /// <summary>
    /// Audio player's channels out (currently 2 channels supported only)
    /// </summary>
    public int      ChannelsOut     { get; } = 2;

    public string   ChannelLayout   { get => channelLayout;     internal set => Set(ref _ChannelLayout, value); }
    internal string _ChannelLayout, channelLayout;

    ///// <summary>
    ///// Total Dropped Frames
    ///// </summary>
    public int      FramesDropped   { get => framesDropped;     internal set => Set(ref _FramesDropped, value); }
    internal int    _FramesDropped, framesDropped;

    public int      FramesDisplayed { get => framesDisplayed;   internal set => Set(ref _FramesDisplayed, value); }
    internal int    _FramesDisplayed, framesDisplayed;

    public string   SampleFormat    { get => sampleFormat;      internal set => Set(ref _SampleFormat, value); }
    internal string _SampleFormat, sampleFormat;

    /// <summary>
    /// Audio sample rate (in/out)
    /// </summary>
    public int      SampleRate      { get => sampleRate;        internal set => Set(ref _SampleRate, value); }
    internal int    _SampleRate, sampleRate;

    /// <summary>
    /// Audio delay in ticks; reset to zero when opening an audio stream.
    /// </summary>
    public long Delay
    {
        get => player.AudioDecoder.Delay;
        set
        {
            if (!IsOpened) return;
            if (Set(ref player.AudioDecoder.Delay, value))
                player.ReSync(player.decoder.AudioStream);
        }
    }
    internal void SetDelay(long delay) => Set(ref player.AudioDecoder.Delay, delay, true, nameof(Delay));

    /// <summary>
    /// Audio player's volume / amplifier (valid values 0 - no upper limit)
    /// </summary>
    public int Volume
    {
        get
        {
            lock (locker)
            {
                if (engineCriticalError || sourceVoice == null || mute)
                    return _Volume;
                try { return (int)((decimal)sourceVoice.Volume * 100); }
                catch { return _Volume; }
            }
        }
        set
        {
            if (value > Config.Audio.VolumeMax || value < 0)
                return;

            bool volumeChanged;
            bool muteChanged = false;
            lock (locker)
            {
                volumeChanged = _Volume != value;
                _Volume = value;

                if (value == 0)
                {
                    if (!mute)
                    {
                        mute = true;
                        muteChanged = true;
                    }
                    if (!engineCriticalError && sourceVoice != null)
                        try { sourceVoice.Volume = 0; } catch { }
                }
                else
                {
                    if (mute)
                    {
                        mute = false;
                        muteChanged = true;
                    }
                    if (!engineCriticalError && sourceVoice != null)
                        try { sourceVoice.Volume = Math.Max(0, value / 100.0f); } catch { }
                }
            }

            if (muteChanged)
                Raise(nameof(Mute));
            if (volumeChanged)
                Raise(nameof(Volume));
        }
    }
    int _Volume;

    /// <summary>
    /// Audio player's mute
    /// </summary>
    public bool Mute
    {
        get { lock (locker) return mute; }
        set
        {
            bool changed;
            lock (locker)
            {
                changed = mute != value;
                mute = value;
                if (!engineCriticalError && sourceVoice != null)
                    try { sourceVoice.Volume = value ? 0 : Math.Max(0, _Volume / 100.0f); } catch { }
            }

            if (changed)
                Raise(nameof(Mute));
        }
    }
    private bool mute = false;

    /// <summary>
    /// <para>Audio player's current device (available devices can be found on <see cref="Engine.Audio"/>)/></para>
    /// </summary>
    public AudioEngine.AudioEndpoint Device
    {
        get => _Device;
        set
        {
            if ((value == null && _Device == Engine.Audio.DefaultDevice) || value == _Device)
                return;

            _Device = value ?? Engine.Audio.DefaultDevice;
            RaiseUI(nameof(Device));

            Task.Run(() =>
            {
                ClearInitializationFailureLatch();
                Initialize(false);
            }); // TBR: might cause deadlock in UI #693
        }
    }
    internal AudioEngine.AudioEndpoint _Device = Engine.Audio.DefaultDevice;
    #endregion

    #region Declaration
    public Player Player => player;

    Player                  player;
    Config                  Config => player.Config;
    DecoderContext          decoder => player?.decoder;

    Action                  uiAction;
    internal readonly object
                            locker = new();

    readonly AudioVoiceLifecycle
                            voiceLifecycle = new();
    AudioRenderStallDetector
                            renderStallDetector;
    volatile bool           engineCriticalError;
    string                  lastCriticalError;
    string                  lastInitializationError;
    IXAudio2                xaudio2;
    internal IXAudio2MasteringVoice
                            masteringVoice;
    internal IXAudio2SourceVoice
                            sourceVoice;
    WaveFormatExtensible    waveFormat  = new(0, 16, 2);
    AudioBuffer             audioBuffer = new();
    double                  sourceSampleRateTb;
    double                  masterSampleRateTb;
    ulong                   submittedSamples;
    #endregion

    public void DelayAdd()      => Delay += Config.Audio.DelayOffset;
    public void DelayRemove()   => Delay -= Config.Audio.DelayOffset;
    public void DelayAdd2()     => Delay += Config.Audio.DelayOffset2;
    public void DelayRemove2()  => Delay -= Config.Audio.DelayOffset2;

    public void ToggleMute()    => Mute = !Mute;
    public void VolumeUp()
    {
        if (Volume == Config.Audio.VolumeMax) return;
        Volume = Math.Min(Volume + Config.Audio.VolumeOffset, Config.Audio.VolumeMax);
    }
    public void VolumeDown()
    {
        if (Volume == 0) return;
        Volume = Math.Max(Volume - Config.Audio.VolumeOffset, 0);
    }

    /// <summary>
    /// Reloads filters from Config.Audio.Filters (experimental)
    /// </summary>
    /// <returns>0 on success</returns>
    public int ReloadFilters() => player.AudioDecoder.ReloadFilters();

    /// <summary>
    /// <para>
    /// Updates filter's property (experimental)
    /// Note: This will not update the property value in Config.Audio.Filters
    /// </para>
    /// </summary>
    /// <param name="filterId">Filter's unique id specified in Config.Audio.Filters</param>
    /// <param name="key">Filter's property to change</param>
    /// <param name="value">Filter's property value</param>
    /// <returns>0 on success</returns>
    public int UpdateFilter(string filterId, string key, string value) => player.AudioDecoder.UpdateFilter(filterId, key, value);

    public Audio(Player player)
    {
        this.player = player;

        uiAction = () =>
        {
            StreamIndex     = streamIndex;
            IsOpened        = isOpened;
            Codec           = codec;
            BitRate         = bitRate;
            Bits            = bits;
            Channels        = channels;
            ChannelLayout   = channelLayout;
            SampleFormat    = sampleFormat;
            SampleRate      = sampleRate;

            FramesDisplayed = framesDisplayed;
            FramesDropped   = framesDropped;
            BufferedDuration = BufferedDuration;
            Raise(nameof(Stream));
        };

        Volume = Config.Audio.VolumeMax / 2;
    }

    string GetRequestedDeviceId()
        => _Device == Engine.Audio.DefaultDevice ? string.Empty : (_Device?.Id ?? string.Empty);

    static AudioPcmFormatSpec BuildDecoderFormatSpec(FlyleafLib.MediaFramework.MediaDecoder.AudioDecoder audioDec)
    {
        int bits = av_get_bytes_per_sample(audioDec.SampleFormat) * 8;
        int channels = audioDec.ChannelLayout.nb_channels;
        int mask = (int)audioDec.ChannelLayout.u.mask;
        bool isFloat = audioDec.SampleFormat == AVSampleFormat.Flt;
        return new(audioDec.SampleRate, bits, channels, mask, isFloat);
    }

    /// <summary>Ensures the audio output engine and source voice are initialized from the active decoder if not yet ready.</summary>
    public void EnsureInitializedFromDecoder()
    {
        lock (locker)
        {
            if (!IsOpenedRealtime || !Enabled || IsDeviceReady)
                return;

            var audioDec = decoder?.AudioDecoder;
            if (decoder?.AudioStream == null || audioDec == null || audioDec.Disposed)
                return;

            if (audioDec.SampleRate <= 0 || audioDec.ChannelLayout.nb_channels <= 0 || audioDec.SampleFormat == AVSampleFormat.None)
                return;

            if (engineCriticalError)
            {
                voiceLifecycle.ClearFailureLatch();
                lastInitializationError = null;
                InitializeCore(fromFormatChanged: true, fromDecoderRecovery: false, forceFullRebuild: true);
                return;
            }

            var decoderFormat = BuildDecoderFormatSpec(audioDec);
            string requestedDeviceId = GetRequestedDeviceId();
            if (!decoderFormat.IsValid || voiceLifecycle.IsInitializationFailedFor(requestedDeviceId, decoderFormat))
                return;

            InitializeCore(fromFormatChanged: true, fromDecoderRecovery: true);
        }
    }

    internal void Initialize(bool fromFormatChanged = false)
        => InitializeCore(fromFormatChanged, fromDecoderRecovery: false);

    void OnXAudio2CriticalError(object sender, Vortice.XAudio2.ErrorEventArgs e)
    {
        Volatile.Write(ref lastCriticalError, $"XAudio2CriticalError(hr=0x{(int)e.ErrorCode:X8})");
        engineCriticalError = true;
    }

    void InitializeCore(bool fromFormatChanged, bool fromDecoderRecovery, bool forceFullRebuild = false)
    {
        lock (locker)
        {
            if (Engine.Audio.Failed)
            {
                Task.Run(() => { Enabled = false; }); // Deadlock during Stop (same thread with RunThread)
                return;
            }

            var audioDec = decoder?.AudioDecoder;
            bool decoderActive = decoder?.AudioStream != null && audioDec != null && !audioDec.Disposed;
            if (!AudioVoiceLifecycle.ShouldAllowInitialize(IsOpenedRealtime, fromFormatChanged, decoderActive))
                return;

            AudioPcmFormatSpec targetFormat;
            WaveFormatExtensible targetWaveFormat;
            string channelLayoutStr;
            string sampleFormatStr;

            if (fromFormatChanged || (waveFormat.SampleRate <= 0 && decoderActive && audioDec.SampleRate > 0))
            {
                if (!decoderActive)
                    return;

                targetFormat = BuildDecoderFormatSpec(audioDec);
                targetWaveFormat = new(targetFormat.SampleRate, targetFormat.BitsPerSample, targetFormat.Channels)
                {
                    ChannelMask     = targetFormat.ChannelMask,
                    GuidSubFormat   = targetFormat.IsFloat ? SubTypeIeeeFloat : SubTypePcm
                };
                channelLayoutStr = audioDec.ChannelLayoutStr;
                sampleFormatStr  = audioDec.SampleFormat.ToString().ToLower();
            }
            else
            {
                targetWaveFormat = waveFormat;
                targetFormat = new(
                    waveFormat.SampleRate,
                    waveFormat.BitsPerSample,
                    waveFormat.Channels,
                    waveFormat.ChannelMask,
                    waveFormat.GuidSubFormat == SubTypeIeeeFloat);
                channelLayoutStr = decoderActive ? audioDec.ChannelLayoutStr : channelLayout;
                sampleFormatStr  = decoderActive ? audioDec.SampleFormat.ToString().ToLower() : sampleFormat;
            }

            if (!targetFormat.IsValid)
            {   // Possible with AllowFindStreamInfo = false
                player.Log.Error($"Audio initialization skipped: invalid format ({targetFormat.SampleRate}Hz/{targetFormat.BitsPerSample}-bit/{targetFormat.Channels}ch)");
                return;
            }

            string requestedDeviceId = GetRequestedDeviceId();

            void OnReuseAll()
            {
                ClearBuffer();
                if (engineCriticalError || sourceVoice == null || masteringVoice == null)
                    throw new InvalidOperationException("Cannot reuse XAudio2 voice in invalid or critical error state");
                sourceVoice.Start();
                sourceVoice.Volume = mute ? 0 : Math.Max(0, _Volume / 100.0f);
                if (SourceVoiceFormat == null
                    || SourceVoiceFormat.SampleRate != targetFormat.SampleRate
                    || SourceVoiceFormat.ChannelLayout != channelLayoutStr
                    || SourceVoiceFormat.BitsPerSample != targetFormat.BitsPerSample
                    || SourceVoiceFormat.FloatingPoint != targetFormat.IsFloat)
                {
                    var masterDetails = masteringVoice.VoiceDetails;
                    SetVoiceFormats(
                        new(targetFormat.SampleRate, channelLayoutStr, targetFormat.BitsPerSample, targetFormat.IsFloat),
                        new((int)masterDetails.InputSampleRate, GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)));
                }
            }

            void OnRecreateSourceVoice(AudioPcmFormatSpec _)
            {
                var oldSource = sourceVoice;
                sourceVoice = null;
                if (oldSource != null)
                {
                    try { oldSource.Stop(); } catch { }
                    try { oldSource.FlushSourceBuffers(); } catch { }
                    oldSource.Dispose();
                }

                var nextSource = xaudio2.CreateSourceVoice(targetWaveFormat, false);
                nextSource.Start();

                sourceVoice        = nextSource;
                waveFormat         = targetWaveFormat;
                submittedSamples   = 0;
                sourceSampleRateTb = 1000 * 10000.0 / waveFormat.SampleRate;
                sourceVoice.Volume = mute ? 0 : Math.Max(0, _Volume / 100.0f);

                var masterDetails = masteringVoice.VoiceDetails;
                if (CanInfo)
                    player.Log.Info("Audio source voice recreated" +
                    $"\r\nSource Voice: {waveFormat.SampleRate / 1000.0:g} kHz / {channelLayoutStr} / {waveFormat.BitsPerSample}-bit ({sampleFormatStr})");

                SetVoiceFormats(
                    new(waveFormat.SampleRate, channelLayoutStr, waveFormat.BitsPerSample, targetFormat.IsFloat),
                    new((int)masterDetails.InputSampleRate, GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)));
            }

            void OnFullRebuild(string _, AudioPcmFormatSpec __)
            {
                DisposeCore(clearFailureLatch: false);

                xaudio2 = XAudio2Create();
                if (xaudio2 == null)
                {
                    Engine.Audio.Failed = true;
                    throw new InvalidOperationException("XAudio2Create returned null");
                }
                engineCriticalError = false;
                Volatile.Write(ref lastCriticalError, null);
                xaudio2.CriticalError += OnXAudio2CriticalError;
                renderStallDetector.ResetTrackingOnly();

                if (_Device == Engine.Audio.DefaultDevice)
                {
                    try
                    {
                        masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.GameEffects, null);
                    }
                    catch (Exception)
                    {
                        try
                        {
                            masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.Other, null);
                        }
                        catch (Exception)
                        {
                            masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.Media, null);
                        }
                    }
                }
                else
                {
                    try
                    {
                        masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.GameEffects, _Device.Id);
                    }
                    catch (Exception) // Win 7/8 compatibility issue https://social.msdn.microsoft.com/Forums/en-US/4989237b-814c-4a7a-8a35-00714d36b327/xaudio2-how-to-get-device-id-for-mastering-voice?forum=windowspro-audiodevelopment
                    {
                        masteringVoice = xaudio2.CreateMasteringVoice(0, 0, AudioStreamCategory.GameEffects, @"\\?\swd#mmdevapi#" + _Device.Id.ToLower() + @"#{e6327cad-dcec-4949-ae8a-991e976a79d2}");
                    }
                }

                waveFormat  = targetWaveFormat;
                sourceVoice = xaudio2.CreateSourceVoice(waveFormat, false);
                sourceVoice.Start();

                var masterDetails = masteringVoice.VoiceDetails;

                if (CanInfo)
                    player.Log.Info("Audio initialized" +
                    $"\r\nMaster Voice: {masterDetails.InputSampleRate / 1000.0:g} kHz / {GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)} | {Device.Id}:{Device.Name}" +
                    $"\r\nSource Voice: {waveFormat.SampleRate / 1000.0:g} kHz / {channelLayoutStr} / {waveFormat.BitsPerSample}-bit ({sampleFormatStr})");

                submittedSamples      = 0;
                sourceSampleRateTb    = 1000 * 10000.0 / waveFormat.SampleRate;
                masterSampleRateTb    = 1000 * 10000.0 / masterDetails.InputSampleRate;
                masteringVoice.Volume = Config.Audio.VolumeMax / 100.0f;
                sourceVoice.Volume    = mute ? 0 : Math.Max(0, _Volume / 100.0f);
                SetVoiceFormats(
                    new(waveFormat.SampleRate, channelLayoutStr,
                        waveFormat.BitsPerSample, targetFormat.IsFloat),
                    new((int)masterDetails.InputSampleRate, GetChannelLayoutStr((ulong)masteringVoice.ChannelMask)));
            }

            try
            {
                bool effectiveForceRebuild = forceFullRebuild || engineCriticalError;
                if (fromDecoderRecovery && !effectiveForceRebuild)
                {
                    voiceLifecycle.EnsureInitializedFromDecoder(
                        isOpened: IsOpenedRealtime,
                        enabled: Enabled,
                        decoderActive: decoderActive,
                        decoderFormat: targetFormat,
                        requestedDeviceId: requestedDeviceId,
                        onReuseAll: OnReuseAll,
                        onRecreateSourceVoice: OnRecreateSourceVoice,
                        onFullRebuild: OnFullRebuild);
                }
                else
                {
                    voiceLifecycle.Initialize(
                        isOpened: IsOpenedRealtime,
                        fromFormatChanged: fromFormatChanged,
                        decoderActive: decoderActive,
                        targetFormat: targetFormat,
                        requestedDeviceId: requestedDeviceId,
                        forceFullRebuild: effectiveForceRebuild,
                        onReuseAll: OnReuseAll,
                        onRecreateSourceVoice: OnRecreateSourceVoice,
                        onFullRebuild: OnFullRebuild);
                }

                lastInitializationError = null;
            }
            catch (Exception e)
            {
                lastInitializationError = $"{e.GetType().Name}: {e.Message} (hr=0x{e.HResult:X8})";
                player.Log.Error($"Audio initialization failed ({lastInitializationError})");
                DisposeCore(clearFailureLatch: false);
            }
        }
    }
    internal void Dispose() => DisposeCore(clearFailureLatch: true);

    void DisposeCore(bool clearFailureLatch)
    {
        lock (locker)
        {
            engineCriticalError = false;
            if (clearFailureLatch)
            {
                voiceLifecycle.Reset();
                lastInitializationError = null;
                Volatile.Write(ref lastCriticalError, null);
                renderStallDetector.Reset();
            }
            else
            {
                voiceLifecycle.ResetActiveState();
                renderStallDetector.ResetTrackingOnly();
            }
            if (xaudio2 == null)
                return;

            try { xaudio2.CriticalError -= OnXAudio2CriticalError; } catch { }
            try { sourceVoice?.Dispose(); } catch { }
            try { masteringVoice?.Dispose(); } catch { }
            try { xaudio2.Dispose(); } catch { }
            xaudio2         = null;
            sourceVoice     = null;
            masteringVoice  = null;
            SetVoiceFormats(null, null);
        }
    }

    void SetVoiceFormats(AudioVoiceFormat source, AudioVoiceFormat mastering)
    {
        SourceVoiceFormat = source;
        MasteringVoiceFormat = mastering;
        RaiseUI(nameof(SourceVoiceFormat));
        RaiseUI(nameof(MasteringVoiceFormat));
    }

    /// <summary>Formats a critical XAudio2 error with its source, exception type, message, and HRESULT.</summary>
    public static string FormatCriticalError(string source, Exception ex)
        => ex == null
            ? (string.IsNullOrEmpty(source) ? "XAudio2CriticalError" : source)
            : $"{source}: {ex.GetType().Name}: {ex.Message} (hr=0x{ex.HResult:X8})";

    void MarkEngineCriticalError(string source, Exception ex)
    {
        Volatile.Write(ref lastCriticalError, FormatCriticalError(source, ex));
        engineCriticalError = true;
    }

    // TBR: Very rarely could crash the app on audio device change while playing? Requires two locks (Audio's locker and aFrame)
    // The process was terminated due to an internal error in the .NET Runtime at IP 00007FFA6725DA03 (00007FFA67090000) with exit code c0000005.
    [System.Security.SecurityCritical]
    internal bool AddSamples(AudioFrame aFrame)
    {
        EventHandler<AudioFrame> samplesAddedHandler = null;
        bool submitted = false;

        lock (locker) // required for submittedSamples only? (ClearBuffer() can be called during audio decocder circular buffer reallocation)
        {
            try
            {
                if (aFrame == null)
                    return false;

                if (sourceVoice == null || engineCriticalError)
                {
                    EnsureInitializedFromDecoder();
                    if (sourceVoice == null || engineCriticalError)
                        return false;
                }

                var audioDec = decoder?.AudioDecoder;
                int sampleBytes = audioDec != null ? audioDec.SampleBytes : 0;
                if (sampleBytes <= 0)
                    return false;

                if (CanTrace)
                    player.Log.Trace($"[A] Presenting {TicksToTime(aFrame.Timestamp)}");

                framesDisplayed++;

                ulong played = sourceVoice.State.SamplesPlayed;
                if (submittedSamples < played)
                    submittedSamples = played;
                submittedSamples += (ulong)(aFrame.dataLen / sampleBytes);

                audioBuffer.AudioDataPointer = aFrame.dataPtr;
                audioBuffer.AudioBytes       = (uint)aFrame.dataLen;
                sourceVoice.SubmitSourceBuffer(audioBuffer);
                submitted = true;
                samplesAddedHandler = SamplesAdded;
            }
            catch (Exception e) // Happens on audio device changed/removed
            {
                submittedSamples = 0;
                MarkEngineCriticalError("AddSamples", e);
                if (CanDebug)
                    player.Log.Debug($"[Audio] Submitting samples failed ({e.Message})");
            }
        }

        if (submitted && samplesAddedHandler != null)
        {
            try { samplesAddedHandler.Invoke(this, aFrame); }
            catch (Exception e)
            {
                if (CanDebug)
                    player.Log.Debug($"[Audio] SamplesAdded subscriber failed ({e.Message})");
            }
        }

        return submitted;
    }
    internal long GetBufferedDuration()
    {
        lock (locker)
        {
            if (engineCriticalError || sourceVoice == null)
                return 0;

            try
            {
                ulong played = sourceVoice.State.SamplesPlayed;
                return submittedSamples > played
                    ? (long)((submittedSamples - played) * sourceSampleRateTb)
                    : 0;
            }
            catch (Exception e)
            {
                MarkEngineCriticalError("GetBufferedDuration", e);
                return 0;
            }
        }
    }
    internal long GetDeviceDelay()
    {
        /* TODO
         * Get rid of lockers during playback
         * VBlack delay (8ms correction for now)
         * TBR: (Very rare) Possible invalid response after quick Clear Buffers?* can return huge number ~60sec and can't even restore on next clear buffer
         */
        lock (locker)
        {
            if (engineCriticalError || xaudio2 == null)
                return TimeSpan.FromMilliseconds(40).Ticks;

            try
            {
                var latency = (long)((xaudio2.PerformanceData.CurrentLatencyInSamples * masterSampleRateTb) - 8_0000);
                if (latency > TimeSpan.FromMilliseconds(500).Ticks)
                {
                    #if DEBUG
                    player.Log.Error($"!!! Device Latency nosense -> {TicksToTimeMini(latency)}");
                    #endif
                    return TimeSpan.FromMilliseconds(40).Ticks;
                }

                return latency;
            }
            catch
            {
                return TimeSpan.FromMilliseconds(40).Ticks;
            }
        }
    }
    internal void ClearBuffer()
    {
        lock (locker)
        {
            if (submittedSamples == 0 || sourceVoice == null)
                return;

            if (engineCriticalError)
            {
                submittedSamples = 0;
                return;
            }

            try
            {
                sourceVoice.Stop();
                sourceVoice.FlushSourceBuffers();
                sourceVoice.Start();
                submittedSamples = sourceVoice.State.SamplesPlayed;
            }
            catch (Exception e)
            {
                submittedSamples = 0;
                MarkEngineCriticalError("ClearBuffer", e);
                if (CanDebug)
                    player.Log.Debug($"[Audio] ClearBuffer failed ({e.Message})");
            }
        }
    }

    internal void Reset()
    {
        Volatile.Write(ref streamIndex, -1);
        codec           = null;
        bitRate         = 0;
        bits            = 0;
        channels        = 0;
        channelLayout   = null;
        sampleFormat    = null;
        Volatile.Write(ref isOpened, false);

        ClearInitializationFailureLatch();
        ClearBuffer();
        player.UIAdd(uiAction);
    }
    internal void Refresh()
    {
        if (decoder.AudioStream == null)
        {
            Reset();
            return;
        }

        ClearInitializationFailureLatch();

        Volatile.Write(ref streamIndex, decoder.AudioStream.StreamIndex);
        codec           = decoder.AudioStream.Codec;
        bits            = decoder.AudioStream.Bits;
        channels        = decoder.AudioStream.Channels;
        channelLayout   = decoder.AudioStream.ChannelLayoutStr;
        sampleFormat    = decoder.AudioStream.SampleFormatStr;
        Volatile.Write(ref isOpened, decoder.AudioDecoder != null && !decoder.AudioDecoder.Disposed);
        sampleRate      = decoder.AudioStream.SampleRate;

        framesDisplayed = 0;
        framesDropped   = 0;

        player.UIAdd(uiAction);
    }
    
    internal void Enable()
    {
        ClearInitializationFailureLatch();

        if (decoder == null || player.Status == Status.Stopped ||
            (decoder.Playlist?.Selected == null && decoder.VideoDemuxer.Disposed && decoder.AudioDemuxer.Disposed))
            return;

        bool wasPlaying = player.IsPlaying;

        decoder.OpenSuggestedAudio();

        player.ReSync(decoder.AudioStream, (int) (player.curTime / 10000), true);

        Refresh();
        player.UIAll();

        if (wasPlaying || Config.Playback.AutoPlay)
            player.Play();
    }
    internal void Disable()
    {
        if (!Volatile.Read(ref isOpened) && decoder?.AudioStream == null &&
            (decoder?.AudioDecoder == null || decoder.AudioDecoder.Disposed))
            return;

        decoder.CloseAudio();
        player.UpdateMainDemuxer(); // possible in Reset (consider close event)?
        if (!player.Video.IsOpened)
        {
            player.canPlay = false;
            player.UIAdd(() => player.CanPlay = player.CanPlay);
        }

        Reset();
        player.UIAll();
    }

    // KSDATAFORMAT_SUBTYPE_PCM | Integer PCM: U8, S16, S32
    static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT | IEEE 32-bit float: FLT
    static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
}
