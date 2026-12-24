// Connects the global input hook (SharpHook / libuiohook) to the GestureDetector and forwards detected
// gestures to the UI thread. Hook callbacks must return quickly: Windows silently removes a low-level hook
// whose callback takes longer than ~1 s, so no UI work happens here.

using System.Diagnostics;
using Avalonia.Threading;
using Dilim.Core.Platform;
using Dilim.Core.Settings;
using Microsoft.Extensions.Logging;
using SharpHook;
using SharpHook.Data;

namespace Dilim.App.Services.Triggers;

/// <summary>Global gesture detection. Events are raised on the UI thread with physical screen coordinates.</summary>
public sealed class TriggerService : IDisposable
{
    private readonly IPlatformServices _platform;
    private readonly ILogger<TriggerService> _log;
    private readonly GestureDetector _detector = new();
    private readonly string _ownProcess = Process.GetCurrentProcess().ProcessName;
    private EventLoopGlobalHook? _hook;
    private Thread? _hookThread;
    private volatile bool _hookEnabled; // the native hook is installed
    private readonly Func<EventLoopGlobalHook> _createHook;
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>DILIM_TRACE_GESTURES=1 logs each mouse press and scope decision, to find why a gesture doesn't fire.</summary>
    private static readonly bool Trace = Environment.GetEnvironmentVariable("DILIM_TRACE_GESTURES") == "1";

    public TriggerService(IPlatformServices platform, ILogger<TriggerService> log)
        : this(platform, log, () => new EventLoopGlobalHook(useBackgroundThreadForEventLoop: true))
    {
    }

    internal TriggerService(IPlatformServices platform, ILogger<TriggerService> log, Func<EventLoopGlobalHook> createHook)
    {
        _platform = platform;
        _log = log;
        _createHook = createHook;
        _detector.SystemDragThreshold = platform.SystemDragThreshold;
        _detector.ScopeFilter = InScope;

        _detector.DragStarted += (g, x, y) => Post(() => DragStarted?.Invoke(this, new GestureEventArgs(g, x, y)));
        _detector.DragEnded += (x, y) => Post(() => DragEnded?.Invoke(this, new GestureEventArgs(null, x, y)));
        _detector.HoldTriggered += (g, x, y) => Post(() => SelectionGesture?.Invoke(this, new GestureEventArgs(g, x, y)));
        _detector.KeyChordTriggered += (g, x, y) => Post(() => SelectionGesture?.Invoke(this, new GestureEventArgs(g, x, y)));
        _previewKeys.Triggered += action => Post(() => PreviewKey?.Invoke(this, action));
        _detector.HoldTimerRequested += (token, ms) =>
            _ = Task.Delay(ms).ContinueWith(_ => _detector.HoldElapsed(token), TaskScheduler.Default);
    }

    /// <summary>A modifier+drag started (files may be dragged). Show the donut and wait for DragEnter.</summary>
    public event EventHandler<GestureEventArgs>? DragStarted;

    /// <summary>The mouse button of an active drag gesture was released.</summary>
    public event EventHandler<GestureEventArgs>? DragEnded;

    /// <summary>A hold or keyboard gesture: open the donut for the file manager's current selection.</summary>
    public event EventHandler<GestureEventArgs>? SelectionGesture;

    /// <summary>The flip key went down while <see cref="WatchFlipKey"/> was on: flip the donut.</summary>
    public event EventHandler? FlipKeyPressed;

    /// <summary>The mouse wheel turned (up or down) while <see cref="WatchFlipKey"/> was on: flip the donut.</summary>
    public event EventHandler? FlipWheelTurned;

    public event EventHandler? EscapePressed;

    /// <summary>A key that concerns the preview (see <see cref="PreviewKeyDetector"/>). Whose window has the focus is not checked yet.</summary>
    public event EventHandler<PreviewKeyAction>? PreviewKey;

    private readonly PreviewKeyDetector _previewKeys = new();

    /// <summary>A preview is open: the arrow keys, Enter, Escape and clicks are reported too.</summary>
    public bool PreviewOpen { get => _previewKeys.PreviewOpen; set => _previewKeys.PreviewOpen = value; }

