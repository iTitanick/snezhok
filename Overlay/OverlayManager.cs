using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;
using Microsoft.Win32;
using SnowDesktop.Models;
using SnowDesktop.Native;
using SnowDesktop.Rendering;
using SnowDesktop.Services;
using SnowDesktop.Simulation;
using SnowDesktop.Tracking;

namespace SnowDesktop.Overlay;

public sealed class OverlayManager : IDisposable
{
    private readonly SnowSettings _settings;
    private readonly WindowSurfaceTracker _tracker = new();
    private readonly SnowSimulation _simulation = new();
    private readonly SnowRenderer _renderer = new();
    private readonly SnowAudioService _audio = new();
    private sealed class MonitorOverlaySlot
    {
        public required OverlayWindow Window { get; init; }
        public required string DeviceName { get; init; }
        public required int HardwareHz { get; init; }
        public int TargetFps { get; set; }
        public float PresentAccum { get; set; }
    }

    private readonly List<OverlayWindow> _windows = new();
    private readonly List<MonitorOverlaySlot> _monitorSlots = new();
    private readonly HashSet<IntPtr> _overlayHwnds = new();
    private readonly Dispatcher _dispatcher;
    private readonly Action _tickAction;
    private readonly Stopwatch _stopwatch = new();
    private readonly ManualResetEventSlim _pauseGate = new(false);
    private readonly CancellationTokenSource _cts = new();

    private Thread? _pacerThread;
    private Rectangle[] _monitors = Array.Empty<Rectangle>();
    private HashSet<IntPtr> _excludedHwndsSnapshot = new();
    private SurfaceCaptureResult? _pendingCapture;
    private int _captureInFlight;
    private int _tickPending;
    private int _masterTargetFps = 60;
    private float _smoothedDt;
    private float _surfaceSyncAccum = 1f;
    private float _topMostAccum = 0f;
    private bool _timerPeriodActive;
    private bool _playMode;
    private bool _disposed;

    public bool IsPlayMode => _playMode;
    public event Action<bool>? PlayModeChanged;

