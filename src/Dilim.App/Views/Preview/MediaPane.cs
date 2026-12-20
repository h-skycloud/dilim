// Videos and recordings, playing as soon as they open: a video fills the window with its controls over the picture, a
// recording shows its cover, title and waveform.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Dilim.App.Views.Tools;
using Dilim.Core.Localization;
using Dilim.Core.Platform;
using Dilim.Engines.Media;
using Dilim.Engines.Preview;
using Dilim.Engines.Tools;

namespace Dilim.App.Views.Preview;

/// <summary>The speakers and the volume the preview uses.</summary>
internal sealed record PreviewSound(SoundDevice Speakers, double Volume, Action<double> VolumeChanged);

internal sealed class MediaPane : PreviewPane
{
    /// <summary>Pixels of a picture FFmpeg sends: what a window on a full-HD screen can show.</summary>
    private const double MaxPixels = 1_650_000;
    private static readonly TimeSpan ControlsStay = TimeSpan.FromSeconds(2.2);

    private readonly MediaPlayer _player;
    private readonly FrameView? _picture;
    private readonly WaveformView? _wave;
    private readonly Border _controls;
    private readonly Button _play, _mute;
    private readonly Slider _seek, _volume;
    private readonly TextBlock _clock;
    private readonly PreviewSound _sound;
    private readonly FrameTicker _ticker;
    private readonly CancellationTokenSource _closed = new();
    private readonly Geometry? _playIcon = Icon("Play"), _pauseIcon = Icon("Pause"), _soundIcon = Icon("Volume"), _muteIcon = Icon("Mute");
    private double? _wantedTime;
    private bool _showing, _seekSettled = true, _controlsVisible = true;
    private Cursor? _hiddenCursor;
    private DateTime _lastMove = DateTime.UtcNow;
    private double _loud;

