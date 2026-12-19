// Plays a video or a recording for the preview: one FFmpeg process sends pictures, another one sound, both as raw data
// through pipes. The sound that is heard is the clock; pictures wait for their time, and late ones are left out.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Dilim.Core.Platform;
using Dilim.Engines.Media;
using Dilim.Engines.Infrastructure;

namespace Dilim.Engines.Preview;

/// <summary>What the preview shows about a media file besides its streams.</summary>
internal sealed record MediaDetails(MediaInfo Info, string? Title, string? Artist, string? Album)
{
    public static async Task<MediaDetails> ReadAsync(string ffprobe, string path, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(ffprobe,
            ["-hide_banner", "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidDataException(FfmpegRunner.Summarize(result.StandardError) is { Length: > 0 } reason ? reason : "FFmpeg cannot read this file.");
        using var json = JsonDocument.Parse(result.StandardOutput);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Collect(JsonElement element)
        {
            if (!element.TryGetProperty("tags", out var found) || found.ValueKind != JsonValueKind.Object)
                return;
            foreach (var tag in found.EnumerateObject())
                if (tag.Value.ValueKind == JsonValueKind.String && tag.Value.GetString() is { Length: > 0 } text)
                    tags.TryAdd(tag.Name, text.Trim());
        }
        if (json.RootElement.TryGetProperty("format", out var format))
            Collect(format);
        // Ogg keeps its tags in the stream.
        if (json.RootElement.TryGetProperty("streams", out var streams))
            foreach (var stream in streams.EnumerateArray())
                Collect(stream);
        return new MediaDetails(MediaInfo.Parse(result.StandardOutput), tags.GetValueOrDefault("title"), tags.GetValueOrDefault("artist") ?? tags.GetValueOrDefault("album_artist"), tags.GetValueOrDefault("album"));
    }

    /// <summary>The cover picture as it is in the file (JPEG or PNG), or null.</summary>
    public async Task<byte[]?> CoverAsync(string ffmpeg, string path, CancellationToken ct)
    {
        if (Info.CoverStreamIndex is not { } index)
            return null;
        using var process = MediaPlayer.Start(ffmpeg, ["-i", path, "-map", $"0:{index}", "-frames:v", "1", "-c", "copy", "-f", "image2pipe", "pipe:1"]);
        using var picture = new MemoryStream();
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(picture, ct).ConfigureAwait(false);
        }
        finally
        {
            MediaPlayer.Stop(process);
        }
        return picture.Length > 0 ? picture.ToArray() : null;
    }
}

/// <summary>A decoded picture: BGRA rows without gaps.</summary>
internal sealed class MediaFrame(byte[] pixels)
{
    public byte[] Pixels { get; } = pixels;

    /// <summary>When it belongs on screen, in seconds from the start of the file.</summary>
    public double Time { get; set; }
}

internal sealed class MediaPlayer : IDisposable
{
    public const int SampleRate = 48000;
    private const int FrameBytes = 4; // 16 bit, two channels
    private const int WaitingFrames = 6;

    private readonly string _ffmpeg, _file;
    private readonly MediaInfo _info;
    private readonly IAudioOutput? _output;
    private readonly Lock _gate = new();
    private Run? _run;
    private bool _playing, _disposed;

    /// <param name="ffmpeg">ffmpeg.exe.</param>
    /// <param name="file">The file to play.</param>
    /// <param name="info">Its streams.</param>
    /// <param name="maxPixels">The most pixels of a picture; a larger video is made smaller by FFmpeg.</param>
    /// <param name="output">The speakers; null plays without sound.</param>
    public MediaPlayer(string ffmpeg, string file, MediaInfo info, double maxPixels, IAudioOutput? output)
    {
        (_ffmpeg, _file, _info, _output) = (ffmpeg, file, info, output);
        Duration = info.Duration?.TotalSeconds ?? 0;
        if (info.Video is not { } video)
            return;
        // Upright, with square pixels.
        double height = Math.Max(2, video.DisplayHeight), width = Math.Max(2, height * video.DisplayAspect);
        Natural = ((int)Math.Round(width), (int)Math.Round(height));
        var scale = Math.Min(1, Math.Sqrt(maxPixels / (width * height)));
        Width = Math.Max(2, (int)(width * scale) & ~1);
        Height = Math.Max(2, (int)(height * scale) & ~1);
        FrameRate = video.FrameRate is > 1 and < 1000 ? Math.Min(60, video.FrameRate) : 30;
    }

    public double Duration { get; }

    /// <summary>The size the video is meant to be shown at.</summary>
    public (int Width, int Height) Natural { get; }

    /// <summary>Size of the pictures that arrive; 0 for a recording.</summary>
    public int Width { get; }
    public int Height { get; }
    public double FrameRate { get; } = 30;
    public bool HasSound => _info.Audio is not null && _output is not null;

