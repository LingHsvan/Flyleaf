namespace FlyleafLib.MediaPlayer;

/// <summary>
/// External audio master clock contract injected into FlyleafLib ScreamerVASD.
/// All positions are expressed in 100-nanosecond ticks aligned to the media PTS timeline.
/// </summary>
public interface IExternalAudioClock
{
    bool IsActive { get; }
    long GetPositionTicks();
    double PlaybackRate { get; }
    bool IsDiscontinuous { get; set; }
}
