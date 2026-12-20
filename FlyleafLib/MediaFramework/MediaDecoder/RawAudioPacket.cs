namespace FlyleafLib.MediaFramework.MediaDecoder;

/// <summary>
/// Managed snapshot of a compressed audio AVPacket tapped prior to FFmpeg decoding.
/// </summary>
public readonly struct RawAudioPacket
{
    public ReadOnlyMemory<byte> Data { get; }
    public long Pts { get; }
    public long Dts { get; }
    public long Duration { get; }
    public long TimestampTicks { get; }
    public int TimeBaseNum { get; }
    public int TimeBaseDen { get; }
    public AVCodecID CodecId { get; }
    public int SampleRate { get; }
    public int Channels { get; }

    public RawAudioPacket(
        ReadOnlyMemory<byte> data,
        long pts,
        long dts,
        long duration,
        long timestampTicks,
        int timeBaseNum,
        int timeBaseDen,
        AVCodecID codecId,
        int sampleRate,
        int channels)
    {
        Data = data;
        Pts = pts;
        Dts = dts;
        Duration = duration;
        TimestampTicks = timestampTicks;
        TimeBaseNum = timeBaseNum;
        TimeBaseDen = timeBaseDen;
        CodecId = codecId;
        SampleRate = sampleRate;
        Channels = channels;
    }
}

/// <summary>
/// Callback invoked for each demuxed audio packet before FFmpeg decoding.
/// Return true when consumed externally (skips avcodec_send_packet / decoding).
/// </summary>
public delegate bool RawAudioPacketTap(in RawAudioPacket packet);