    private volatile bool _watchFlipKey;
    private volatile bool _watchEscape;
    public bool WatchEscape { get => _watchEscape; set => _watchEscape = value; }
    private volatile string? _flipKey = DonutSettings.DefaultFlipKey;
    private volatile bool _flipWheel = true;
    private bool _flipKeyDown; // hook thread only

    /// <summary>
    /// On while the drag-mode donut shows files: the flip key (Tab unless set otherwise) and the mouse wheel are
    /// reported (<see cref="FlipKeyPressed"/>, once per press, not for the repeats of a held key;
    /// <see cref="FlipWheelTurned"/>). During an OS drag the donut's window has no keyboard focus, so they reach Dilim
    /// only through the hook. Nothing is swallowed: the hook only listens (it runs on its own thread and can't hold an
    /// event back), Explorer and Finder ignore Tab during a drag, and with the donut closed neither is looked at.
    /// </summary>
    public bool WatchFlipKey
    {
        get => _watchFlipKey;
        set => _watchFlipKey = value;
    }

    /// <summary>The flip key went down or up (hook thread).</summary>
    private void OnFlipKey(bool down)
    {
        var repeat = down && _flipKeyDown;
        _flipKeyDown = down;
        if (down && !repeat && _watchFlipKey)
            Post(() => FlipKeyPressed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>A key went down or up (hook thread): the flip key's state is followed whether or not it is watched.</summary>
    private void OnKey(KeyCode code, bool down)
    {
        if (down && (_watchFlipKey || _watchEscape) && code == KeyCode.VcEscape)
            Post(() => EscapePressed?.Invoke(this, EventArgs.Empty));
        if (_flipKey is { } flip && string.Equals(KeyName(code), flip, StringComparison.OrdinalIgnoreCase))
            OnFlipKey(down);
    }

    /// <summary>The wheel turned (hook thread). Each notch is reported: the donut keeps one flip per turn.</summary>
    private void OnWheel(MouseWheelEventData wheel)
    {
        if (_watchFlipKey && _flipWheel && wheel.Direction == MouseWheelScrollDirection.Vertical && wheel.Rotation != 0)
            Post(() => FlipWheelTurned?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Last known cursor position (physical pixels).</summary>
    public (int X, int Y) LastCursor { get; private set; }

    public bool IsRunning => _hook?.IsRunning == true;
    public string? Error { get; private set; }

    /// <summary>
    /// Linux: libuiohook could not load its X11 back end (libuiohook-xrecord.so), usually a missing X library
    /// (libXtst, libXt) or not an X11 session. <see cref="Error"/> keeps the raw message.
    /// </summary>
    public bool LinuxBackendMissing { get; private set; }

    public event EventHandler? StatusChanged;

    private void NotifyStatus() => Post(() => StatusChanged?.Invoke(this, EventArgs.Empty));

    public void Apply(AppSettings settings)
    {
        _detector.Configure(settings.Triggers.Where(g => _platform.SupportsSelectionShortcut || g.Kind == TriggerKind.Drag).ToList());
        _detector.Paused = settings.Paused;
        _flipKey = settings.Donut.EffectiveFlipKey(settings.Triggers);
        _flipWheel = settings.Donut.FlipWithWheel;
        _previewKeys.SpaceEnabled = settings.PreviewWithSpace && !settings.Paused;
        _excluded = new HashSet<string>(settings.ExcludedProcesses.Select(p => p.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>macOS without Accessibility permission: gestures wait for it (and start by themselves once it is given).</summary>
    public bool NeedsPermission { get; private set; }

    private Timer? _permissionWatch;
    private Timer? _hookWatchdog;
    private readonly HookHealthWatchdog _health = new();
    private long _hookStartedAt;
    private long _lastHookEventAt;
    private long _lastKeyHookEventAt;
    private int _restarting;
    private (int X, int Y)? _checkedCursor; // at the last health check

    public void Start()
    {
        if (_hook is not null)
            return;
        if (!_platform.SupportsGlobalPointerGestures)
        {
            if (OperatingSystem.IsMacOS())
                WatchForPermission();
            return;
        }
        if (NeedsPermission)
        {
            NeedsPermission = false;
            NotifyStatus();
        }
        Error = null;
        LinuxBackendMissing = false;
        try
        {
            // Background threads: a hook that fails to stop can never keep Dilim running after it quits.
            _hookEnabled = false;
            _hook = _createHook();
            var startedAt = Environment.TickCount64;
            Volatile.Write(ref _hookStartedAt, startedAt);
            Volatile.Write(ref _lastHookEventAt, startedAt);
            Volatile.Write(ref _lastKeyHookEventAt, startedAt);
            _hook.HookEnabled += (_, _) => { _hookEnabled = true; _log.LogInformation("Global input hook started"); NotifyStatus(); };
            _hook.HookDisabled += (_, _) => { _log.LogInformation("Global input hook stopped"); NotifyStatus(); };
            _hook.MousePressed += (_, e) =>
            {
                NoteHookEvent(isKey: false);
                var modifiers = LiveModifiers(e.RawEvent.Mask);
                if (Trace)
                    _log.LogInformation("Trace: press {Button} at {X},{Y}, mask {Mask} = {Modifiers}", e.Data.Button, e.Data.X, e.Data.Y, e.RawEvent.Mask, modifiers);
                var (x, y) = ButtonPoint(e);
                _detector.MouseDown(Map(e.Data.Button), x, y, modifiers);
            };
            _hook.MouseReleased += (_, e) =>
            {
                NoteHookEvent(isKey: false);
                var (x, y) = ButtonPoint(e);
                _detector.MouseUp(Map(e.Data.Button), x, y);
                _previewKeys.Clicked();
            };
            _hook.MouseDragged += (_, e) => { NoteHookEvent(isKey: false); OnMove(e); };
            _hook.MouseMoved += (_, e) => { NoteHookEvent(isKey: false); OnMove(e); };
            _hook.MouseDraggedRelative += (_, e) => { NoteHookEvent(isKey: false); OnRelativeMove(e); };
            _hook.MouseMovedRelative += (_, e) => { NoteHookEvent(isKey: false); OnRelativeMove(e); };
            _hook.KeyPressed += (_, e) =>
            {
                NoteHookEvent(isKey: true);
                if (_platform.IsInjectingInput)
                    return;
                if (_platform.CursorPosition is { } cursor)
                {
                    LastCursor = cursor;
                    _detector.SetCursor(cursor.X, cursor.Y);
                }
                var modifiers = LiveModifiers(e.RawEvent.Mask);
                var key = KeyName(e.Data.KeyCode);
                OnKey(e.Data.KeyCode, down: true);
                _detector.KeyDown(key, modifiers);
                _previewKeys.Down(key, modifiers, Environment.TickCount64);
            };
            _hook.KeyReleased += (_, e) =>
            {
                NoteHookEvent(isKey: true);
                if (_platform.IsInjectingInput)
                    return;
                OnKey(e.Data.KeyCode, down: false);
                _previewKeys.Up(KeyName(e.Data.KeyCode), Environment.TickCount64);
            };
            _hook.MouseWheel += (_, e) => { NoteHookEvent(isKey: false); OnWheel(e.Data); };
            // Own the actual Run thread. SharpHook's RunAsync task completes BEFORE its finally
            // clears the native callback, so awaiting that task alone is not a safe restart barrier.
            var hook = _hook;
            _hookThread = new Thread(() =>
            {
                try
                {
                    hook.Run();
                }
                catch (Exception ex)
                {
                    ReportFailure(ex.GetBaseException(), "Global input hook failed; gestures are unavailable");
                }
                finally
                {
                    NotifyStatus();
                }
            })
            { IsBackground = true, Name = "Dilim global input" };
            _hookThread.Start();
            StartHookWatchdog();
        }
        catch (Exception ex)
        {
            // e.g. macOS without Accessibility permission. The app keeps working via the drop zone / context menu.
            Dispose();
            ReportFailure(ex, "Could not start the global input hook");
            NotifyStatus();
        }
    }

    private void NoteHookEvent(bool isKey)
    {
        var now = Environment.TickCount64;
        Volatile.Write(ref _lastHookEventAt, now);
        if (isKey)
            Volatile.Write(ref _lastKeyHookEventAt, now);
    }

    private ModifierKeys LiveModifiers(EventMask mask) => _platform.CurrentModifiers ?? Map(mask);

    private void StartHookWatchdog()
    {
        if (_platform.MillisecondsSinceLastOsInput is null)
            return;
        // Clear any pre-existing key-press bits before the first interval.
        _platform.PollAnyStandardKeyPressed();
        _checkedCursor = _platform.CursorPosition;
        _health.Reset(Environment.TickCount64);
        _hookWatchdog?.Dispose();
        _hookWatchdog = new Timer(_ => CheckHookHealth(), null, HookHealthWatchdog.CheckIntervalMs, HookHealthWatchdog.CheckIntervalMs);
    }

    private void CheckHookHealth()
    {
        if (_hook is null || Volatile.Read(ref _restarting) != 0)
            return;
        var now = Environment.TickCount64;
        var threadAlive = _hookThread is { IsAlive: true };
        var cursor = _platform.CursorPosition;
        var cursorMoved = cursor is not null && _checkedCursor is not null && cursor != _checkedCursor;
        _checkedCursor = cursor;
        var reason = _health.Evaluate(
            now,
            threadAlive,
            Volatile.Read(ref _hookStartedAt),
            Volatile.Read(ref _lastHookEventAt),
            Volatile.Read(ref _lastKeyHookEventAt),
            _platform.MillisecondsSinceLastOsInput,
            cursorMoved,
            _platform.PollAnyStandardKeyPressed(),
            _platform.IsForegroundElevated);
        if (reason is null || Interlocked.CompareExchange(ref _restarting, 1, 0) != 0)
            return;
        _log.LogWarning("Global input hook stopped seeing events ({Reason}); reinstalling it", reason);
        Post(() =>
        {
            try
            {
                if (_hook is null)
                    return;
                Dispose();
                Start();
            }
            finally
            {
                Volatile.Write(ref _restarting, 0);
            }
        });
    }

    private void ReportFailure(Exception exception, string message)
    {
        // The raw libuiohook result goes to the log either way (the packaged-app smoke test looks for it).
        var result = (exception as HookException)?.Result.ToString() ?? "none";
        _log.LogError(exception, "{Message} (libuiohook result: {Result})", message, result);
        LinuxBackendMissing = OperatingSystem.IsLinux() && IsMissingLinuxBackend(exception);
        Error = exception.Message;
    }

    /// <summary>libuiohook's loader could not dlopen its Linux back end (ErrorLinuxLoadBackend).</summary>
    internal static bool IsMissingLinuxBackend(Exception exception) =>
        exception is HookException { Result: UioHookResult.ErrorLinuxLoadBackend };

    // Wayland (experimental): presses carry no position and a mouse only moves relatively, while tablets and virtual
    // machines still send absolute moves. So a running estimate is kept: absolute moves set it, relative moves add to
    // it, and presses start from it. It is only good for the drag threshold and drifts over a long hover. Placing the
    // donut at the real cursor is a KWin script's job (installer/linux/kwin), and LastCursor is left alone because
    // the estimate is not a screen position.
    private int _estX, _estY;

    private (int X, int Y) ButtonPoint(MouseHookEventArgs e) =>
        _platform.PressCarriesPosition ? (e.Data.X, e.Data.Y) : (_estX, _estY);

    private void OnMove(MouseHookEventArgs e)
    {
        (_estX, _estY) = (e.Data.X, e.Data.Y);
        LastCursor = (e.Data.X, e.Data.Y);
        _detector.MouseMove(e.Data.X, e.Data.Y, LiveModifiers(e.RawEvent.Mask), HeldButton(e.RawEvent.Mask));
    }

    private void OnRelativeMove(MouseHookEventArgs e)
    {
        _estX += e.Data.X;
        _estY += e.Data.Y;
        var modifiers = LiveModifiers(e.RawEvent.Mask);
        if (Trace && HeldButton(e.RawEvent.Mask) != TriggerMouseButton.None)
            _log.LogInformation("Trace: relative move {Dx},{Dy} -> {X},{Y}, mask {Mask} = {Modifiers}", e.Data.X, e.Data.Y, _estX, _estY, e.RawEvent.Mask, modifiers);
        _detector.MouseMove(_estX, _estY, modifiers, HeldButton(e.RawEvent.Mask));
    }

    private bool InScope(TriggerGesture gesture, int x, int y)
    {
        var process = _platform.ProcessNameAt(x, y);
        if (Trace)
            _log.LogInformation("Trace: {Gesture} at {X},{Y} over {Process}", gesture.Kind, x, y, process ?? "(none)");
        if (process is not null && (string.Equals(process, _ownProcess, StringComparison.OrdinalIgnoreCase) || _excluded.Contains(process)))
            return false;
        return gesture.Scope == TriggerScope.Anywhere || _platform.IsFileManagerAt(x, y);
    }

    private static void Post(Action action) => Dispatcher.UIThread.Post(action);

    internal static TriggerMouseButton Map(MouseButton button) => button switch
    {
        MouseButton.Button1 => TriggerMouseButton.Left,
        MouseButton.Button2 => TriggerMouseButton.Right,
        MouseButton.Button3 => TriggerMouseButton.Middle,
        MouseButton.Button4 => TriggerMouseButton.X1,
        MouseButton.Button5 => TriggerMouseButton.X2,
        _ => TriggerMouseButton.None,
    };

    internal static ModifierKeys Map(EventMask mask)
    {
        var result = ModifierKeys.None;
        if (mask.HasCtrl()) result |= ModifierKeys.Ctrl;
        if (mask.HasAlt()) result |= ModifierKeys.Alt;
        if (mask.HasShift()) result |= ModifierKeys.Shift;
        if (mask.HasMeta()) result |= ModifierKeys.Meta;
        return result;
    }

    internal static TriggerMouseButton HeldButton(EventMask mask) =>
        mask.HasFlag(EventMask.Button1) ? TriggerMouseButton.Left
        : mask.HasFlag(EventMask.Button2) ? TriggerMouseButton.Right
        : mask.HasFlag(EventMask.Button3) ? TriggerMouseButton.Middle
        : mask.HasFlag(EventMask.Button4) ? TriggerMouseButton.X1
        : mask.HasFlag(EventMask.Button5) ? TriggerMouseButton.X2
        : TriggerMouseButton.None;

    /// <summary>"VcSpace" → "Space".</summary>
    internal static string KeyName(KeyCode code)
    {
        var name = code.ToString();
        return name.StartsWith("Vc", StringComparison.Ordinal) ? name[2..] : name;
    }

    /// <summary>
    /// Checks every two seconds whether the user switched Dilim on under Accessibility, then starts the gestures;
    /// no restart needed.
    /// </summary>
    private void WatchForPermission()
    {
        if (!NeedsPermission)
        {
            NeedsPermission = true;
            _log.LogInformation("Gestures wait for the Accessibility permission");
            NotifyStatus();
        }
        _permissionWatch ??= new Timer(_ =>
        {
            if (!_platform.SupportsGlobalPointerGestures)
                return;
            _permissionWatch?.Dispose();
            _permissionWatch = null;
            _log.LogInformation("Accessibility permission granted");
            Post(Start);
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        _permissionWatch?.Dispose();
        _permissionWatch = null;
        _hookWatchdog?.Dispose();
        _hookWatchdog = null;
        if (_hook is not { } hook)
            return;
        try
        {
            if (!StopHook(hook))
            {
                Error = "The previous global input hook did not finish stopping. Retry after it exits.";
                _log.LogWarning("Global input hook shutdown timed out; keeping the previous hook to prevent overlap");
                NotifyStatus();
                return; // Keep ownership: starting a second native hook would corrupt the first one.
            }
        }
        catch (HookException ex)
        {
            // Quitting goes on: the hook runs on background threads, which end with the process.
            _log.LogWarning(ex, "Could not stop the global input hook");
            Error = ex.Message;
            NotifyStatus();
            return; // Keep ownership, as above.
        }
        hook.Dispose(); // nothing can call the hook any more: only its event queue is left to close
        _hook = null;
        _hookThread = null;
    }

    /// <summary>
    /// Stops the native hook and waits for its thread; false when that takes too long. The hook must not be disposed
    /// before this: SharpHook's Dispose closes the event queue first and stops the hook afterwards, and a key or a
    /// mouse move in between throws inside the native callback, which ends the process. Its Run thread must also
    /// finish its finally block before another hook installs the process-wide callback, or the old thread clears it.
    /// </summary>
    private bool StopHook(EventLoopGlobalHook hook)
    {
        if (_hookThread is not { IsAlive: true } thread)
            return true;
        // A hook that is still being installed can't be told to stop yet.
        var starting = Stopwatch.StartNew();
        while (!_hookEnabled && starting.ElapsedMilliseconds < 1000 && !thread.Join(5))
        {
        }
        hook.Stop();
        return thread.Join(TimeSpan.FromSeconds(5));
    }
}

/// <summary>Gesture notification with physical screen coordinates.</summary>
public sealed class GestureEventArgs(TriggerGesture? gesture, int x, int y) : EventArgs
{
    public TriggerGesture? Gesture { get; } = gesture;
    public int X { get; } = x;
    public int Y { get; } = y;
}

/// <summary>
/// Detects when Windows silently evicts a low-level input hook (after UAC, sleep/resume, or a stalled hook chain)
/// while the user is actively typing or using the mouse in non-elevated windows.
/// </summary>
internal sealed class HookHealthWatchdog
{
    internal const long CheckIntervalMs = 5_000;
    internal const long SleepGapMs = 25_000;
    internal const long InputSilenceMs = 2_500;
    internal const long RestartCooldownMs = 15_000;
    internal const long RestartWindowMs = 5 * 60_000;
    internal const int MaxRestartsInWindow = 6;

    private long _lastCheckAt;
    private long _lastRestartAt = long.MinValue / 2;
    private long _windowStartAt;
    private int _restartsInWindow;
    private int _missedKeyChecks;
    private int _missedInputChecks;
    private bool _lastCheckWasElevated;

    public void Reset(long now)
    {
        _lastCheckAt = now;
        _missedKeyChecks = 0;
        _missedInputChecks = 0;
        _lastCheckWasElevated = false;
    }

    /// <summary>Returns a short reason to reinstall the hook, or null when the hook looks healthy.</summary>
    public string? Evaluate(long now, bool hookThreadAlive, long hookStartedAt, long lastHookEventAt, long lastKeyHookEventAt,
        long? msSinceLastOsInput, bool cursorMoved, bool anyKeyStruck, bool foregroundElevated)
    {
        var prevCheck = _lastCheckAt;
        var prevElevated = _lastCheckWasElevated;
        _lastCheckAt = now;
        _lastCheckWasElevated = foregroundElevated;

        if (!CanRestart(now))
            return null;

        if (!hookThreadAlive)
            return RecordRestart(now, "the hook thread ended");

        var wokeFromSleep = prevCheck > 0 && now - prevCheck > SleepGapMs;
        if (foregroundElevated || prevElevated)
        {
            // UIPI intentionally hides input in elevated windows from medium-integrity hooks.
            _missedKeyChecks = 0;
            _missedInputChecks = 0;
            return null;
        }

        var baseline = Math.Max(hookStartedAt, lastHookEventAt);
        var keyBaseline = Math.Max(hookStartedAt, lastKeyHookEventAt);

        if (wokeFromSleep && msSinceLastOsInput is <= 10_000 && now - msSinceLastOsInput.Value - baseline > InputSilenceMs)
            return RecordRestart(now, "the process resumed from sleep and missed input");

        // Recent OS input alone proves nothing: Windows also counts input that no low-level hook is shown, such as
        // scrolling with two fingers on a precision touchpad. A cursor that moved would have reached the mouse hook.
        if (cursorMoved && msSinceLastOsInput < CheckIntervalMs && prevCheck > 0 && baseline <= prevCheck)
        {
            if (++_missedInputChecks >= 2)
                return RecordRestart(now, "the cursor moved without any hook event");
        }
        else
        {
            _missedInputChecks = 0;
        }

        if (anyKeyStruck && prevCheck > 0 && keyBaseline <= prevCheck)
        {
            if (++_missedKeyChecks >= 2)
                return RecordRestart(now, "keys were pressed without the keyboard hook firing");
        }
        else
        {
            _missedKeyChecks = 0;
        }

        return null;
    }

    private bool CanRestart(long now)
    {
        if (now - _lastRestartAt < RestartCooldownMs)
            return false;
        if (now - _windowStartAt > RestartWindowMs)
        {
            _windowStartAt = now;
            _restartsInWindow = 0;
        }
        return _restartsInWindow < MaxRestartsInWindow;
    }

    private string RecordRestart(long now, string reason)
    {
        _lastRestartAt = now;
        _restartsInWindow++;
        _missedKeyChecks = 0;
        _missedInputChecks = 0;
        return reason;
    }
}
