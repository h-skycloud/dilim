// Windows may take between 0.4 and 1.5 seconds to open the speakers. The preview never waits for that: one device stays
// open from file to file and is closed a little after the last one, and until it is there a video plays on without it.

using System.Diagnostics;
using Dilim.Core.Platform;

namespace Dilim.Engines.Preview;

/// <summary>The speakers, shared by the previews: the newest one has them.</summary>
/// <param name="open">Opens the speakers at <see cref="MediaPlayer.SampleRate"/>; null when there are none.</param>
/// <param name="idle">How long they stay open without a preview.</param>
internal sealed class SoundDevice(Func<IAudioOutput?> open, TimeSpan idle)
{
    private readonly Lock _gate = new();
    private Task _queue = Task.CompletedTask;

    // Touched by the steps of the queue only, which run one after the other.
    private IAudioOutput? _device;
    private SoundOutput? _owner;
    private int _use;

    /// <summary>Starts opening the speakers, for a file that is being looked into.</summary>
    public void Prepare() => Do(() =>
    {
        _device ??= open();
        if (_owner is null)
            CloseLater();
    });

    /// <summary>An output that can be used at once; the preview that had the speakers loses them.</summary>
    /// <param name="patience">Seconds playback waits for the speakers before it goes on without them.</param>
    public IAudioOutput Take(double patience)
    {
        var output = new SoundOutput(patience, Return);
        Do(() =>
        {
            _owner?.LetGo();
            _owner = output;
            _use++;
            output.Arrive(_device ??= open());
        });
        return output;
    }

    private void Return(SoundOutput output) => Do(() =>
    {
        if (_owner != output)
            return;
        output.LetGo();
        _owner = null;
        if (output.Broken)
        {
            _device?.Dispose();
            _device = null;
        }
        CloseLater();
    });

    private void CloseLater()
    {
        var use = ++_use;
        Task.Delay(idle).ContinueWith(_ => Do(() =>
        {
            if (_use != use || _owner is not null)
                return;
            _device?.Dispose();
            _device = null;
        }), TaskScheduler.Default);
    }

    private void Do(Action step)
    {
        lock (_gate)
            _queue = _queue.ContinueWith(_ => step(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}

/// <summary>What one player writes to: keeps time by itself while the speakers aren't there.</summary>
internal sealed class SoundOutput(double patience, Action<SoundOutput> giveBack) : IAudioOutput
{
    private const int Rate = MediaPlayer.SampleRate, FrameBytes = 4;

    private readonly Lock _gate = new(), _writing = new();
    private readonly Stopwatch _age = Stopwatch.StartNew(), _watch = new();
    private IAudioOutput? _device;
    private bool _playing = true, _silent, _gone, _disposed;
    private long _before;  // heard, or passed over, before the speakers came
    private long _passed;  // written while there were no speakers, counted from the last reset

    /// <summary>The speakers stopped taking samples.</summary>
    public bool Broken { get; private set; }

    public long PlayedFrames
    {
        get
        {
            lock (_gate)
                return Position();
        }
    }

    private long Position() => _device is { } device ? _before + device.PlayedFrames
        : Math.Min(_passed, _before + (long)(_watch.Elapsed.TotalSeconds * Rate));

    /// <summary>The speakers are open, or (null) there are none.</summary>
    public void Arrive(IAudioOutput? device)
    {
        lock (_gate)
        {
            if (_gone || _disposed)
                return;
            if (device is null)
            {
                _silent = true;
                return;
            }
            device.Reset();
            if (_playing)
                device.Resume();
            else
                device.Pause();
            _watch.Reset();
            _before = _passed; // at most 40 ms ahead of the time that was shown
            _device = device;
        }
    }

    /// <summary>Returns once nothing is written to the speakers any more.</summary>
    public void LetGo()
    {
        IAudioOutput? device;
        lock (_gate)
        {
            _passed = _before = Position();
            _watch.Reset();
            (device, _device, _gone) = (_device, null, true);
        }
        device?.Reset(); // ends a Write that waits for room
        lock (_writing)
            device?.Reset();
    }

    public bool Write(ReadOnlySpan<byte> samples, CancellationToken ct)
    {
        lock (_writing)
        {
            while (!ct.IsCancellationRequested)
            {
                IAudioOutput? device;
                lock (_gate)
                {
                    if (_gone || _disposed)
                        return false;
                    device = _device;
                    if (device is null && _playing && (_silent || _age.Elapsed.TotalSeconds > patience))
                    {
                        _watch.Start();
                        if (_passed - Position() < Rate / 25)
                        {
                            _passed += samples.Length / FrameBytes;
                            return true;
                        }
                    }
                }
                if (device is null)
                {
                    ct.WaitHandle.WaitOne(6);
                    continue;
                }
                if (device.Write(samples, ct))
                    return true;
                lock (_gate)
                {
                    if (ct.IsCancellationRequested || _device != device)
                        return false;
                    // Unplugged: the rest goes on in silence from here.
                    _passed = _before = Position();
                    (_device, _silent, Broken) = (null, true, true);
                }
            }
            return false;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _playing = false;
            _watch.Stop();
            _device?.Pause();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            _playing = true;
            if (_device is { } device)
                device.Resume();
            else if (_passed > _before)
                _watch.Start();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _before = _passed = 0;
            _watch.Reset();
            _device?.Reset();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        giveBack(this);
    }
}