    public bool IsPlaying { get { lock (_gate) return _playing; } }

    /// <summary>0–1.</summary>
    public double Volume { get; set; } = 1;

    /// <summary>Where playback is, in seconds.</summary>
    public double Position
    {
        get
        {
            lock (_gate)
                return _run is null ? 0 : _run.Clock();
        }
    }

    /// <summary>Everything was played.</summary>
    public bool HasEnded
    {
        get
        {
            lock (_gate)
                return _run is { } run && run.IsOver() && (Duration <= 0 || run.Clock() >= Duration - 0.25 || run.OverFor() > 1.5);
        }
    }

    /// <summary>The problem FFmpeg reported when it sent nothing at all.</summary>
    public string? Error { get { lock (_gate) return _run?.Error; } }

    /// <summary>Goes to <paramref name="time"/>; the picture there arrives within a moment, playing or not.</summary>
    public void Seek(double time)
    {
        Run? last;
        lock (_gate)
        {
            if (_disposed)
                return;
            last = _run;
            _run = null;
        }
        last?.Dispose();
        _output?.Reset();
        if (!IsPlaying)
            _output?.Pause();
        lock (_gate)
        {
            if (!_disposed)
                _run = new Run(this, Math.Clamp(time, 0, Math.Max(0, Duration > 0 ? Duration - 0.05 : time)));
        }
    }

    public void Play()
    {
        if (HasEnded)
            Seek(0);
        lock (_gate)
        {
            if (_playing || _disposed)
                return;
            _playing = true;
            _run?.Resume();
        }
        _output?.Resume();
    }

    public void Pause()
    {
        _output?.Pause();
        lock (_gate)
        {
            _playing = false;
            _run?.Hold();
        }
    }

    /// <summary>
    /// The picture that belongs on screen now, or null when the last one still does. Give it back with
    /// <see cref="Return"/> once it is copied.
    /// </summary>
    public MediaFrame? TakeFrame()
    {
        lock (_gate)
            return _run?.Take();
    }

    public void Return(MediaFrame frame)
    {
        lock (_gate)
            _run?.GiveBack(frame);
    }

    public void Dispose()
    {
        Run? last;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _playing = false;
            last = _run;
            _run = null;
        }
        _output?.Reset(); // the sound stops at once
        last?.Dispose();
        _output?.Dispose();
    }

    internal static Process Start(string ffmpeg, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", .. arguments])
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("FFmpeg could not be started.");
    }

    internal static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Playback from one place on: ended and replaced by each seek.</summary>
    private sealed class Run : IDisposable
    {
        private readonly MediaPlayer _player;
        private readonly double _start;
        private readonly CancellationTokenSource _stop = new();
        private readonly Queue<MediaFrame> _ready = new();
        private readonly Stack<MediaFrame> _free = new();
        private readonly SemaphoreSlim _room = new(WaitingFrames);
        private readonly ManualResetEventSlim _firstPicture = new(false);
        private readonly Stopwatch _watch = new(), _afterSound = new(), _over = new();
        private readonly List<Process> _processes = [];
        private long _writtenFrames;
        private bool _soundDone, _picturesDone, _shownFirst, _clockRuns;

        public Run(MediaPlayer player, double start)
        {
            (_player, _start) = (player, start);
            _soundDone = !player.HasSound;
            _picturesDone = player.Width == 0;
            if (_picturesDone)
                _firstPicture.Set();
            if (!_picturesDone)
                new Thread(ReadPictures) { IsBackground = true, Name = "Preview pictures" }.Start();
            if (!_soundDone)
                new Thread(ReadSound) { IsBackground = true, Name = "Preview sound", Priority = ThreadPriority.AboveNormal }.Start();
            if (player._playing)
                Resume();
        }

        public string? Error { get; private set; }

        // The members below are called under the player's lock.

        public double Clock()
        {
            // Nothing moves before the first picture is there.
            if (!_player.HasSound)
                return _start + _watch.Elapsed.TotalSeconds;
            var played = _player._output!.PlayedFrames / (double)SampleRate;
            if (!Volatile.Read(ref _soundDone))
                return _start + played;
            // The sound is shorter than the video: time goes on without it.
            var written = Interlocked.Read(ref _writtenFrames) / (double)SampleRate;
            if (played < written - 0.02)
                return _start + played;
            if (_player._playing && !_afterSound.IsRunning)
                _afterSound.Start();
            return _start + written + _afterSound.Elapsed.TotalSeconds;
        }

        public void Resume()
        {
            _clockRuns = true;
            if (_firstPicture.IsSet)
                _watch.Start();
        }

        public void Hold()
        {
            _clockRuns = false;
            _watch.Stop();
            _afterSound.Stop();
        }