    public OverlayManager(SnowSettings settings)
    {
        _settings = settings;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _tickAction = OnTick;

        RebuildOverlays();
        _settings.Changed += OnSettingsChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public void Start()
    {
        if (_disposed)
            return;

        if (!_timerPeriodActive)
        {
            Win32.timeBeginPeriod(1);
            _timerPeriodActive = true;
        }

        // Immediate initial surface capture so snowdrifts know window bounds on frame 1.
        SurfaceCaptureResult initial = _tracker.CaptureSurfaces(
            _excludedHwndsSnapshot,
            _monitors,
            _settings.AccumulateOnWindows,
            _settings.AccumulateOnTaskbar);
        _simulation.SyncSurfaces(initial);

        _stopwatch.Restart();
        _smoothedDt = 1f / 60f;
        _surfaceSyncAccum = 0f;

        if (!_settings.IsPaused)
        {
            _pauseGate.Set();
        }

        if (_pacerThread is null)
        {
            _pacerThread = new Thread(FramePacerLoop)
            {
                IsBackground = true,
                Name = "SnezhokFramePacer",
                Priority = ThreadPriority.AboveNormal
            };
            _pacerThread.Start();
        }
    }

    public void SetPaused(bool paused)
    {
        _settings.IsPaused = paused;
        _settings.Save();

        if (paused)
        {
            _pauseGate.Reset();
            _audio.StopAll();
            SetPlayMode(false);
            for (int i = 0; i < _windows.Count; i++)
            {
                _windows[i].Clear();
            }
        }
        else
        {
            _stopwatch.Restart();
            _smoothedDt = 1f / 60f;
            _surfaceSyncAccum = 1f;
            _pauseGate.Set();
        }
    }

    public void SetPlayMode(bool enabled)
    {
        if (_playMode == enabled)
            return;

        _playMode = enabled;
        if (_windows.Count > 0)
        {
            _windows[0].SetExitPlayHotkey(enabled);
        }

        UpdateWindowClickThrough(hasCursor: false, 0, 0);
        PlayModeChanged?.Invoke(_playMode);
    }

    public void TogglePlayMode() => SetPlayMode(!_playMode);

    public void ShakeSnow()
    {
        _simulation.ShakeAllSnow();
    }

    public void TriggerSnowplow()
    {
        _simulation.TriggerSnowplow();
    }

    public void SpawnSnowmanOnTaskbar()
    {
        _simulation.SpawnSnowmanOnTaskbar();
    }

    public void ClearSnowmen()
    {
        _simulation.ClearSnowmen();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(RebuildOverlays);
    }

    private void OnSettingsChanged()
    {
        if (_disposed)
            return;
        _dispatcher.BeginInvoke(RefreshMonitorTargetRates);
    }

    private void RefreshMonitorTargetRates()
    {
        int maxFps = 60;
        if (_monitorSlots.Count > 0)
        {
            maxFps = 30;
            for (int i = 0; i < _monitorSlots.Count; i++)
            {
                MonitorOverlaySlot slot = _monitorSlots[i];
                int configured = _settings.MonitorRefreshRates.TryGetValue(slot.DeviceName, out int val) && val > 0
                    ? val
                    : 0;
                int target = configured > 0 ? Math.Clamp(configured, 30, 360) : slot.HardwareHz;
                slot.TargetFps = target;
                if (target > maxFps)
                    maxFps = target;
            }
        }

        Volatile.Write(ref _masterTargetFps, Math.Clamp(maxFps, 30, 360));
    }

    private void RebuildOverlays()
    {
        for (int i = 0; i < _windows.Count; i++)
        {
            _windows[i].Dispose();
        }
        _windows.Clear();
        _monitorSlots.Clear();
        _overlayHwnds.Clear();

        Screen[] screens = Screen.AllScreens;
        _monitors = new Rectangle[screens.Length];

        for (int i = 0; i < screens.Length; i++)
        {
            Screen screen = screens[i];
            Rectangle bounds = screen.Bounds;
            _monitors[i] = bounds;

            bool isPrimary = i == 0;
            var overlay = new OverlayWindow(bounds, registerHotkeys: isPrimary);
            if (isPrimary)
            {
                overlay.TogglePlayModeRequested += TogglePlayMode;
                overlay.ExitPlayModeRequested += () => SetPlayMode(false);
                overlay.SetExitPlayHotkey(_playMode);
            }

            overlay.PointerDown += (x, y) => _simulation.BeginPointerAction(x, y);
            overlay.PointerMove += (x, y) => _simulation.MovePointerAction(x, y, _settings);
            overlay.PointerUp += (x, y) => _simulation.EndPointerAction(x, y);
            overlay.SecondaryPointerDown += (x, y) => _simulation.BreakSnowmanOrBallAt(x, y);
            overlay.ShouldShowHandCursor = (x, y) => _simulation.HasSnowOrBallNear(x, y);

            int hardwareHz = Win32.GetMonitorRefreshRate(screen.DeviceName);
            _windows.Add(overlay);
            _monitorSlots.Add(new MonitorOverlaySlot
            {
                Window = overlay,
                DeviceName = screen.DeviceName,
                HardwareHz = hardwareHz,
                TargetFps = hardwareHz
            });
            _overlayHwnds.Add(overlay.Handle);
        }

        _excludedHwndsSnapshot = new HashSet<IntPtr>(_overlayHwnds);
        RefreshMonitorTargetRates();
        _simulation.SetMonitors(_monitors);
    }

    private void FramePacerLoop()
    {
        int currentFps = Volatile.Read(ref _masterTargetFps);
        double ticksPerFrame = Stopwatch.Frequency / (double)currentFps;
        long nextTick = Stopwatch.GetTimestamp() + (long)ticksPerFrame;

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                _pauseGate.Wait(_cts.Token);

                int targetFps = Volatile.Read(ref _masterTargetFps);
                if (targetFps != currentFps)
                {
                    currentFps = targetFps;
                    ticksPerFrame = Stopwatch.Frequency / (double)currentFps;
                    nextTick = Stopwatch.GetTimestamp() + (long)ticksPerFrame;
                }

                long now = Stopwatch.GetTimestamp();
                double remainingMs = (nextTick - now) * 1000.0 / Stopwatch.Frequency;

                if (remainingMs > 1.8)
                {
                    int sleepMs = (int)(remainingMs - 1.2);
                    if (sleepMs > 0)
                        Thread.Sleep(sleepMs);
                }

                while (!_cts.IsCancellationRequested && Stopwatch.GetTimestamp() < nextTick)
                {
                    Thread.SpinWait(16);
                }

                if (_cts.IsCancellationRequested)
                    break;

                now = Stopwatch.GetTimestamp();
                if (now - nextTick > ticksPerFrame * 3.0)
                {
                    nextTick = now + (long)ticksPerFrame;
                }
                else
                {
                    nextTick += (long)ticksPerFrame;
                }

                if (Interlocked.CompareExchange(ref _tickPending, 1, 0) == 0)
                {
                    try
                    {
                        _dispatcher.BeginInvoke(DispatcherPriority.Send, _tickAction);
                    }
                    catch
                    {
                        Volatile.Write(ref _tickPending, 0);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void OnTick()
    {
        try
        {
            if (_disposed || _settings.IsPaused)
                return;

            int masterFps = Volatile.Read(ref _masterTargetFps);
            float defaultDt = 1f / masterFps;

            float rawDt = (float)_stopwatch.Elapsed.TotalSeconds;
            _stopwatch.Restart();
            if (rawDt <= 0f)
                rawDt = defaultDt;
            rawDt = Math.Clamp(rawDt, 0.002f, 0.045f);

            // Smooth tiny OS scheduler jitter so horizontal motion (e.g. train) stays silky steady.
            _smoothedDt = _smoothedDt <= 0f ? rawDt : (_smoothedDt * 0.72f + rawDt * 0.28f);
            float dt = _smoothedDt;

            SurfaceCaptureResult? readyCapture = Interlocked.Exchange(ref _pendingCapture, null);
            if (readyCapture is not null)
            {
                _simulation.SyncSurfaces(readyCapture);
            }

            _surfaceSyncAccum += dt;
            if (_surfaceSyncAccum >= 0.040f)
            {
                _surfaceSyncAccum = 0f;
                ScheduleSurfaceCapture();
            }

            _topMostAccum += dt;
            if (_topMostAccum >= 2.5f)
            {
                _topMostAccum = 0f;
                for (int i = 0; i < _windows.Count; i++)
                {
                    _windows[i].EnsureTopMost();
                }
            }

            bool hasCursor = Win32.GetCursorPos(out Win32.POINT cursorPt);
            UpdateWindowClickThrough(hasCursor, cursorPt.X, cursorPt.Y);

            _simulation.Step(dt, _settings, cursorPt.X, cursorPt.Y, hasCursor);
            RenderSnapshot snapshot = _simulation.CreateSnapshot(_playMode);
            SoundFrameEvents soundEvents = _simulation.ConsumeSoundEvents();

            if (!_settings.SoundEnabled || _settings.SoundVolume <= 0.01)
            {
                _audio.StopAll();
            }
            else
            {
                float baseVol = (float)Math.Clamp(_settings.SoundVolume, 0.0, 1.0);
                _audio.SetTrainMovement(snapshot.Train is not null, baseVol * 0.90f);
                if (soundEvents.PlayTrainWhistle)
                {
                    _audio.PlayTrainWhistle(baseVol);
                }
                int shatters = Math.Min(soundEvents.SnowballShatterCount, 2);
                for (int s = 0; s < shatters; s++)
                {
                    _audio.PlaySnowballShatter(baseVol);
                }
            }

            for (int i = 0; i < _monitorSlots.Count; i++)
            {
                MonitorOverlaySlot slot = _monitorSlots[i];
                if (slot.TargetFps >= masterFps)
                {
                    slot.PresentAccum = 0f;
                    slot.Window.RenderAndPresent(_renderer, snapshot);
                }
                else
                {
                    slot.PresentAccum += dt;
                    float interval = 1f / slot.TargetFps;
                    if (slot.PresentAccum + 0.0005f >= interval)
                    {
                        slot.PresentAccum = Math.Min(slot.PresentAccum - interval, interval);
                        slot.Window.RenderAndPresent(_renderer, snapshot);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _tickPending, 0);
        }
    }

    private void ScheduleSurfaceCapture()
    {
        if (Interlocked.CompareExchange(ref _captureInFlight, 1, 0) != 0)
            return;

        HashSet<IntPtr> excluded = _excludedHwndsSnapshot;
        Rectangle[] monitors = _monitors;
        bool includeWindows = _settings.AccumulateOnWindows;
        bool includeTaskbar = _settings.AccumulateOnTaskbar;

        Task.Run(() =>
        {
            try
            {
                if (_disposed)
                    return;

                SurfaceCaptureResult capture = _tracker.CaptureSurfaces(
                    excluded,
                    monitors,
                    includeWindows,
                    includeTaskbar);
                Interlocked.Exchange(ref _pendingCapture, capture);
            }
            catch
            {
                // Ignore transient Win32/DWM errors during window transitions.
            }
            finally
            {
                Volatile.Write(ref _captureInFlight, 0);
            }
        });
    }

    private void UpdateWindowClickThrough(bool hasCursor, float cursorX, float cursorY)
    {
        bool allowClicks =
            _playMode ||
            _simulation.IsHoldingPointer ||
            (hasCursor && IsModifierPressed(_settings.SnowballModifier) && _simulation.HasSnowOrBallNear(cursorX, cursorY));

        bool clickThrough = !allowClicks;
        for (int i = 0; i < _windows.Count; i++)
        {
            _windows[i].SetClickThrough(clickThrough);
        }
    }

    private static bool IsModifierPressed(string modifier)
    {
        int vk = modifier switch
        {
            "Shift" => Win32.VK_SHIFT,
            "Ctrl" => Win32.VK_CONTROL,
            _ => Win32.VK_MENU
        };
        return (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _cts.Cancel();
        _pauseGate.Set();
        _pacerThread?.Join(300);

        if (_timerPeriodActive)
        {
            Win32.timeEndPeriod(1);
            _timerPeriodActive = false;
        }

        _cts.Dispose();
        _pauseGate.Dispose();
        _settings.Changed -= OnSettingsChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        for (int i = 0; i < _windows.Count; i++)
        {
            _windows[i].Dispose();
        }
        _windows.Clear();
        _overlayHwnds.Clear();

        _audio.Dispose();
        _renderer.Dispose();
    }
}
