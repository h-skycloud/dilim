// Plays 16-bit stereo samples through the default speakers with the waveOut functions, which every Windows has. The
// position it reports is what is heard, not what was handed over, so a video can follow it.

using System.Runtime.InteropServices;
using Dilim.Core.Platform;

namespace Dilim.Platform.Windows;

internal sealed unsafe partial class WaveOutput : IAudioOutput
{
    private const int Buffers = 5;
    private const uint WaveMapper = 0xFFFFFFFF, CallbackEvent = 0x50000, HeaderDone = 1, HeaderQueued = 0x10, TimeSamples = 2, TimeBytes = 4;
    private const int FrameBytes = 4;

    private readonly Lock _gate = new();
    private readonly AutoResetEvent _done = new(false);
    private readonly Header* _headers;
    private readonly byte* _memory;
    private readonly int _bufferBytes;
    private nint _device;
    private bool _paused;

    private WaveOutput(nint device, AutoResetEvent done, int bufferBytes)
    {
        _device = device;
        _done = done;
        _bufferBytes = bufferBytes;
        _headers = (Header*)NativeMemory.AllocZeroed(Buffers, (nuint)sizeof(Header));
        _memory = (byte*)NativeMemory.Alloc((nuint)(Buffers * bufferBytes));
        for (var i = 0; i < Buffers; i++)
        {
            _headers[i].Data = _memory + i * bufferBytes;
            _headers[i].BufferLength = (uint)bufferBytes;
            waveOutPrepareHeader(device, &_headers[i], (uint)sizeof(Header));
        }
    }

    /// <summary>The default output at <paramref name="rate"/> Hz, or null when the computer has none.</summary>
    public static WaveOutput? Open(int rate)
    {
        var format = new Format
        {
            Tag = 1,
            Channels = 2,
            SamplesPerSecond = (uint)rate,
            AverageBytesPerSecond = (uint)(rate * FrameBytes),
            BlockAlign = FrameBytes,
            BitsPerSample = 16,
        };
        var done = new AutoResetEvent(false);
        nint device;
        if (waveOutOpen(&device, WaveMapper, &format, done.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent) != 0)
        {
            done.Dispose();
            return null;
        }
        return new WaveOutput(device, done, rate / 25 * FrameBytes); // 40 ms each: 200 ms ahead of what is heard
    }

    public long PlayedFrames
    {
        get
        {
            lock (_gate)
            {
                var time = new Time { Type = TimeSamples };
                if (_device == 0 || waveOutGetPosition(_device, &time, (uint)sizeof(Time)) != 0)
                    return 0;
                return time.Type == TimeBytes ? time.Value / FrameBytes : time.Value;
            }
        }
    }

    public bool Write(ReadOnlySpan<byte> samples, CancellationToken ct)
    {
        while (samples.Length > 0)
        {
            if (ct.IsCancellationRequested)
                return false;
            var free = -1;
            lock (_gate)
            {
                if (_device == 0)
                    return false;
                for (var i = 0; i < Buffers && free < 0; i++)
                {
                    if ((_headers[i].Flags & HeaderQueued) == 0)
                        free = i;
                }
                if (free >= 0)
                {
                    var header = &_headers[free];
                    var count = Math.Min(samples.Length, _bufferBytes);
                    samples[..count].CopyTo(new Span<byte>(header->Data, count));
                    header->BufferLength = (uint)count;
                    header->Flags &= ~HeaderDone;
                    if (waveOutWrite(_device, header, (uint)sizeof(Header)) != 0)
                        return false; // the speakers were unplugged
                    samples = samples[count..];
                }
            }
            if (free < 0)
                WaitHandle.WaitAny([_done, ct.WaitHandle], 500);
        }
        return true;
    }

    public void Pause()
    {
        lock (_gate)
        {
            _paused = true;
            if (_device != 0)
                waveOutPause(_device);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
            if (_device != 0)
                waveOutRestart(_device);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_device == 0)
                return;
            waveOutReset(_device);
            if (_paused)
                waveOutPause(_device);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_device == 0)
                return;
            waveOutReset(_device);
            for (var i = 0; i < Buffers; i++)
                waveOutUnprepareHeader(_device, &_headers[i], (uint)sizeof(Header));
            waveOutClose(_device);
            _device = 0;
            NativeMemory.Free(_headers);
            NativeMemory.Free(_memory);
        }
        _done.Dispose();
    }

    // Packed to one byte in mmsystem.h; the members end up at the same places as with natural packing except for the size.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Format
    {
        public ushort Tag, Channels;
        public uint SamplesPerSecond, AverageBytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public byte* Data;
        public uint BufferLength, BytesRecorded;
        public nint User;
        public uint Flags, Loops;
        public nint Next, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Time
    {
        public uint Type, Value, More;
    }

    [LibraryImport("winmm.dll")] private static partial uint waveOutOpen(nint* device, uint id, Format* format, nint callback, nint instance, uint flags);
    [LibraryImport("winmm.dll")] private static partial uint waveOutPrepareHeader(nint device, Header* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutUnprepareHeader(nint device, Header* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutWrite(nint device, Header* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutPause(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutRestart(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutReset(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutClose(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutGetPosition(nint device, Time* time, uint size);
}
