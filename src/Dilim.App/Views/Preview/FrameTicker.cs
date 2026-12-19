// Calls back once per picture of the screen while it runs. A frame asked for while the window is hidden, or right after
// another window closed, can get lost; a timer notices and goes on, so a video never stands still for that.

using Avalonia.Controls;
using Avalonia.Threading;

namespace Dilim.App.Views.Preview;

internal sealed class FrameTicker
{
    private const int LostAfter = 70;

    private readonly Control _owner;
    private readonly Action _tick;
    private readonly DispatcherTimer _watch;
    private long _last;
    private int _loop;

    public FrameTicker(Control owner, Action tick)
    {
        (_owner, _tick) = (owner, tick);
        _watch = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _watch.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - _last >= LostAfter)
                _tick(); // at the timer's pace until the screen's frames come again
            if (Environment.TickCount64 - _last >= LostAfter * 4)
                Request();
        };
    }

    public bool IsRunning => _watch.IsEnabled;

    public void Start()
    {
        if (IsRunning)
            return;
        _watch.Start();
        Request();
    }

    public void Stop()
    {
        _loop++;
        _watch.Stop();
    }

    private void Request()
    {
        if (TopLevel.GetTopLevel(_owner) is not { } top)
            return;
        var loop = ++_loop;
        _last = Environment.TickCount64;
        top.RequestAnimationFrame(_ => OnFrame(loop));
    }

    private void OnFrame(int loop)
    {
        if (loop != _loop || !IsRunning)
            return;
        _last = Environment.TickCount64;
        _tick();
        if (loop == _loop && IsRunning)
            TopLevel.GetTopLevel(_owner)?.RequestAnimationFrame(_ => OnFrame(loop));
    }
}