    private MediaPane(string path, MediaDetails media, MediaPlayer player, PreviewSound sound, ILocalizer loc)
    {
        (_player, _sound) = (player, sound);
        _ticker = new FrameTicker(this, OnTick);
        _loud = sound.Volume > 0.01 ? sound.Volume : 0.8;
        player.Volume = sound.Volume;
        var isVideo = player.Width > 0;

        _play = IconButton("Play", loc["preview.play"], Toggle, 18);
        _mute = IconButton("Volume", loc["preview.mute"], ToggleMute, 17);
        _seek = new Slider { Minimum = 0, Maximum = Math.Max(0.1, player.Duration), VerticalAlignment = VerticalAlignment.Center, Focusable = false };
        _volume = new Slider { Minimum = 0, Maximum = 1, Value = sound.Volume, Width = 90, VerticalAlignment = VerticalAlignment.Center, Focusable = false };
        _clock = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, FontFeatures = FontFeatureCollection.Parse("tnum") };
        _mute.IsVisible = _volume.IsVisible = media.Info.Audio is not null;
        _seek.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_showing)
                SeekTo(_seek.Value);
        };
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                ShowVolume(_volume.Value);
        };

        if (isVideo)
        {
            _picture = new FrameView(player.Width, player.Height);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"), ColumnSpacing = 8 };
            Place(row, _play, _seek, _clock, _mute, _volume);
            _controls = new Border
            {
                Child = row, Background = new SolidColorBrush(Color.FromArgb(0xC8, 0x1C, 0x1C, 0x1A)), CornerRadius = new CornerRadius(18), Padding = new Thickness(8, 2, 14, 2),
                Margin = new Thickness(18), VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 900,
            };
            _controls.Classes.Add("media-controls");
            Background = Brushes.Black;
            Children.Add(_picture);
            Children.Add(_controls);
            Wanted = new Size(player.Natural.Width, player.Natural.Height);
            KeepsProportions = true;
            var video = media.Info.Video!;
            Details = string.Join("  ·  ", new[]
            {
                $"{player.Natural.Width} × {player.Natural.Height}", video.FrameRate > 0 ? $"{video.FrameRate:0.##} fps" : "", video.Codec?.ToUpperInvariant() ?? "",
            }.Where(p => p.Length > 0));
        }
        else
        {
            _wave = new WaveformView { Duration = player.Duration, Height = 92, HorizontalAlignment = HorizontalAlignment.Stretch };
            _wave.Seeked += SeekTo;
            var cover = new Border
            {
                Width = 148, Height = 148, CornerRadius = new CornerRadius(16), ClipToBounds = true,
                Child = new PathIcon { Data = Icon("Audio"), Width = 54, Height = 54 },
            };
            cover.Classes.Add("media-cover");
            var title = new TextBlock { Text = media.Title ?? Path.GetFileNameWithoutExtension(path), FontSize = 19, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
            var texts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { title } };
            foreach (var line in new[] { media.Artist, media.Album })
                if (line is not null)
                    texts.Children.Add(new TextBlock { Text = line, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "muted" } });
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 8 };
            Place(row, _play, _clock, new Panel(), _mute, _volume);
            _controls = new Border { Child = row };
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,24,*") };
            top.Children.Add(cover);
            Grid.SetColumn(texts, 2);
            top.Children.Add(texts);
            Children.Add(new StackPanel { Spacing = 16, Margin = new Thickness(28, 18), VerticalAlignment = VerticalAlignment.Center, Children = { top, _wave, _controls } });
            Wanted = new Size(640, 350);
            var audio = media.Info.Audio;
            Details = string.Join("  ·  ", new[]
            {
                audio?.Codec?.ToUpperInvariant() ?? "", audio is { SampleRate: > 0 } ? $"{audio.SampleRate / 1000.0:0.#} kHz" : "",
                audio?.Channels switch { 1 => loc["preview.mono"], 2 => loc["preview.stereo"], > 2 => $"{audio.Channels} ch", _ => "" },
            }.Where(p => p.Length > 0));
            _ = LoadWaveAsync(path, _wave);
            _ = LoadCoverAsync(path, media, cover);
        }
        ShowVolume(sound.Volume);
        ShowTime(0);
        player.Seek(0);
        player.Play();
    }

    public static async Task<PreviewPane> OpenAsync(string path, PreviewSound sound, ILocalizer loc, Action openEngines, CancellationToken ct)
    {
        var tools = await Task.Run(FfmpegConverter.Locate, ct);
        if (tools is not { } ffmpeg)
            return new InfoPane(path, loc, loc["preview.needs_ffmpeg"], loc["preview.get_engine"], openEngines);
        sound.Speakers.Prepare(); // may take longer than the rest; nothing here waits for it
        var media = await Task.Run(() => MediaDetails.ReadAsync(ffmpeg.Ffprobe, path, ct), ct);
        if (media.Info.Video is null && media.Info.Audio is null)
            throw new InvalidDataException(loc["preview.no_media"]);
        // A video goes on without its sound after half a second; a recording is nothing without it.
        var output = media.Info.Audio is null ? null : sound.Speakers.Take(media.Info.Video is null ? double.MaxValue : 0.5);
        return new MediaPane(path, media, new MediaPlayer(ffmpeg.Ffmpeg, path, media.Info, MaxPixels, output), sound, loc);
    }

    private static void Place(Grid row, params Control[] controls)
    {
        for (var i = 0; i < controls.Length; i++)
        {
            Grid.SetColumn(controls[i], i);
            row.Children.Add(controls[i]);
        }
    }

    private async Task LoadWaveAsync(string path, WaveformView wave)
    {
        try
        {
            var (left, right) = await AudioPreview.WaveformAsync(path, 1200, _closed.Token);
            wave.Peaks = [.. left.Zip(right, Math.Max)];
            wave.InvalidateVisual();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            // It plays without its waveform.
        }
    }

    private async Task LoadCoverAsync(string path, MediaDetails media, Border cover)
    {
        try
        {
            if (FfmpegConverter.Locate() is not { } tools || await media.CoverAsync(tools.Ffmpeg, path, _closed.Token) is not { } bytes)
                return;
            var picture = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                return Bitmap.DecodeToWidth(stream, 400);
            }, _closed.Token);
            cover.Child = new Image { Source = picture, Stretch = Stretch.UniformToFill };
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        {
        }
    }

    // ───────── Playing ─────────

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ticker.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _ticker.Stop();
    }

    /// <summary>Once per picture of the screen.</summary>
    private void OnTick()
    {
        if (_closed.IsCancellationRequested)
            return;
        if (_player.TakeFrame() is { } frame)
        {
            _picture!.Show(frame.Pixels);
            _player.Return(frame);
            _seekSettled = true;
        }
        else if (_picture is null)
            _seekSettled = true;
        // While the slider is dragged FFmpeg starts again for each place: the next one only once this one has shown.
        if (_wantedTime is { } wanted && _seekSettled)
        {
            _wantedTime = null;
            _seekSettled = false;
            _player.Seek(wanted);
        }
        if (_player.HasEnded && _player.IsPlaying)
            _player.Pause();
        if (_wantedTime is null && _seekSettled)
            ShowTime(_player.Position);
        ((PathIcon)_play.Content!).Data = _player.IsPlaying ? _pauseIcon : _playIcon;
        if (_picture is not null)
        {
            var visible = !_player.IsPlaying || _controls.IsPointerOver || DateTime.UtcNow - _lastMove < ControlsStay;
            if (_controlsVisible != visible)
            {
                _controlsVisible = visible;
                _controls.Opacity = visible ? 1 : 0;
                Cursor = visible ? Cursor.Default : (_hiddenCursor ??= new Cursor(StandardCursorType.None));
            }
        }
        if (_player.Error is { } error && _picture is { HasPicture: false } && Children.Count == 2)
            Children.Add(new TextBlock { Text = error, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(40) });
    }

    private void ShowTime(double time)
    {
        var duration = _player.Duration;
        if (duration > 0)
            time = Math.Min(time, duration);
        _showing = true;
        _seek.Value = time;
        _showing = false;
        var text = duration > 0 ? $"{Clock(time)} / {Clock(duration)}" : Clock(time);
        if (_clock.Text != text)
            _clock.Text = text;
        if (_wave is not null && Math.Abs(_wave.Playhead - time) > Math.Max(0.02, duration / 2000))
        {
            _wave.Playhead = time;
            _wave.InvalidateVisual();
        }
    }

    internal static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private void SeekTo(double time)
    {
        _wantedTime = Math.Clamp(time, 0, Math.Max(0, _player.Duration));
        _lastMove = DateTime.UtcNow;
        ShowTime(_wantedTime.Value);
    }

    private void Toggle()
    {
        _lastMove = DateTime.UtcNow;
        if (_player.IsPlaying)
            _player.Pause();
        else
            _player.Play();
    }

    private void ShowVolume(double volume)
    {
        _player.Volume = volume;
        if (volume > 0.01)
            _loud = volume;
        ((PathIcon)_mute.Content!).Data = volume > 0.01 ? _soundIcon : _muteIcon;
    }

    private void ToggleMute() => _volume.Value = _volume.Value > 0.01 ? 0 : _loud;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _lastMove = DateTime.UtcNow;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_picture is not null && !e.Handled && !_controls.IsPointerOver && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                Toggle(); // the first click of the two paused it
                (TopLevel.GetTopLevel(this) as PreviewWindow)?.ToggleFullScreen();
            }
            else
                Toggle();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        _volume.Value = Math.Clamp(_volume.Value + e.Delta.Y * 0.05, 0, 1);
        _lastMove = DateTime.UtcNow;
        e.Handled = true;
    }

    public override bool HandleKey(Key key, KeyModifiers modifiers)
    {
        switch (key)
        {
            case Key.Left: SeekTo((_wantedTime ?? _player.Position) - 5); return true;
            case Key.Right: SeekTo((_wantedTime ?? _player.Position) + 5); return true;
            case Key.K or Key.P or Key.MediaPlayPause: Toggle(); return true;
            case Key.M: ToggleMute(); return true;
            case Key.Up: _volume.Value = Math.Min(1, _volume.Value + 0.05); return true;
            case Key.Down: _volume.Value = Math.Max(0, _volume.Value - 0.05); return true;
            default: return false;
        }
    }

    public override void Dispose()
    {
        if (_closed.IsCancellationRequested)
            return;
        _closed.Cancel();
        _ticker.Stop();
        if (Math.Abs(_volume.Value - _sound.Volume) > 0.005)
            _sound.VolumeChanged(_volume.Value);
        // Ending the two FFmpeg processes can take a few milliseconds.
        Task.Run(_player.Dispose);
        _picture?.Dispose();
        Cursor = Cursor.Default;
        _hiddenCursor?.Dispose();
        _hiddenCursor = null;
        base.Dispose();
    }

    /// <summary>The picture: two bitmaps in turn, so the one on screen is never written to.</summary>
    private sealed class FrameView(int width, int height) : Control, IDisposable
    {
        private readonly WriteableBitmap[] _bitmaps =
        [
            new(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque),
            new(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque),
        ];
        private int _shown = -1;
        private bool _disposed;

        public bool HasPicture => _shown >= 0;

        public void Show(byte[] pixels)
        {
            if (_disposed)
                return;
            var next = _shown == 0 ? 1 : 0;
            using (var frame = _bitmaps[next].Lock())
            {
                if (frame.RowBytes == width * 4)
                    System.Runtime.InteropServices.Marshal.Copy(pixels, 0, frame.Address, width * height * 4);
                else
                    for (var y = 0; y < height; y++)
                        System.Runtime.InteropServices.Marshal.Copy(pixels, y * width * 4, frame.Address + y * frame.RowBytes, width * 4);
            }
            _shown = next;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (_shown < 0 || _disposed)
                return;
            var scale = Math.Min(Bounds.Width / width, Bounds.Height / height);
            var place = new Rect(Bounds.Size).CenterRect(new Rect(0, 0, width * scale, height * scale));
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.MediumQuality }))
                context.DrawImage(_bitmaps[_shown], new Rect(0, 0, width, height), place);
        }

        public void Dispose()
        {
            _disposed = true;
            foreach (var bitmap in _bitmaps)
                bitmap.Dispose();
        }
    }
}
