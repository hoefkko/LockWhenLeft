using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
// using Gma.System.MouseKeyHook;
using Timer = System.Windows.Forms.Timer;

namespace LockWhenLeft;

// ... (AppIconState enum remains the same) ...
public enum AppIconState
{
    Standby_InputActive,
    Active_PersonPresent,
    Active_PersonAbsent,
    PausedByUser,
    TrustedLocation
}

public class LockStateService : ILockStateService
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;

    // Hook type constant
    public const int WH_MOUSE_LL = 14;

    // Mouse message constants
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_XBUTTONDOWN = 0x020B; // X Button 1 or 2 pressed
    public const int WM_XBUTTONUP = 0x020C; // X Button 1 or 2 released
    public const int WM_MOUSEHWHEEL = 0x020E; // Horizontal scroll
    private IntPtr _keyboardHookId = IntPtr.Zero;
    private LowLevelHookProc _keyboardHookProc;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private LowLevelHookProc _mouseHookProc;

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    #region Constants & Fields

    private const int BackgroundDelay = 2;

    // Configurable delays (defaults)
    private int _noInputActiveDelay = 5; // RENAMED
    private int _noPersonDetectedDelay = 5; // RENAMED
    private int _popupTimeout = 5;

    private readonly IPersonDetector _detector;

    private readonly Thread _detectorThread;
    // private IKeyboardMouseEvents _globalHook;

    private readonly Timer _enableDetectorTimer;
    private readonly Timer _inactivityTimer;

    // State
    private DateTime _lastMotion;
    private bool _motionDetected;
    private bool _popupVisible;
    private DateTime _popupStartTime;

    private bool _isManuallyPaused;
    private bool _isOnBattery;
    private bool _isTrustedLocation;
    private bool _isSessionLocked;
    private double _totalSeconds;
    private bool _motionDetectedProperty;

    #endregion

    #region Events

    public event Action<AppIconState> IconStateChanged;
    public event Action<int> ShowLockPopup;
    public event Action<int> UpdatePopupTimer;
    public event Action CancelLockPopup;
    public event Action LockWorkstation;
    public event Action WakeScreen;

    public event Action NoPersonDetectedWhileActivity;

    #endregion

    #region Initialization & Teardown

    public LockStateService(IPersonDetector detector)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        LastMotion = DateTime.Now;

        _detector.UnusableImage += UnusableImage;
        _detector.PersonDetected += OnMotionDetected;
        _detector.NoPersonDetected += OnNoMotionDetected;
        _detector.NoPersonButChairDetected += OnNoMotionDetectedButChairDetected;
        _detector.OnErrorOccurred += errMsg => Debug.WriteLine($"Detector Error: {errMsg}");

        // Keep the camera off until the UI has applied the pause state (battery, trusted Wi-Fi, ...).
        _detector.Paused = true;
        _detectorThread = new Thread(_detector.Start) {IsBackground = true};
        _detectorThread.Start();

        SetupGlobalInputHook();

        _inactivityTimer = new Timer {Interval = 1000};
        _inactivityTimer.Tick += (s, e) => CheckInactivity();
        _inactivityTimer.Start();

        _enableDetectorTimer = new Timer {Interval = _noInputActiveDelay * 1000}; // Use renamed field
        _enableDetectorTimer.Tick += (s, e) =>
        {
            if (!IsForcedPause && _detector.Paused)
            {
                LastMotion = DateTime.Now;
                _detector.Paused = false;
                Debug.WriteLine($"{DateTime.Now} Input inactivity timer expired. Resuming detection.");
                UpdateIconState();
            }

            _enableDetectorTimer.Stop();
        };
    }

    public DateTime LastMotion
    {
        get => _lastMotion;
        set
        {
            if (value - _lastMotion > TimeSpan.FromSeconds(1) )
                Debug.WriteLine($"LastMotion : {value}");
            _lastMotion = value;
        }
    }

    public double ElapsedSeconds => _totalSeconds;

    /// <summary>
    ///     True when the camera must stay off and the PC must not be locked.
    /// </summary>
    private bool IsForcedPause => _isManuallyPaused || _isOnBattery || _isTrustedLocation;

    public void Stop()
    {
        _detector?.Stop();
        // _globalHook?.Dispose();
        _inactivityTimer?.Stop();
        _enableDetectorTimer?.Stop();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    #endregion

    #region Public State Setters

    public void SetManualPause(bool isPaused)
    {
        _isManuallyPaused = isPaused;
        UpdateDetectorPauseState();
    }

    public void SetBatteryState(bool isOnBattery)
    {
        _isOnBattery = isOnBattery;
        UpdateDetectorPauseState();
    }

    public void SetTrustedLocation(bool isTrusted)
    {
        if (_isTrustedLocation == isTrusted) return;
        _isTrustedLocation = isTrusted;
        Debug.WriteLine($"{DateTime.Now} Trusted location: {isTrusted}");
        LastMotion = DateTime.Now;
        UpdateDetectorPauseState();
    }

    public void SetSessionLockState(bool isLocked)
    {
        _isSessionLocked = isLocked;
        Debug.WriteLine($"Locked {isLocked}");
        if (isLocked && !_isOnBattery && !_isTrustedLocation)
        {
            _detector.Paused = false;
        }
        else
        {
            LastMotion = DateTime.Now;
            UpdateDetectorPauseState();
        }
    }

    public void CancelLockFromUserInput()
    {
        _popupVisible = false;
        LastMotion = DateTime.Now;
        UpdateIconState();
        Debug.WriteLine($"{DateTime.Now} Lock cancelled by user.");
    }

    public void SetNoInputActiveDelay(int seconds) // RENAMED
    {
        _noInputActiveDelay = seconds;
        _enableDetectorTimer.Interval = _noInputActiveDelay * 1000;
    }

    public void SetNoPersonDetectedDelay(int seconds) // RENAMED
    {
        _noPersonDetectedDelay = seconds;
    }

    public void SetPopupTimeout(int seconds)
    {
        _popupTimeout = seconds;
    }

    #endregion

    #region Core Logic: Detector & Input

    private void UnusableImage()
    {
        LastMotion = DateTime.Now;
    }

    private void OnMotionDetected()
    {
        MotionDetected = true;
        _motionDetected = true;
        LastMotion = DateTime.Now;

        if (_popupVisible)
        {
            _popupVisible = false;
            CancelLockPopup?.Invoke();
            Debug.WriteLine($"{DateTime.Now} Lock cancelled due to motion.");
        }

        UpdateIconState();

        Debug.WriteLine($"Person detected at {DateTime.Now} session is {_isSessionLocked}");
        if (_isSessionLocked)
        {
            Debug.WriteLine($"Person detected at {DateTime.Now} try to wake screen");
            WakeScreen?.Invoke();
        }
    }

    public bool MotionDetected
    {
        get => _motionDetectedProperty;
        set
        {
            if (_motionDetectedProperty == value)
                return;
            _motionDetectedProperty = value;
            // if (!_motionDetectedProperty)
            //     _detector.Image.Save($"c:\\temp\\LockWhenLeft\\NoPerson {DateTime.Now.ToString("YYYY-MM-dd hhmmssnnn")}.bmp");
        }
    }

    private void OnNoMotionDetected()
    {
        MotionDetected = false;
        _motionDetected = false;
    }

    private void OnNoMotionDetectedButChairDetected()
    {
        _motionDetected = false;
        ShowLockPopupInternal();
    }

    private void HandleGlobalInput()
    {
        // PROTECTION: Ignore input for 500ms after popup starts.
        // This prevents the "Window Show" event from immediately canceling the popup.
        if (_popupVisible && (DateTime.Now - _popupStartTime).TotalMilliseconds < 500)
        {
            return;
        }

        if (!IsForcedPause)
        {
            _enableDetectorTimer.Stop();
            _enableDetectorTimer.Start();
            if (!_detector.Paused) _detector.Paused = true;
        }

        LastMotion = DateTime.Now;

        if (_popupVisible)
        {
            _popupVisible = false;
            CancelLockPopup?.Invoke();
            Debug.WriteLine($"{DateTime.Now} Lock cancelled due to input.");
        }

        UpdateIconState();
    }

    #endregion

    #region Core Logic: Timers & State

    private void CheckInactivity()
    {
        if (_popupVisible)
        {
            if (_detector.Paused || _isSessionLocked || _motionDetected)
            {
                _popupVisible = false;
                CancelLockPopup?.Invoke();
                Debug.WriteLine($"{DateTime.Now} Lock cancelled due to state change (motion/pause/lock).");
                return;
            }

            var elapsed = (DateTime.Now - _popupStartTime).TotalSeconds;
            if (elapsed >= _popupTimeout)
            {
                _popupVisible = false;
                CancelLockPopup?.Invoke();

                if (!_isSessionLocked && !_detector.Paused && !_motionDetected) LockWorkstation?.Invoke();
            }
            else
            {
                UpdatePopupTimer?.Invoke(Math.Max(0, _popupTimeout - (int) elapsed));
            }
        }
        else if (!_detector.Paused && !_isSessionLocked)
        {
            var secondsSinceLastMotion = (DateTime.Now - LastMotion).TotalSeconds;
            Debug.WriteLine($"secondsSinceLastMotion : {secondsSinceLastMotion}");
            if (secondsSinceLastMotion >= _noPersonDetectedDelay) // Use renamed field
            {
                ShowLockPopupInternal();
                Debug.WriteLine($"Inactivity detected ({secondsSinceLastMotion}s). Showing lock popup.");
            }
        }

        UpdateIconState();
    }

    private void ShowLockPopupInternal()
    {
        // "Force camera feed" keeps detection running while paused; it must never lead to a lock.
        if (IsForcedPause) return;

        if (!_popupVisible)
        {
            _popupVisible = true;
            _popupStartTime = DateTime.Now;
            ShowLockPopup?.Invoke(_popupTimeout);
        }
    }

    #endregion

    #region Helper Methods

    private void SetupGlobalInputHook()
    {
        _keyboardHookProc = KeyboardHookCallback;
        _mouseHookProc = MouseHookCallback;
        StartHook();

        // _globalHook = Hook.GlobalEvents();
        // _globalHook.MouseMove += OnGlobalInput;
        // _globalHook.MouseClick += OnGlobalInput;
        // _globalHook.KeyDown += OnGlobalInput;
        // _globalHook.MouseWheel += OnGlobalInput;
    }

    private void UpdateDetectorPauseState()
    {
        var isForcedPause = IsForcedPause;

        _detector.Paused = isForcedPause;

        _enableDetectorTimer.Enabled = !isForcedPause && !_isSessionLocked;

        if (isForcedPause && _popupVisible)
        {
            _popupVisible = false;
            CancelLockPopup?.Invoke();
        }

        UpdateIconState();
    }

    private void UpdateIconState()
    {
        var currentIcon = AppIconState.Standby_InputActive;

        if (_isTrustedLocation)
        {
            currentIcon = AppIconState.TrustedLocation;
        }
        else if (_isManuallyPaused || _isOnBattery)
        {
            currentIcon = AppIconState.PausedByUser;
        }
        else if (_detector.Paused)
        {
            currentIcon = AppIconState.Standby_InputActive;
        }
        else
        {
            var secondsSinceLastMotion = (DateTime.Now - LastMotion).TotalSeconds;
            if (secondsSinceLastMotion < BackgroundDelay)
                currentIcon = AppIconState.Active_PersonPresent;
            else
                currentIcon = AppIconState.Active_PersonAbsent;
        }

        IconStateChanged?.Invoke(currentIcon);
    }

    private void StartHook()
    {
        _keyboardHookId = SetKeyboardHook(_keyboardHookProc);
        _mouseHookId = SetMouseHook(_mouseHookProc);
    }

    private void StopHook()
    {
        if (_keyboardHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }

        if (_mouseHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }

    private IntPtr SetKeyboardHook(LowLevelHookProc proc)
    {
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        return SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
    }

    private IntPtr SetMouseHook(LowLevelHookProc proc)
    {
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        return SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // var sw = Stopwatch.StartNew();
        if (nCode >= 0 && wParam == WM_KEYDOWN) HandleGlobalInput();
        // int vkCode = Marshal.ReadInt32(lParam);
        // Debug.WriteLine($"keyboard {vkCode}");
        // sw.Stop();
        // Debug.WriteLine($"Keyboard hook took {sw.ElapsedMilliseconds}");
        return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    // private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    // {
    //     // var sw = Stopwatch.StartNew();
    //     if (nCode >= 0 && (wParam == WM_LBUTTONDOWN || wParam == WM_RBUTTONDOWN ||
    //                        wParam == WM_LBUTTONUP || wParam == WM_MOUSEMOVE ||
    //                        wParam == WM_RBUTTONUP || wParam == WM_MBUTTONDOWN ||
    //                        wParam == WM_MOUSEHWHEEL || wParam == WM_XBUTTONDOWN ||
    //                        wParam == WM_XBUTTONUP || wParam == WM_MOUSEWHEEL))
    //         HandleGlobalInput();
    //     // Debug.WriteLine($"Mouse hook HandleGlobalInput took {sw.ElapsedMilliseconds}");
    //     // int vkCode = Marshal.ReadInt32(lParam);
    //     // Debug.WriteLine($"mouse {vkCode}");
    //     // sw.Stop();
    //     // Debug.WriteLine($"Mouse hook took {sw.ElapsedMilliseconds}");
    //     return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    // }
    private Point _lastMousePos;

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            bool isActivity = false;

            if (wParam == WM_MOUSEMOVE)
            {
                MSLLHOOKSTRUCT mouseStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                Point currentPos = new Point(mouseStruct.pt.x, mouseStruct.pt.y);

                // 1. Only count as activity if the mouse moved more than 2 pixels
                if (Math.Abs(currentPos.X - _lastMousePos.X) > 2 || Math.Abs(currentPos.Y - _lastMousePos.Y) > 2)
                {
                    _lastMousePos = currentPos;
                    isActivity = true;
                }
            }
            else if (wParam == WM_LBUTTONDOWN || wParam == WM_RBUTTONDOWN ||
                     wParam == WM_MBUTTONDOWN || wParam == WM_MOUSEWHEEL ||
                     wParam == WM_MOUSEHWHEEL || wParam == WM_XBUTTONDOWN)
            {
                // 2. Clicks and wheel actions always count as activity
                isActivity = true;
            }

            if (isActivity) HandleGlobalInput();
        }

        return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    private void ReleaseUnmanagedResources()
    {
        StopHook();
    }

    private void Dispose(bool disposing)
    {
        ReleaseUnmanagedResources();
        if (disposing)
        {
            // _globalHook.Dispose();
            Stop();
            _enableDetectorTimer.Dispose();
            _inactivityTimer.Dispose();
        }
    }

    ~LockStateService()
    {
        Dispose(false);
    }

    #endregion
}