        public bool IsOver()
        {
            var over = Volatile.Read(ref _picturesDone) && Volatile.Read(ref _soundDone);
            if (over)
                lock (_ready)
                    over = _ready.Count == 0;
            if (over && _player.HasSound)
                over = _player._output!.PlayedFrames >= Interlocked.Read(ref _writtenFrames) - SampleRate / 50;
            if (over)
                _over.Start();
            return over;
        }

        public double OverFor() => _over.Elapsed.TotalSeconds;

        public MediaFrame? Take()
        {
            var now = Clock();
            MediaFrame? due = null;
            lock (_ready)
            {
                while (_ready.TryPeek(out var next) && (!_shownFirst || next.Time <= now + 0.004))
                {
                    if (due is not null)
                        Free(due); // late: the next one is due already
                    due = _ready.Dequeue();
                    _shownFirst = true;
                }
            }
            return due;
        }

        public void GiveBack(MediaFrame frame)
        {
            lock (_ready)
                Free(frame);
        }

        private void Free(MediaFrame frame)
        {
            if (frame.Pixels.Length != _player.Width * _player.Height * 4 || _free.Count >= WaitingFrames)
                return;
            _free.Push(frame);
            _room.Release();
        }

        private Process? Launch(IEnumerable<string> arguments)
        {
            lock (_processes)
            {
                if (_stop.IsCancellationRequested)
                    return null;
                var process = Start(_player._ffmpeg, arguments);
                _processes.Add(process);
                return process;
            }
        }

        private void ReadPictures()
        {
            var token = _stop.Token;
            try
            {
                var video = _player._info.Video!;
                // The graphics card decodes large videos; for small ones starting it takes longer than it saves.
                string[] hardware = (long)video.Width * video.Height > 2_200_000 ? ["-hwaccel", "auto"] : [];
                // fps first: pictures that are left out needn't be made smaller. From the start on, so that a video
                // beginning after its sound keeps its distance.
                var filter = $"fps={N(_player.FrameRate)}:start_time=0,scale={_player.Width}:{_player.Height}:flags=bilinear";
                using var process = Launch([.. hardware, "-ss", N(_start), "-i", _player._file, "-map", "0:v:0", "-an", "-sn", "-vf", filter, "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"]);
                if (process is null)
                    return;
                var problem = process.StandardError.ReadToEndAsync(CancellationToken.None);
                var stream = process.StandardOutput.BaseStream;
                var size = _player.Width * _player.Height * 4;
                long index = 0;
                while (true)
                {
                    _room.Wait(token);
                    MediaFrame? frame;
                    lock (_ready)
                        _free.TryPop(out frame);
                    frame ??= new MediaFrame(GC.AllocateUninitializedArray<byte>(size));
                    if (stream.ReadAtLeast(frame.Pixels, size, throwOnEndOfStream: false) < size)
                        break;
                    frame.Time = _start + index++ / _player.FrameRate;
                    lock (_ready)
                        _ready.Enqueue(frame);
                    if (index == 1)
                    {
                        _firstPicture.Set();
                        lock (_player._gate)
                            if (_clockRuns && !token.IsCancellationRequested)
                                _watch.Start();
                    }
                }
                if (index == 0 && !token.IsCancellationRequested)
                    Error = problem.Wait(2000) ? FfmpegRunner.Summarize(problem.Result) : "FFmpeg";
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (!token.IsCancellationRequested)
                    Error = ex.Message;
            }
            finally
            {
                Volatile.Write(ref _picturesDone, true);
                _firstPicture.Set();
            }
        }

        private void ReadSound()
        {
            var token = _stop.Token;
            try
            {
                using var process = Launch(["-ss", N(_start), "-i", _player._file, "-map", "0:a:0", "-vn", "-sn", "-af", "aresample=async=1:first_pts=0",
                    "-ac", "2", "-ar", SampleRate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1"]);
                if (process is null)
                    return;
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();
                var stream = process.StandardOutput.BaseStream;
                var buffer = new byte[SampleRate / 50 * FrameBytes]; // 20 ms
                _firstPicture.Wait(5000, token);
                while (true)
                {
                    var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) / FrameBytes * FrameBytes;
                    if (read == 0)
                        break;
                    Amplify(buffer.AsSpan(0, read), _player.Volume);
                    Interlocked.Add(ref _writtenFrames, read / FrameBytes);
                    if (!_player._output!.Write(buffer.AsSpan(0, read), token))
                        break;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (!token.IsCancellationRequested)
                    Error ??= ex.Message;
            }
            finally
            {
                Volatile.Write(ref _soundDone, true);
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            lock (_processes)
                foreach (var process in _processes)
                    Stop(process);
        }
    }

    /// <summary>Volume the way it is heard: half way on the slider is about half as loud.</summary>
    internal static void Amplify(Span<byte> samples, double volume)
    {
        if (volume >= 0.999)
            return;
        var factor = (float)(volume * volume);
        var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(samples);
        for (var i = 0; i < values.Length; i++)
            values[i] = (short)(values[i] * factor);
    }
}
