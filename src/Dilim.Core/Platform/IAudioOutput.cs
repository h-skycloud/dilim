namespace Dilim.Core.Platform;

/// <summary>Speakers that take 16-bit stereo samples and say how much of them was heard.</summary>
public interface IAudioOutput : IDisposable
{
    /// <summary>Samples (one per channel) heard since the start or the last <see cref="Reset"/>.</summary>
    long PlayedFrames { get; }

    /// <summary>Queues samples and waits while enough of them are queued. False when the output is gone.</summary>
    bool Write(ReadOnlySpan<byte> samples, CancellationToken ct);

    void Pause();
    void Resume();

    /// <summary>Drops what is queued; the count starts at zero again.</summary>
    void Reset();
}
