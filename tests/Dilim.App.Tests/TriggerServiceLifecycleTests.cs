// Verifies that retrying gestures waits for the previous native hook to release its shared callback, that
// Wayland's relative mouse motion still starts a drag gesture, and that Tab is reported (to flip the drag donut) only
// while asked for.

using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Dilim.App.Services.Triggers;
using Dilim.Core.Platform;
using Dilim.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using SharpHook;
using SharpHook.Data;
using SharpHook.Providers;

namespace Dilim.App.Tests;

public sealed class TriggerServiceLifecycleTests
{
    [AvaloniaFact]
    public async Task Retry_waits_for_old_native_cleanup_and_keeps_new_callback()
    {
        var provider = new DelayedProvider();
        var keys = 0;
        using var service = Create(provider, () => Interlocked.Increment(ref keys));
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));
        var cancellation = TestContext.Current.CancellationToken;
        var stopping = Task.Factory.StartNew(service.Dispose, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(provider.StopRequested.Wait(2000, cancellation));
            Assert.NotSame(stopping, await Task.WhenAny(stopping, Task.Delay(75, cancellation)));
        }
        finally
        {
            provider.AllowExit.Set();
            await stopping.WaitAsync(TimeSpan.FromSeconds(2), cancellation);
        }
        Assert.False(provider.HasCallback);
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 2, 2000));
        provider.PressKey();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref keys) == 1, 2000));
        Assert.True(service.IsRunning);
        Assert.True(provider.HasCallback);
    }

    [AvaloniaFact]
    public void Repeated_retries_keep_delivering_input()
    {
        var provider = new DelayedProvider();
        provider.AllowExit.Set();
        var keys = 0;
        using var service = Create(provider, () => Interlocked.Increment(ref keys));
        for (var i = 1; i <= 30; i++)
        {
            service.Start();
            Assert.True(SpinWait.SpinUntil(() => provider.Runs == i, 2000));
            provider.PressKey();
            var expected = i;
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref keys) == expected, 2000));
            service.Dispose();
        }
        Assert.Equal(30, keys);
    }

    [AvaloniaFact]
    public void Failed_stop_does_not_start_a_second_hook()
    {
        var provider = new DelayedProvider { FailStop = true };
        provider.AllowExit.Set();
        using var service = Create(provider, () => { });
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));
        try
        {
            service.Dispose();
            Assert.NotNull(service.Error);
            service.Start();
            Assert.Equal(1, provider.Runs);
        }
        finally
        {
            provider.StopRequested.Set();
            service.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Input_that_arrives_while_the_hook_stops_does_not_end_the_program(bool failsOnce)
    {
        // A key or a mouse move between "stop" and the end of the native hook runs in a native callback: an exception
        // there ends the process. SharpHook's own Dispose closes its event queue first and throws exactly then.
        var provider = new DelayedProvider { FailStop = failsOnce };
        var keys = 0;
        using var service = Create(provider, () => Interlocked.Increment(ref keys));
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1 && service.IsRunning, 2000));
        if (failsOnce)
        {
            service.Dispose(); // the native stop fails: the hook goes on running, and so does its input
            Assert.NotNull(service.Error);
            Assert.Null(Record.Exception(provider.PressKey));
            provider.FailStop = false;
        }
        var cancellation = TestContext.Current.CancellationToken;
        var stopping = Task.Factory.StartNew(service.Dispose, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(provider.StopRequested.Wait(2000, cancellation));
            for (var i = 0; i < 20; i++)
            {
                Assert.Null(Record.Exception(provider.PressKey));
                Assert.Null(Record.Exception(() => provider.PostMouse(EventType.MouseMoved, (short)i, 5, EventMask.None)));
            }
        }
        finally
        {
            provider.AllowExit.Set();
            await stopping.WaitAsync(TimeSpan.FromSeconds(3), cancellation);
        }
        Assert.False(provider.HasCallback);

        // The next hook works as before.
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 2, 2000));
        var before = Volatile.Read(ref keys);
        provider.PressKey();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref keys) > before, 2000));
    }

    [AvaloniaFact]
    public void Stopping_a_hook_that_has_only_just_started_still_stops_it()
    {
        for (var i = 0; i < 40; i++)
        {
            var provider = new DelayedProvider();
            provider.AllowExit.Set();
            var service = Create(provider, () => { });
            service.Start();
            service.Dispose(); // the hook's thread may not have reached the native hook yet
            Assert.Null(service.Error);
            Assert.False(service.IsRunning);
            Assert.False(provider.HasCallback);
        }
    }

    private const EventMask Held = EventMask.LeftCtrl | EventMask.Button1;

    [AvaloniaFact]
    public void Wayland_relative_motion_adds_to_the_cursor_estimate_that_presses_start_from()
    {
        // Wayland reports presses at (0, 0) and a mouse only moves relatively; LastCursor must not take the estimate.
        var (provider, service, started) = StartGesture(wayland: true);

        provider.PostMouse(EventType.MouseMovedRelative, 500, 400, EventMask.None); // estimate before the press
        provider.PostMouse(EventType.MousePressed, 0, 0, Held);
        provider.PostMouse(EventType.MouseDraggedRelative, 3, 0, Held); // under the drag threshold
        provider.PostMouse(EventType.MouseDraggedRelative, 3, 1, Held); // 6 from the press: over it

        var e = WaitForStart(started);
        Assert.Equal((506, 401), (e.X, e.Y));
        Assert.Equal((0, 0), service.LastCursor);
    }

    [AvaloniaFact]
    public void Wayland_absolute_pointer_moves_set_the_estimate()
    {
        // Tablets and virtual machines still send absolute moves, while their presses arrive at (0, 0).
        var (provider, service, started) = StartGesture(wayland: true);

        provider.PostMouse(EventType.MouseMoved, 100, 200, EventMask.None);
        provider.PostMouse(EventType.MousePressed, 0, 0, Held);
        provider.PostMouse(EventType.MouseDragged, 101, 200, Held); // 1 from the press: must not start
        provider.PostMouse(EventType.MouseDragged, 110, 200, Held);

        var e = WaitForStart(started);
        Assert.Equal((110, 200), (e.X, e.Y));
        Assert.Equal((110, 200), service.LastCursor);
    }

    [AvaloniaFact]
    public void Off_Wayland_presses_and_the_cursor_keep_their_coordinates()
    {
        var (provider, service, started) = StartGesture(wayland: false);

        provider.PostMouse(EventType.MousePressed, 50, 60, Held);
        provider.PostMouse(EventType.MouseDragged, 60, 60, Held);

        var e = WaitForStart(started);
        Assert.Equal((60, 60), (e.X, e.Y));
        Assert.Equal((60, 60), service.LastCursor);
    }

    [AvaloniaFact]
    public void Tab_is_reported_only_while_watched_and_once_per_press()
    {
        var provider = new DelayedProvider();
        provider.AllowExit.Set();
        using var service = Create(provider, () => { });
        var flips = 0;
        service.FlipKeyPressed += (_, _) => flips++;
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));

        // The donut is closed: Tab is none of Dilim's business.
        provider.PostKey(EventType.KeyPressed, KeyCode.VcTab);
        provider.PostKey(EventType.KeyReleased, KeyCode.VcTab);
        Assert.Equal(0, Settle(() => flips));

        service.WatchFlipKey = true;
        provider.PostKey(EventType.KeyPressed, KeyCode.VcTab, EventMask.LeftCtrl); // the drag's modifier still held
        Assert.Equal(1, Settle(() => flips));
        provider.PostKey(EventType.KeyPressed, KeyCode.VcTab); // the key repeating while held: no second flip
        provider.PostKey(EventType.KeyPressed, KeyCode.VcA);
        Assert.Equal(1, Settle(() => flips));
        provider.PostKey(EventType.KeyReleased, KeyCode.VcTab);
        provider.PostKey(EventType.KeyPressed, KeyCode.VcTab);
        Assert.Equal(2, Settle(() => flips));

        service.WatchFlipKey = false;
        provider.PostKey(EventType.KeyReleased, KeyCode.VcTab);
        provider.PostKey(EventType.KeyPressed, KeyCode.VcTab);
        Assert.Equal(2, Settle(() => flips));
    }

    [AvaloniaFact]
    public void Escape_is_forwarded_only_while_a_donut_is_watched()
    {
        var provider = new DelayedProvider(); provider.AllowExit.Set();
        using var service = Create(provider, () => { });
        var closed = 0; service.EscapePressed += (_, _) => closed++;
        service.Start(); Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));
        provider.PostKey(EventType.KeyPressed, KeyCode.VcEscape);
        Assert.Equal(0, Settle(() => closed));
        service.WatchFlipKey = true; provider.PostKey(EventType.KeyPressed, KeyCode.VcEscape);
        Assert.Equal(1, Settle(() => closed));
        service.WatchFlipKey = false; provider.PostKey(EventType.KeyPressed, KeyCode.VcEscape);
        Assert.Equal(1, Settle(() => closed));
        service.WatchEscape = true; provider.PostKey(EventType.KeyPressed, KeyCode.VcEscape);
        Assert.Equal(2, Settle(() => closed));
    }

    /// <summary>Runs the work the hook posted to the UI thread for a moment, then reads the value.</summary>
    internal static T Settle<T>(Func<T> read)
    {
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(10);
            Dispatcher.UIThread.RunJobs();
        }
        return read();
    }

    private static (DelayedProvider Provider, TriggerService Service, Func<GestureEventArgs?> Started) StartGesture(bool wayland)
    {
        var provider = new DelayedProvider();
        provider.AllowExit.Set();
        var service = Create(provider, () => { }, wayland);
        // Ctrl + left drag on every OS: the default drag gesture uses Option on macOS, which these presses don't hold.
        service.Apply(new AppSettings { Triggers = [new TriggerGesture { Modifiers = ModifierKeys.Ctrl }] });
        GestureEventArgs? started = null;
        service.DragStarted += (_, e) => started = e;
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));
        return (provider, service, () => started);
    }

    private static GestureEventArgs WaitForStart(Func<GestureEventArgs?> started)
    {
        Assert.True(SpinWait.SpinUntil(() => { Dispatcher.UIThread.RunJobs(); return started() is not null; }, 2000));
        return started()!;
    }

    internal static TriggerService Create(DelayedProvider provider, Action key, bool wayland = false) =>
        new(new NullPlatformServicesForHooks { PressCarriesPosition = !wayland }, NullLogger<TriggerService>.Instance, () =>
        {
            var hook = new EventLoopGlobalHook(provider, useBackgroundThreadForEventLoop: true);
            hook.KeyPressed += (_, _) => key();
            return hook;
        });

    // Models libuiohook's process-wide callback and asynchronous native shutdown. No OS input is hooked.
    internal sealed class DelayedProvider : IGlobalHookProvider
    {
        private readonly object _gate = new();
        private DispatchProc? _callback;
        private nint _data;
        private int _runs;
        public readonly ManualResetEventSlim StopRequested = new();
        public readonly ManualResetEventSlim AllowExit = new();
        public bool FailStop;
        public bool KeyTypedEnabled { get; set; }
        public int Runs => Volatile.Read(ref _runs);
        public bool HasCallback { get { lock (_gate) return _callback is not null; } }

        public void SetDispatchProc(DispatchProc? callback, nint data)
        {
            lock (_gate) { _callback = callback; _data = data; }
        }
        public UioHookResult Run()
        {
            StopRequested.Reset();
            Post(new UioHookEvent { Type = EventType.HookEnabled }); // as the native hook does once it is installed
            Interlocked.Increment(ref _runs);
            StopRequested.Wait();
            AllowExit.Wait();
            return UioHookResult.Success;
        }
        private void Post(UioHookEvent e)
        {
            lock (_gate)
                _callback?.Invoke(ref e, _data);
        }
        public UioHookResult RunKeyboard() => Run();
        public UioHookResult RunMouse() => Run();
        public UioHookResult Stop()
        {
            if (FailStop) return UioHookResult.Failure;
            StopRequested.Set();
            return UioHookResult.Success;
        }
        public void PostMouse(EventType type, short x, short y, EventMask mask)
        {
            lock (_gate)
            {
                var e = new UioHookEvent
                {
                    Type = type,
                    Mask = mask,
                    Mouse = new MouseEventData { Button = MouseButton.Button1, X = x, Y = y },
                };
                _callback?.Invoke(ref e, _data);
            }
        }

        public void PostKey(EventType type, KeyCode code, EventMask mask = EventMask.None)
        {
            lock (_gate)
            {
                var e = new UioHookEvent { Type = type, Mask = mask, Keyboard = new KeyboardEventData { KeyCode = code } };
                _callback?.Invoke(ref e, _data);
            }
        }

        public void PostWheel(short rotation, MouseWheelScrollDirection direction = MouseWheelScrollDirection.Vertical)
        {
            lock (_gate)
            {
                var e = new UioHookEvent
                {
                    Type = EventType.MouseWheel,
                    Wheel = new MouseWheelEventData { Rotation = rotation, Delta = 1, Direction = direction },
                };
                _callback?.Invoke(ref e, _data);
            }
        }

        public void PressKey()
        {
            lock (_gate)
            {
                var e = new UioHookEvent { Type = EventType.KeyPressed, Keyboard = new KeyboardEventData { KeyCode = KeyCode.VcA } };
                _callback?.Invoke(ref e, _data);
            }
        }
    }

    [AvaloniaFact]
    public void Stuck_hook_modifier_mask_is_overridden_by_live_platform_modifiers()
    {
        var provider = new DelayedProvider();
        provider.AllowExit.Set();
        var platform = new NullPlatformServicesForHooks { LiveModifiers = ModifierKeys.None };
        using var service = new TriggerService(platform, NullLogger<TriggerService>.Instance,
            () => new EventLoopGlobalHook(provider, useBackgroundThreadForEventLoop: true));
        var actions = new List<PreviewKeyAction>();
        service.PreviewKey += (_, action) => actions.Add(action);
        service.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.Runs == 1, 2000));

        // Simulate a stale libuiohook mask (e.g. Win/Alt stuck after UAC or RustyFiles Win-key interception).
        provider.PostKey(EventType.KeyPressed, KeyCode.VcSpace, EventMask.LeftMeta | EventMask.LeftAlt);
        provider.PostKey(EventType.KeyReleased, KeyCode.VcSpace, EventMask.LeftMeta | EventMask.LeftAlt);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return actions.Count == 1;
        }, 2000));
        Assert.Equal([PreviewKeyAction.Toggle], actions);

        // Synthetic keystrokes injected by Dilim itself (e.g. reading RustyFiles desktop selection) are ignored.
        platform.Injecting = true;
        provider.PostKey(EventType.KeyPressed, KeyCode.VcSpace);
        provider.PostKey(EventType.KeyReleased, KeyCode.VcSpace);
        Thread.Sleep(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(actions);
    }

    internal sealed class NullPlatformServicesForHooks : IPlatformServices
    {
        public ModifierKeys? LiveModifiers { get; init; }
        public ModifierKeys? CurrentModifiers => LiveModifiers;
        public bool Injecting { get; set; }
        public bool IsInjectingInput => Injecting;
        public bool PressCarriesPosition { get; init; } = true;
        public bool IsFileManagerAt(int x, int y) => true;
        public string? ProcessNameAt(int x, int y) => "explorer";
        public IReadOnlyList<string> GetFileManagerSelection() => [];
        public int SystemDragThreshold => 4;
        public bool PrefersReducedMotion => false;
        public void SetStartWithSystem(bool enabled, string executablePath) { }
        public void SetContextMenu(bool enabled, string executablePath, string label) { }
        public ModernContextMenuState GetModernContextMenuState(string executablePath) => ModernContextMenuState.Unsupported;
        public Task<ModernContextMenuResult> SetModernContextMenuAsync(bool enabled, string executablePath) => Task.FromResult(new ModernContextMenuResult(false));
        public void RevealInFileManager(string path) { }
        public void RaiseTopmost(nint windowHandle) { }
    }
}
