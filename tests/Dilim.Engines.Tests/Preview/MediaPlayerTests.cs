// The preview's player: pictures and sound from FFmpeg, in step with the clock.

using System.Diagnostics;
using Dilim.Core.Platform;
using Dilim.Engines.Media;
using Dilim.Engines.Preview;

namespace Dilim.Engines.Tests.Preview;

public class MediaPlayerTests
{
    private static string Make(string ffmpeg, string name, params string[] arguments)
    {
        var folder = Path.Combine(Path.GetTempPath(), "dilim-preview-media");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        if (File.Exists(path))
            return path;
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["-hide_banner", "-loglevel", "error", "-y", "-nostdin", .. arguments, path])
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    private static (string Ffmpeg, string Ffprobe) Tools()
    {
        var tools = FfmpegConverter.Locate();
        Assert.SkipWhen(tools is null, "FFmpeg is not installed.");
        return tools!.Value;
    }

    private static double WaitForPicture(MediaPlayer player, double seconds = 15)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            if (player.TakeFrame() is { } frame)
            {
                var time = frame.Time;
                player.Return(frame);
                return time;
            }
            Thread.Sleep(2);
        }
        Assert.Fail($"No picture within {seconds} s. {player.Error}");
        return 0;
    }

    [Theory]
    [InlineData("640x360", 30)]
    [InlineData("1920x1080", 60)]
    public async Task A_video_plays_at_its_own_speed(string size, int rate)
    {
        var tools = Tools();
        var file = Make(tools.Ffmpeg, $"deneme-{size}-{rate}.mp4", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate={rate}:duration=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
        var media = await MediaDetails.ReadAsync(tools.Ffprobe, file, TestContext.Current.CancellationToken);
        using var player = new MediaPlayer(tools.Ffmpeg, file, media.Info, 1_650_000, null);
        player.Seek(0);
        player.Play();
        Assert.InRange(WaitForPicture(player), 0, 3.0 / rate); // a busy machine may take the first one late

        var watch = Stopwatch.StartNew();
        double last = 0;
        var pictures = 0;
        while (watch.Elapsed.TotalSeconds < 1.5)
        {
            if (player.TakeFrame() is { } frame)
            {
                last = frame.Time;
                pictures++;
                player.Return(frame);
            }
            Thread.Sleep(1);
        }
        Assert.InRange(last, 1.0, 1.7);
        Assert.True(pictures > rate, $"{pictures} pictures in 1.5 s");
    }

    [Fact]
    public async Task Seeking_shows_the_picture_there_while_paused()
    {
        var tools = Tools();
        var file = Make(tools.Ffmpeg, "deneme-640x360-30.mp4", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
        var media = await MediaDetails.ReadAsync(tools.Ffprobe, file, TestContext.Current.CancellationToken);
        using var player = new MediaPlayer(tools.Ffmpeg, file, media.Info, 1_650_000, null);
        player.Seek(2.5);
        Assert.Equal(2.5, WaitForPicture(player), 2);
        Thread.Sleep(200);
        Assert.Null(player.TakeFrame());
        Assert.Equal(2.5, player.Position, 2);
        player.Seek(1);
        Assert.Equal(1, WaitForPicture(player), 2);
    }

    /// <summary>Speakers that "hear" in real time without making a sound.</summary>
    private sealed class FakeSpeakers : IAudioOutput
    {
        private readonly Stopwatch _watch = new();
        private long _written;
        public long Written => Interlocked.Read(ref _written);
        public long PlayedFrames => Math.Min(Written, (long)(_watch.Elapsed.TotalSeconds * MediaPlayer.SampleRate));
        public bool Write(ReadOnlySpan<byte> samples, CancellationToken ct)
        {
            if (!_watch.IsRunning && !Paused)
                _watch.Start();
            Interlocked.Add(ref _written, samples.Length / 4);
            while (Written - PlayedFrames > MediaPlayer.SampleRate / 5 && !ct.IsCancellationRequested)
                Thread.Sleep(2);
            return !ct.IsCancellationRequested;
        }
        public bool Paused { get; private set; }
        public void Pause() { Paused = true; _watch.Stop(); }
        public void Resume() { Paused = false; if (Written > 0) _watch.Start(); }
        public void Reset() { _written = 0; _watch.Reset(); }
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task Sound_shorter_than_the_video_does_not_stop_it()
    {
        var tools = Tools();
        var file = Make(tools.Ffmpeg, "deneme-kisa-ses.mp4", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=2.5", "-f", "lavfi", "-i", "sine=duration=1", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac");
        var media = await MediaDetails.ReadAsync(tools.Ffprobe, file, TestContext.Current.CancellationToken);
        using var player = new MediaPlayer(tools.Ffmpeg, file, media.Info, 1_650_000, new FakeSpeakers());
        Assert.True(player.HasSound);
        player.Seek(0);
        player.Play();
        var watch = Stopwatch.StartNew();
        double last = 0;
        while (!player.HasEnded && watch.Elapsed.TotalSeconds < 12)
        {
            if (player.TakeFrame() is { } frame)
            {
                last = frame.Time;
                player.Return(frame);
            }
            Thread.Sleep(2);
        }
        Assert.True(player.HasEnded, $"still at {player.Position:0.00} s");
        Assert.InRange(last, 2.3, 2.6);
    }

    private static async Task PlayFor(SoundOutput output, double seconds, List<double>? times = null)
    {
        var chunk = new byte[MediaPlayer.SampleRate / 50 * 4];
        await Task.Factory.StartNew(() =>
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds && output.Write(chunk, TestContext.Current.CancellationToken))
                times?.Add(output.PlayedFrames / (double)MediaPlayer.SampleRate);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public async Task Slow_speakers_do_not_hold_a_video_up()
    {
        var speakers = new FakeSpeakers();
        var opened = 0;
        var device = new SoundDevice(() => { Interlocked.Increment(ref opened); Thread.Sleep(700); return speakers; }, TimeSpan.FromMinutes(1));
        using var output = (SoundOutput)device.Take(patience: 0.1);
        var times = new List<double>();
        await PlayFor(output, 0.6, times);
        Assert.Equal(0, speakers.Written);
        Assert.InRange(times[^1], 0.3, 0.55); // half a second less what it waited
        await PlayFor(output, 1, times);
        Assert.True(speakers.Written > 0);
        Assert.InRange(times[^1], 1.1, 1.6);
        Assert.Equal(times.Order(), times); // never back
        Assert.True(times.Zip(times.Skip(1), (a, b) => b - a).Max() < 0.2);

        // The next file has them at once, and the last one no longer writes to them.
        using var next = (SoundOutput)device.Take(patience: double.MaxValue);
        await PlayFor(next, 0.3);
        Assert.InRange(next.PlayedFrames / (double)MediaPlayer.SampleRate, 0.1, 0.4);
        Assert.False(output.Write(new byte[400], TestContext.Current.CancellationToken));
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task Without_speakers_the_time_passes_all_the_same()
    {
        var device = new SoundDevice(() => null, TimeSpan.FromMinutes(1));
        using var output = (SoundOutput)device.Take(patience: double.MaxValue);
        // Wait for the missing device to report in before measuring the half-second window under parallel test load.
        Assert.True(output.Write(new byte[MediaPlayer.SampleRate / 50 * 4], TestContext.Current.CancellationToken));
        await PlayFor(output, 0.5);
        Assert.InRange(output.PlayedFrames / (double)MediaPlayer.SampleRate, 0.3, 0.58);
        output.Pause();
        var at = output.PlayedFrames;
        await Task.Delay(120, TestContext.Current.CancellationToken);
        Assert.Equal(at, output.PlayedFrames);
        output.Reset();
        Assert.Equal(0, output.PlayedFrames);
    }

    [Fact]
    public async Task Idle_speakers_are_closed()
    {
        var speakers = new FakeSpeakers();
        var device = new SoundDevice(() => speakers, TimeSpan.FromMilliseconds(150));
        device.Take(1).Dispose();
        for (var i = 0; i < 100 && !speakers.Disposed; i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(speakers.Disposed);
    }

    [Fact]
    public void Half_the_volume_is_a_quarter_of_the_samples()
    {
        short[] samples = [1000, -2000, 32767];
        MediaPlayer.Amplify(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()), 0.5);
        Assert.Equal([250, -500, 8191], samples);
    }
}
