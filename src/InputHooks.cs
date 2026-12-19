using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace SpotifyVolumeKnob
{
    /// <summary>
    /// Self-healing global keyboard + mouse hooks on a dedicated thread.
    /// - Never calls SendInput synchronously inside hook callbacks (prevents LowLevelHooksTimeout).
    /// - Automatically reinstalls hooks after Sleep/Resume, Lock/Unlock, or if Windows silently drops them.
    /// - Protects against stuck mouse/key states when switching into elevated windows.
    /// </summary>
    public sealed class InputEngine : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_MBUTTONUP = 0x0208;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WM_XBUTTONDOWN = 0x020B;
        private const int WM_XBUTTONUP = 0x020C;
        private const uint WM_QUIT = 0x0012;
        private const uint WM_REINSTALL_HOOKS = 0x8001; // WM_APP + 1

        // Mouse hold-button states
        private const int MS_UP = 0;
        private const int MS_PENDING = 1;      // pressed, swallowed, waiting to see if it's a combo
        private const int MS_PASSTHROUGH = 2;  // moved while held -> replayed to the app
        private const int MS_GESTURE = 3;      // used for a combo -> swallow its release

        private static readonly KeyBinding WheelUpImplicit = new KeyBinding(ActionKind.VolumeUp, HoldKind.Main, InputKind.WheelUp, 0);
        private static readonly KeyBinding WheelDownImplicit = new KeyBinding(ActionKind.VolumeDown, HoldKind.Main, InputKind.WheelDown, 0);

        private readonly ISynchronizeInvoke _ui;
        private readonly Native.LowLevelHookProc _kbProc;
        private readonly Native.LowLevelHookProc _msProc;
        private readonly Thread _thread;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private readonly System.Windows.Forms.Timer _watchdog;

        // Strict single-threaded FIFO replay queue so synthetic mouse DOWN/UP can NEVER reorder!
        private readonly object _replayLock = new object();
        private readonly Queue<Action> _replayQueue = new Queue<Action>();
        private readonly AutoResetEvent _replaySignal = new AutoResetEvent(false);
        private readonly Thread _replayThread;
        private volatile bool _replayStop;

        private uint _threadId;
        private IntPtr _kbHook = IntPtr.Zero;
        private IntPtr _msHook = IntPtr.Zero;

        // Configuration (written by UI thread, read by hook thread)
        private volatile KeyBinding[] _bindings = new KeyBinding[0];
        private volatile int _mainHold = (int)HoldKind.Ctrl;
        private volatile bool _wheelEnabled;
        private volatile bool _recording;
        private volatile int _recordGeneration;

        // Watchdog telemetry (updated on hook thread, read on UI thread)
        private volatile int _lastHookTick;
        private volatile int _lastReinstallTick;

        // Hook-thread-only state
        private readonly Dictionary<int, uint> _suppressedKeys = new Dictionary<int, uint>();
        private readonly int[] _mstate = new int[5];
        private readonly uint[] _mstateTick = new uint[5];
        private readonly bool[] _suppressUp = new bool[5];
        private readonly Native.POINT[] _pendingPos = new Native.POINT[5];
        private readonly bool[] _recHold = new bool[5];
        private int _seenRecordGeneration;

        public event Action<ActionKind> ActionTriggered;
        public event Action<KeyBinding> RecordingFinished;

        public InputEngine(ISynchronizeInvoke ui)
        {
            _ui = ui;
            _kbProc = KeyboardProc;
            _msProc = MouseProc;
            _lastHookTick = unchecked((int)Native.GetTickCount());
            _lastReinstallTick = _lastHookTick;

            _replayThread = new Thread(ReplayWorkerMain);
            _replayThread.IsBackground = true;
            _replayThread.Name = "SpotifyVolumeKnob input replay";
            _replayThread.Start();

            _thread = new Thread(HookThreadMain);
            _thread.IsBackground = true;
            _thread.Name = "SpotifyVolumeKnob input hooks";
            _thread.Start();
            _ready.WaitOne(3000);

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            _watchdog = new System.Windows.Forms.Timer();
            _watchdog.Interval = 5000;
            _watchdog.Tick += OnWatchdogTick;
            _watchdog.Start();
        }

        public void Configure(IList<KeyBinding> bindings, HoldKind mainHold, bool wheelEnabled)
        {
            KeyBinding[] copy = new KeyBinding[bindings.Count];
            for (int i = 0; i < bindings.Count; i++)
            {
                copy[i] = bindings[i].Clone();
            }
            _mainHold = (int)mainHold;
            _wheelEnabled = wheelEnabled;
            _bindings = copy;
        }

        public bool IsRecording { get { return _recording; } }

        public void StartRecording()
        {
            _recordGeneration++;
            _recording = true;
        }

        public void CancelRecording()
        {
            _recording = false;
        }

        public void ReinstallHooks()
        {
            if (_threadId != 0)
            {
                Native.PostThreadMessage(_threadId, WM_REINSTALL_HOOKS, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                ReinstallHooks();
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock ||
                e.Reason == SessionSwitchReason.ConsoleConnect ||
                e.Reason == SessionSwitchReason.RemoteConnect)
            {
                ReinstallHooks();
            }
        }

        private void OnWatchdogTick(object sender, EventArgs e)
        {
            uint now = Native.GetTickCount();
            uint lastReinstall = unchecked((uint)_lastReinstallTick);
            if (unchecked(now - lastReinstall) < 8000u) return;

            uint lastOsInput;
            if (!Native.TryGetLastInputTick(out lastOsInput)) return;

            uint lastHook = unchecked((uint)_lastHookTick);

            // If Windows saw fresh user input in the last 10s, AND that input is >2.5s newer
            // than the last event our hooks received, Windows silently dropped our hooks!
            uint osAge = unchecked(now - lastOsInput);
            uint hookBehindOs = unchecked(lastOsInput - lastHook);
            if (osAge < 10000u && hookBehindOs > 2500u && hookBehindOs < 0x80000000u)
            {
                ReinstallHooks();
            }
        }

        private void HookThreadMain()
        {
            _threadId = Native.GetCurrentThreadId();
            InstallHooksOnThread();
            _ready.Set();

            Native.MSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_REINSTALL_HOOKS)
                {
                    InstallHooksOnThread();
                    continue;
                }
                Native.TranslateMessage(ref msg);
                Native.DispatchMessage(ref msg);
            }

            UninstallHooksOnThread();
        }

        private void InstallHooksOnThread()
        {
            UninstallHooksOnThread();
            ResetHookState();

            IntPtr hMod = Native.GetModuleHandle(null);
            _kbHook = Native.SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hMod, 0);
            if (_kbHook == IntPtr.Zero)
            {
                _kbHook = Native.SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, IntPtr.Zero, 0);
            }

            _msHook = Native.SetWindowsHookEx(WH_MOUSE_LL, _msProc, hMod, 0);
            if (_msHook == IntPtr.Zero)
            {
                _msHook = Native.SetWindowsHookEx(WH_MOUSE_LL, _msProc, IntPtr.Zero, 0);
            }

            int now = unchecked((int)Native.GetTickCount());
            _lastHookTick = now;
            _lastReinstallTick = now;
        }

        private void UninstallHooksOnThread()
        {
            if (_kbHook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_kbHook);
                _kbHook = IntPtr.Zero;
            }
            if (_msHook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_msHook);
                _msHook = IntPtr.Zero;
            }
        }

        private void ResetHookState()
        {
            _suppressedKeys.Clear();
            for (int i = 0; i < _mstate.Length; i++)
            {
                if (_mstate[i] == MS_PASSTHROUGH)
                {
                    QueueSendMouseButton(i, false);
                }
                _mstate[i] = MS_UP;
                _mstateTick[i] = 0;
                _suppressUp[i] = false;
                _recHold[i] = false;
            }
        }

        #region Helpers

        private static bool IsDown(int vk)
        {
            return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static void ReadModifiers(out bool ctrl, out bool alt, out bool shift, out bool win)
        {
            ctrl = IsDown(0x11);
            alt = IsDown(0x12);
            shift = IsDown(0x10);
            win = IsDown(0x5B) || IsDown(0x5C);
        }

        private static bool IsModifierVk(int vk)
        {
            return vk == 0x10 || vk == 0x11 || vk == 0x12 ||
                   (vk >= 0xA0 && vk <= 0xA5) ||
                   vk == 0x5B || vk == 0x5C;
        }

        private static int ButtonIndexForHold(HoldKind h)
        {
            switch (h)
            {
                case HoldKind.MouseRight: return 1;
                case HoldKind.MouseMiddle: return 2;
                case HoldKind.MouseX1: return 3;
                case HoldKind.MouseX2: return 4;
                default: return -1;
            }
        }

        private static InputKind InputForButton(int b)
        {
            switch (b)
            {
                case 0: return InputKind.MouseLeft;
                case 1: return InputKind.MouseRight;
                case 2: return InputKind.MouseMiddle;
                case 3: return InputKind.MouseX1;
                default: return InputKind.MouseX2;
            }
        }

        private static int Priority(HoldKind resolved)
        {
            if (Bindings.IsMouseHold(resolved)) return 3;
            if (resolved == HoldKind.None) return 1;
            return 2;
        }

        private bool IsMouseHoldActive(int idx)
        {
            if (_mstate[idx] == MS_UP) return false;
            // Guard against lost button-up (e.g., focus switched into an elevated/admin app)
            uint age = unchecked(Native.GetTickCount() - _mstateTick[idx]);
            if (age > 15000u)
            {
                if (_mstate[idx] == MS_PASSTHROUGH) QueueSendMouseButton(idx, false);
                _mstate[idx] = MS_UP;
                return false;
            }
            return true;
        }

        private bool HoldSatisfied(HoldKind hold, bool c, bool a, bool s, bool w)
        {
            HoldKind h = hold == HoldKind.Main ? (HoldKind)_mainHold : hold;
            switch (h)
            {
                case HoldKind.None: return !c && !a && !s && !w;
                case HoldKind.Ctrl: return c && !a && !s && !w;
                case HoldKind.Alt: return a && !c && !s && !w;
                case HoldKind.Shift: return s && !c && !a && !w;
                case HoldKind.Win: return w && !c && !a && !s;
                case HoldKind.CtrlShift: return c && s && !a && !w;
                case HoldKind.CtrlAlt: return c && a && !s && !w;
                case HoldKind.MouseRight: return IsMouseHoldActive(1);
                case HoldKind.MouseMiddle: return IsMouseHoldActive(2);
                case HoldKind.MouseX1: return IsMouseHoldActive(3);
                case HoldKind.MouseX2: return IsMouseHoldActive(4);
                default: return false;
            }
        }

        private KeyBinding Match(InputKind input, int vk)
        {
            bool c, a, s, w;
            ReadModifiers(out c, out a, out s, out w);

            KeyBinding[] list = _bindings;
            KeyBinding best = null;
            int bestPriority = 0;
            HoldKind main = (HoldKind)_mainHold;

            for (int i = 0; i < list.Length; i++)
            {
                KeyBinding b = list[i];
                if (b.Input != input) continue;
                if (input == InputKind.Key && b.Vk != vk) continue;
                if (!HoldSatisfied(b.Hold, c, a, s, w)) continue;

                int p = Priority(Bindings.Resolve(b.Hold, main));
                if (p > bestPriority)
                {
                    best = b;
                    bestPriority = p;
                }
            }

            if (_wheelEnabled && (input == InputKind.WheelUp || input == InputKind.WheelDown))
            {
                if (HoldSatisfied(HoldKind.Main, c, a, s, w))
                {
                    int p = Priority(main);
                    if (p > bestPriority)
                    {
                        best = input == InputKind.WheelUp ? WheelUpImplicit : WheelDownImplicit;
                    }
                }
            }

            return best;
        }

        private bool IsUsedAsHold(int button)
        {
            KeyBinding[] list = _bindings;
            HoldKind main = (HoldKind)_mainHold;
            for (int i = 0; i < list.Length; i++)
            {
                if (ButtonIndexForHold(Bindings.Resolve(list[i].Hold, main)) == button) return true;
            }
            if (_wheelEnabled && ButtonIndexForHold(main) == button) return true;
            return false;
        }

        private void MarkGesture(HoldKind hold)
        {
            int idx = ButtonIndexForHold(Bindings.Resolve(hold, (HoldKind)_mainHold));
            if (idx > 0 && _mstate[idx] == MS_PENDING)
            {
                _mstate[idx] = MS_GESTURE;
                _mstateTick[idx] = Native.GetTickCount();
            }
        }

        private void ReplayWorkerMain()
        {
            while (!_replayStop)
            {
                _replaySignal.WaitOne(200);
                while (true)
                {
                    Action work = null;
                    lock (_replayLock)
                    {
                        if (_replayQueue.Count > 0)
                            work = _replayQueue.Dequeue();
                    }
                    if (work == null) break;
                    try { work(); } catch { }
                }
            }
        }

        private void EnqueueReplay(Action work)
        {
            if (_replayStop) return;
            lock (_replayLock)
            {
                _replayQueue.Enqueue(work);
            }
            try { _replaySignal.Set(); } catch { }
        }

        // Strict FIFO async SendInput: hook callbacks return in <0.05ms AND DOWN/UP never reorder!
        private void QueueSendMouseButton(int button, bool down)
        {
            EnqueueReplay(delegate { Native.SendMouseButton(button, down); });
        }

        private void QueueSendMouseClick(int button)
        {
            EnqueueReplay(delegate { Native.SendMouseClick(button); });
        }

        private void MaskAltWinAsync()
        {
            if (IsDown(0x12) || IsDown(0x5B) || IsDown(0x5C))
            {
                EnqueueReplay(delegate { Native.SendKeyTap(0xE8); });
            }
        }

        private void Fire(ActionKind action)
        {
            try
            {
                if (_ui != null)
                {
                    _ui.BeginInvoke(new Action<ActionKind>(RaiseAction), new object[] { action });
                }
            }
            catch { }
        }

        private void RaiseAction(ActionKind action)
        {
            Action<ActionKind> handler = ActionTriggered;
            if (handler != null) handler(action);
        }

        private void RaiseRecording(KeyBinding binding)
        {
            Action<KeyBinding> handler = RecordingFinished;
            if (handler != null) handler(binding);
        }

        #endregion

        #region Keyboard

        private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                _lastHookTick = unchecked((int)Native.GetTickCount());
                Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                if (k.dwExtraInfo != Native.Marker)
                {
                    int msg = wParam.ToInt32();
                    bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                    bool up = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                    int vk = (int)k.vkCode;

                    bool suppress = _recording ? RecordKey(vk, down, up) : HandleKey(vk, down, up);
                    if (suppress) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        private bool HandleKey(int vk, bool down, bool up)
        {
            if (IsModifierVk(vk)) return false;

            if (down)
            {
                uint now = Native.GetTickCount();
                uint suppressedAt;
                bool alreadySuppressed = _suppressedKeys.TryGetValue(vk, out suppressedAt);
                // Guard against missed WM_KEYUP leaving a key stuck in _suppressedKeys
                if (alreadySuppressed && unchecked(now - suppressedAt) > 1200u)
                {
                    _suppressedKeys.Remove(vk);
                    alreadySuppressed = false;
                }

                KeyBinding b = Match(InputKind.Key, vk);

                if (alreadySuppressed)
                {
                    if (b != null)
                    {
                        _suppressedKeys[vk] = now;
                        if (b.Action == ActionKind.VolumeUp || b.Action == ActionKind.VolumeDown)
                        {
                            Fire(b.Action);
                        }
                        return true;
                    }
                    _suppressedKeys.Remove(vk);
                    return false;
                }

                if (b != null)
                {
                    _suppressedKeys[vk] = now;
                    MarkGesture(b.Hold);
                    Fire(b.Action);
                    MaskAltWinAsync();
                    return true;
                }
                return false;
            }

            if (up && _suppressedKeys.Remove(vk))
            {
                return true;
            }
            return false;
        }

        #endregion

        #region Mouse

        private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                _lastHookTick = unchecked((int)Native.GetTickCount());
                int msg = wParam.ToInt32();
                if (msg == WM_MOUSEMOVE && !AnyPending())
                {
                    return Native.CallNextHookEx(_msHook, nCode, wParam, lParam);
                }

                Native.MSLLHOOKSTRUCT m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                if (m.dwExtraInfo != Native.Marker)
                {
                    bool suppress = false;
                    switch (msg)
                    {
                        case WM_MOUSEMOVE: HandleMove(m.pt); break;
                        case WM_LBUTTONDOWN: suppress = HandleButton(0, true, m.pt); break;
                        case WM_LBUTTONUP: suppress = HandleButton(0, false, m.pt); break;
                        case WM_RBUTTONDOWN: suppress = HandleButton(1, true, m.pt); break;
                        case WM_RBUTTONUP: suppress = HandleButton(1, false, m.pt); break;
                        case WM_MBUTTONDOWN: suppress = HandleButton(2, true, m.pt); break;
                        case WM_MBUTTONUP: suppress = HandleButton(2, false, m.pt); break;
                        case WM_XBUTTONDOWN:
                        case WM_XBUTTONUP:
                            {
                                int which = (int)((m.mouseData >> 16) & 0xFFFF);
                                int b = which == 1 ? 3 : 4;
                                suppress = HandleButton(b, msg == WM_XBUTTONDOWN, m.pt);
                                break;
                            }
                        case WM_MOUSEWHEEL:
                            {
                                short delta = (short)((m.mouseData >> 16) & 0xFFFF);
                                if (delta != 0) suppress = HandleWheel(delta > 0);
                                break;
                            }
                    }
                    if (suppress) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(_msHook, nCode, wParam, lParam);
        }

        private bool AnyPending()
        {
            return _mstate[1] == MS_PENDING || _mstate[2] == MS_PENDING || _mstate[3] == MS_PENDING || _mstate[4] == MS_PENDING;
        }

        private void HandleMove(Native.POINT pt)
        {
            for (int b = 1; b <= 4; b++)
            {
                if (_mstate[b] != MS_PENDING) continue;
                int dx = pt.X - _pendingPos[b].X;
                int dy = pt.Y - _pendingPos[b].Y;
                if (dx * dx + dy * dy > 196)
                {
                    _mstate[b] = MS_PASSTHROUGH;
                    _mstateTick[b] = Native.GetTickCount();
                    QueueSendMouseButton(b, true);
                }
            }
        }

        private bool HandleButton(int b, bool down, Native.POINT pt)
        {
            if (_recording) return RecordButton(b, down);

            if (down)
            {
                // If an earlier drag lost its UP (e.g., focus entered an admin window), release cleanly first
                if (_mstate[b] == MS_PASSTHROUGH)
                {
                    _mstate[b] = MS_UP;
                    QueueSendMouseButton(b, false);
                }

                KeyBinding bd = Match(InputForButton(b), 0);
                if (bd != null)
                {
                    _suppressUp[b] = true;
                    MarkGesture(bd.Hold);
                    Fire(bd.Action);
                    MaskAltWinAsync();
                    return true;
                }

                if (b != 0 && IsUsedAsHold(b))
                {
                    _mstate[b] = MS_PENDING;
                    _mstateTick[b] = Native.GetTickCount();
                    _pendingPos[b] = pt;
                    return true;
                }
                return false;
            }

            if (_suppressUp[b])
            {
                _suppressUp[b] = false;
                return true;
            }

            int st = _mstate[b];
            _mstate[b] = MS_UP;
            _mstateTick[b] = 0;
            if (st == MS_PENDING)
            {
                // Atomic DOWN+UP click in strict FIFO order
                QueueSendMouseClick(b);
                return true;
            }
            if (st == MS_PASSTHROUGH)
            {
                // CRITICAL: Route UP through the EXACT SAME FIFO queue as the queued DOWN
                // so UP can NEVER overtake DOWN and leave the mouse button stuck down!
                QueueSendMouseButton(b, false);
                return true;
            }
            if (st == MS_GESTURE) return true;
            return false;
        }

        private bool HandleWheel(bool up)
        {
            if (_recording) return RecordWheel(up);

            KeyBinding bd = Match(up ? InputKind.WheelUp : InputKind.WheelDown, 0);
            if (bd != null)
            {
                MarkGesture(bd.Hold);
                Fire(bd.Action);
                return true;
            }
            return false;
        }

        #endregion

        #region Recording

        private void SyncRecordGeneration()
        {
            if (_seenRecordGeneration != _recordGeneration)
            {
                _seenRecordGeneration = _recordGeneration;
                for (int i = 0; i < _recHold.Length; i++) _recHold[i] = false;
            }
        }

        private HoldKind CurrentRecordHold()
        {
            if (_recHold[2]) return HoldKind.MouseMiddle;
            if (_recHold[3]) return HoldKind.MouseX1;
            if (_recHold[4]) return HoldKind.MouseX2;
            if (_recHold[1]) return HoldKind.MouseRight;

            bool c, a, s, w;
            ReadModifiers(out c, out a, out s, out w);
            if (c && s) return HoldKind.CtrlShift;
            if (c && a) return HoldKind.CtrlAlt;
            if (c) return HoldKind.Ctrl;
            if (a) return HoldKind.Alt;
            if (s) return HoldKind.Shift;
            if (w) return HoldKind.Win;
            return HoldKind.None;
        }

        private void FinishRecording(KeyBinding result)
        {
            _recording = false;
            for (int b = 1; b <= 4; b++)
            {
                if (_recHold[b])
                {
                    _recHold[b] = false;
                    _suppressUp[b] = true;
                }
            }

            try
            {
                if (_ui != null)
                {
                    _ui.BeginInvoke(new Action<KeyBinding>(RaiseRecording), new object[] { result });
                }
            }
            catch { }
        }

        private bool RecordKey(int vk, bool down, bool up)
        {
            SyncRecordGeneration();
            if (IsModifierVk(vk)) return false;

            if (down)
            {
                if (_suppressedKeys.ContainsKey(vk)) return true;

                HoldKind h = CurrentRecordHold();
                _suppressedKeys[vk] = Native.GetTickCount();
                if (vk == 0x1B && h == HoldKind.None)
                {
                    FinishRecording(null);
                    return true;
                }

                FinishRecording(new KeyBinding(ActionKind.VolumeUp, h, InputKind.Key, vk));
                MaskAltWinAsync();
                return true;
            }

            if (up && _suppressedKeys.Remove(vk)) return true;
            return false;
        }

        private bool RecordButton(int b, bool down)
        {
            SyncRecordGeneration();

            if (down)
            {
                HoldKind h = CurrentRecordHold();
                if (b == 0)
                {
                    if (h == HoldKind.None) return false;
                    _suppressUp[0] = true;
                    FinishRecording(new KeyBinding(ActionKind.VolumeUp, h, InputKind.MouseLeft, 0));
                    MaskAltWinAsync();
                    return true;
                }

                if (h != HoldKind.None)
                {
                    _suppressUp[b] = true;
                    FinishRecording(new KeyBinding(ActionKind.VolumeUp, h, InputForButton(b), 0));
                    MaskAltWinAsync();
                    return true;
                }

                _recHold[b] = true;
                return true;
            }

            if (_suppressUp[b])
            {
                _suppressUp[b] = false;
                return true;
            }

            if (_recHold[b])
            {
                _recHold[b] = false;
                if (b != 1)
                {
                    FinishRecording(new KeyBinding(ActionKind.VolumeUp, HoldKind.None, InputForButton(b), 0));
                }
                return true;
            }
            return false;
        }

        private bool RecordWheel(bool up)
        {
            SyncRecordGeneration();
            HoldKind h = CurrentRecordHold();
            if (h == HoldKind.None) return false;
            FinishRecording(new KeyBinding(ActionKind.VolumeUp, h, up ? InputKind.WheelUp : InputKind.WheelDown, 0));
            return true;
        }

        #endregion

        public void Dispose()
        {
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try
            {
                _watchdog.Stop();
                _watchdog.Dispose();
            }
            catch { }

            try
            {
                if (_threadId != 0)
                {
                    Native.PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                    _thread.Join(500);
                }
            }
            catch { }

            _replayStop = true;
            try { _replaySignal.Set(); } catch { }
            try { _replayThread.Join(300); } catch { }
            _replaySignal.Close();
            _ready.Close();
        }
    }
}
