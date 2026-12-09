using System.Diagnostics;

namespace JibCam.Integration;

/// <summary>Sound for a clip: stereo float frames on a running count, and where a moment falls on it.</summary>
internal interface IAudioTap
{
    /// <summary>Frames a second.</summary>
    int Rate { get; }
    /// <summary>Frames written so far.</summary>
    long Written { get; }
    /// <summary>The frame being mixed at <paramref name="timestamp"/> (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    long IndexAt(long timestamp);
    /// <summary>Copies stereo frames from <paramref name="from"/> into <paramref name="dst"/> (L, R, ...); silence for any no longer kept.</summary>
    void Read(long from, Span<float> dst);
}
