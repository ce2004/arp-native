using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Arp
{
    internal sealed class MainWindow : DialogBase
    {
        private const int IdHeading = 3000;
        private const int IdExit = 3001;
        private const int IdSettings = 3002;
        private const int IdRecord = 3003;
        private const int IdPause = 3004;
        private const int IdOverview = 3005;
        private const int IdStats = 3006;

        private const uint WmInvoke = Win32.WM_APP + 1;

        private const int TimerLiveStats = 1;
        private const int TimerSplit = 2;
        private const int TimerMaxLen = 3;
        private const int TimerDisk = 4;
        private const int TimerShutdown = 5;
        private const int TimerAutoStart = 6;
        private const int TimerTray = 7;

        private const int MenuOpen = 1;
        private const int MenuRecord = 2;
        private const int MenuPause = 3;
        private const int MenuExit = 4;

        // Sent by the shell when the taskbar appears, at sign in or after
        // Explorer restarts. Icons have to be added again then.
        private static readonly uint TaskbarCreated = Win32.RegisterWindowMessageW("TaskbarCreated");

        // Held only while the window is hidden, so a second launch can tell.
        private const string TrayMutexName = @"Local\ArpRecorder.InTray";
        private static readonly uint ShowFromTrayMessage = Win32.RegisterWindowMessageW("ArpRecorder.ShowFromTray");
        private Mutex _trayMutex;
        private int _trayAttempts;

        private readonly Config _cfg;
        private List<AudioDevice> _devices = new();
        private readonly ConcurrentQueue<Action> _uiQueue = new();

        private Recorder _rec;
        private DriveMonitor _driveMonitor;
        private AutoResumeWatcher _autoResume;

        private bool _isRecording;
        private bool _isPaused;
        private bool _shuttingDown;
        private bool _pendingClose;
        private bool _inSettings;
        private bool _autoStartPending;
        private bool _resumePending;
        private bool _sessionEnding;
        private UpdateInfo _pendingUpdate;
        private bool _handlingDisconnect;
        private bool _notifyOnStop = true;
        private bool _statsVisible;
        private int _lastDiskWarningLevel;
        private int _shutdownPollCount;
        private int _splitCount = 1;
        private string _statusMsg = "Status: Ready";

        private readonly bool _startInTray;

        public MainWindow(Config cfg, bool startInTray = false)
        {
            _cfg = cfg;
            _startInTray = startInTray;
        }

        protected override byte[] BuildTemplate()
        {
            uint style = Win32.WS_POPUP | Win32.WS_CAPTION | Win32.WS_SYSMENU | Win32.WS_MINIMIZEBOX |
                         Win32.DS_SETFONT | Win32.DS_CENTER;
            var b = new DialogBuilder(_cfg.WindowTitle, 270, 140, style,
                Win32.WS_EX_CONTROLPARENT | Win32.WS_EX_APPWINDOW);

            b.Label("Audio Recorder Dashboard", 5, 5, 260, 10, IdHeading);
            b.Button(IdExit, "E&xit", 5, 20, 62, 18);
            b.Button(IdSettings, "Se&ttings", 71, 20, 62, 18);
            b.Button(IdRecord, "&Start Recording", 137, 20, 62, 18);
            b.Button(IdPause, "&Pause", 203, 20, 62, 18);
            b.TextList(IdOverview, 5, 44, 260, 58);
            b.TextList(IdStats, 5, 108, 260, 24);
            return b.Build();
        }

        // ---- lifecycle ----

        protected override void OnInit()
        {
            Notifier.Attach(Hwnd);
            Notifier.AppName = _cfg.WindowTitle; // notifications follow the window title
            Speech.ShouldSpeak = () => !_cfg.SpeakInFocusOnly || IsForeground();

            // First, because the prompts below can wait a long time for an answer.
            if (_startInTray) EnterTray();

            PopulateDevices();

            Enable(IdPause, false);
            ShowStats(false);

            // Created now but not started: a drive going missing only matters
            // while something is being written to it. Leaving it running while
            // idle woke the machine once a second for nothing.
            _driveMonitor = new DriveMonitor(() => _cfg.SaveFolder,
                drive => Post(() => HandleDriveDisconnect(drive)));

            UpdateDashboard();

            string savedId = _cfg.DeviceId;
            bool deviceMissing = !string.IsNullOrEmpty(savedId) && !_devices.Exists(d => d.Id == savedId);

            // Found before auto-start can begin a new session, but offered after
            // its timer is armed: the prompt is modal, and an unattended restart
            // after a power cut must not sit waiting for someone to answer it.
            var unfinished = FindUnfinishedRecordings();

            // Off the UI thread. This is a network round trip, and running it
            // inside WM_INITDIALOG meant the window could not appear until
            // GitHub answered - a quarter of a second on a good connection and
            // far worse on a bad one.
            if (_cfg.CheckUpdatesStartup)
            {
                var t = new Thread(() =>
                {
                    try
                    {
                        var info = Updater.CheckQuietly();
                        if (info != null) Post(() => OfferUpdate(info));
                    }
                    catch (Exception e)
                    {
                        Log.Warn("Startup update check failed: " + e.Message);
                    }
                })
                { IsBackground = true, Name = "UpdateCheck" };
                t.Start();
            }

            if (_cfg.AutoStart)
            {
                int delay = _cfg.AutoStartDelay;
                if (delay > 0)
                {
                    _statusMsg = "Status: Auto-recording in " + delay + " seconds...";
                    UpdateDashboard();
                    Win32.SetTimer(Hwnd, (UIntPtr)TimerAutoStart, (uint)(delay * 1000), IntPtr.Zero);
                }
                else
                {
                    Win32.SetTimer(Hwnd, (UIntPtr)TimerAutoStart, 100, IntPtr.Zero);
                }
            }

            // Shown once the auto-start timer is running. Right after sign in a
            // USB microphone may only be slow to appear.
            if (deviceMissing)
            {
                Critical(
                    "CRITICAL: Your explicitly configured audio device is missing!\r\n\r\n" +
                    "The device matching ID:\r\n'" + savedId + "'\r\n\r\ncould not be found. " +
                    "It may be disconnected, powered off, or disabled in Windows.\r\n\r\n" +
                    "For safety and privacy, this application WILL NOT automatically fall back to another microphone.\r\n\r\n" +
                    "Action Required:\r\n" +
                    "1. Reconnect your device and restart this application, OR\r\n" +
                    "2. Open Settings and manually select a different input device.",
                    "Device Not Found");
            }

            PromptRepairs(unfinished);
        }

        /// <summary>
        /// Installing an update exits the process, which would cut off a
        /// recording before its file is finalized, and an offer made while
        /// Settings is open would skip saving it. Held until neither applies.
        /// </summary>
        private void OfferUpdate(UpdateInfo info)
        {
            if (_isRecording || _shuttingDown || _inSettings)
            {
                _pendingUpdate = info;
                return;
            }
            _pendingUpdate = null;
            if (Updater.Offer(Hwnd, info, () => _isRecording || _shuttingDown)) return;

            _pendingUpdate = info;
            Info("A recording started while the update was being offered. The update will be offered again " +
                 "when the recording is saved.", "Update Postponed");
        }

        /// <summary>Runs whatever was held back while recording or in Settings.</summary>
        private void RunDeferred()
        {
            if (_isRecording || _shuttingDown || _inSettings || _sessionEnding) return;

            if (_resumePending || _autoStartPending)
            {
                bool resume = _resumePending;
                _resumePending = _autoStartPending = false;
                if (resume) PopulateDevices();
                StartRecording();
                return;
            }

            if (_pendingUpdate != null) OfferUpdate(_pendingUpdate);
        }

        private bool IsForeground()
        {
            IntPtr fg = Win32.GetForegroundWindow();
            return fg == Hwnd || Win32.GetActiveWindow() != IntPtr.Zero && fg == Win32.GetActiveWindow();
        }

        private void PopulateDevices()
        {
            try
            {
                _devices = Wasapi.EnumerateDevices();
            }
            catch (Exception e)
            {
                _devices = new List<AudioDevice>();
                Critical("Could not enumerate audio devices: " + e.Message, "Error");
            }
        }

        /// <summary>Runs an action on the UI thread; safe from any thread.</summary>
        private void Post(Action a)
        {
            _uiQueue.Enqueue(a);
            Win32.PostMessageW(Hwnd, WmInvoke, IntPtr.Zero, IntPtr.Zero);
        }

        protected override bool OnMessage(uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            result = IntPtr.Zero;

            if (msg == TaskbarCreated && InTray) { TryAddTray(); return true; }
            if (msg == ShowFromTrayMessage && InTray) { LeaveTray(); return true; }

            switch (msg)
            {
                case Notifier.TrayMessage:
                    if (InTray) OnTrayMessage((int)((long)lParam & 0xFFFF), wParam);
                    return true;

                case WmInvoke:
                    while (_uiQueue.TryDequeue(out var a))
                    {
                        try { a(); }
                        catch (Exception e) { Log.Error("UI action failed: " + e.Message, e); }
                    }
                    return true;

                case Win32.WM_TIMER:
                    OnTimer((int)wParam);
                    return true;

                case Win32.WM_CLOSE:
                    HandleClose();
                    result = (IntPtr)1;
                    return true;

                case Win32.WM_QUERYENDSESSION:
                    HandleEndSession();
                    // A dialog procedure's return value only says the message
                    // was handled; the answer itself goes in DWLP_MSGRESULT.
                    // Left at zero, it told Windows not to shut down.
                    Win32.SetWindowLongPtr(Hwnd, Win32.DWLP_MSGRESULT, (IntPtr)1);
                    result = (IntPtr)1;
                    return true;

                case Win32.WM_ENDSESSION:
                    // Zero means the shutdown was called off, so carry on.
                    if (wParam == IntPtr.Zero && _sessionEnding)
                    {
                        _sessionEnding = false;
                        Post(RunDeferred);
                    }
                    return true;

                case Win32.WM_ACTIVATE:
                    // Coming back to the window, Windows returns focus to the
                    // control that last had it, which may since have been
                    // disabled. That leaves the window taking no keys.
                    if (((long)wParam & 0xFFFF) != 0) Post(EnsureFocus);
                    return false;

                // Windows tells every top-level window when a volume appears or
                // disappears. Acting on that is instant and free, which is why
                // the drive poll can be a slow backstop rather than a wakeup
                // every second for as long as the app is open.
                case Win32.WM_DEVICECHANGE:
                {
                    int evt = (int)wParam;
                    if (evt is Win32.DBT_DEVICEREMOVECOMPLETE or Win32.DBT_DEVICEQUERYREMOVE
                        or Win32.DBT_DEVICEARRIVAL or Win32.DBT_DEVNODES_CHANGED)
                    {
                        _driveMonitor?.CheckNow();
                    }
                    result = (IntPtr)1;
                    return true;
                }
            }
            return false;
        }

        private void OnTimer(int id)
        {
            switch (id)
            {
                case TimerLiveStats: UpdateLiveStats(); break;
                case TimerSplit: if (_isRecording) _rec?.RequestSplit(); break;
                case TimerMaxLen:
                    Win32.KillTimer(Hwnd, (UIntPtr)TimerMaxLen);
                    ForceStopMaxLength();
                    break;
                case TimerDisk: CheckDiskSpace(); break;
                case TimerShutdown: PollSessionShutdown(); break;
                case TimerAutoStart:
                    Win32.KillTimer(Hwnd, (UIntPtr)TimerAutoStart);
                    // Timers still fire under the Settings dialog; recording
                    // must not start behind it with settings half changed.
                    if (_inSettings) { _autoStartPending = true; break; }
                    if (!_isRecording) PopulateDevices();
                    StartRecording();
                    break;
                case TimerTray: TryAddTray(); break;
            }
        }

        protected override bool OnCommand(int id, int code)
        {
            // Leaving one of the status lists is the moment it is safe to apply
            // an update that arrived while it was being read.
            if (code == Win32.LBN_KILLFOCUS && (id == IdOverview || id == IdStats))
            {
                FlushList(id);
                return true;
            }

            switch (id)
            {
                case IdExit:
                    HandleClose();
                    return true;
                case Win32.IDCANCEL:
                    // Escape. It dismisses a dialog, but here it would close the
                    // whole program. Alt+F4 and the close button arrive as
                    // WM_CLOSE and still exit.
                    return true;
                case IdSettings: OpenSettings(); return true;
                case IdRecord: ToggleRecording(); return true;
                case IdPause: TogglePause(); return true;
            }
            return false;
        }

        // ---- dashboard ----

        private void UpdateDashboard()
        {
            string devId = _cfg.DeviceId;
            var mic = _devices.Find(d => d.Id == devId);
            string micName = mic != null ? mic.Name
                : string.IsNullOrEmpty(devId) || devId == "none" ? "Not set" : "Disconnected";
            string folder = _cfg.SaveFolder;

            int split = _cfg.AutoSplitSecs;
            string overview =
                "Recording Device is set to: " + micName + "\n" +
                "Output Folder is set to: " + folder + "\n" +
                "Auto-Recording is: " + (_cfg.AutoStart ? "On" : "Off") + "\n" +
                "Auto-Split is: " + (split > 0 ? TimeText.Format(split) : "Off") + "\n" +
                _statusMsg;

            SetList(IdOverview, overview);
            if (InTray) Notifier.UpdateTray(TrayTip);
        }

        // ---- system tray ----

        /// <summary>True while the window is hidden behind its system tray icon.</summary>
        public bool InTray => _trayMutex != null;

        private string TrayTip => _cfg.WindowTitle + ", " + _statusMsg;

        private void EnterTray()
        {
            _trayMutex = new Mutex(false, TrayMutexName);
            TryAddTray();
        }

        /// <summary>
        /// Adds the icon, retrying for a while because at sign in the taskbar
        /// may not exist yet. If it never works the window is shown instead: the
        /// program must not end up running with no way to reach it.
        /// </summary>
        private void TryAddTray()
        {
            Win32.KillTimer(Hwnd, (UIntPtr)TimerTray);
            if (!InTray) return;
            if (Notifier.AddTray(TrayTip)) { _trayAttempts = 0; return; }

            if (++_trayAttempts < 60)
            {
                Win32.SetTimer(Hwnd, (UIntPtr)TimerTray, 1000, IntPtr.Zero);
                return;
            }
            Log.Warn("The system tray icon could not be added. Showing the window instead.");
            LeaveTray();
        }

        private void RemoveTray()
        {
            if (!InTray) return;
            Win32.KillTimer(Hwnd, (UIntPtr)TimerTray);
            Notifier.RemoveTray();
            _trayMutex.Dispose();
            _trayMutex = null;
        }

        private void LeaveTray()
        {
            RemoveTray();
            Win32.ShowWindow(Hwnd, Win32.SW_SHOWNORMAL);
            // A prompt may be open over the hidden window, and it is what needs answering.
            Win32.SetForegroundWindow(Win32.GetLastActivePopup(Hwnd));
        }

        private void OnTrayMessage(int evt, IntPtr position)
        {
            if (evt is Win32.NIN_SELECT or Win32.NIN_KEYSELECT) LeaveTray();
            else if (evt == Win32.WM_CONTEXTMENU)
            {
                // Disabled means a prompt is open. Show that rather than a menu
                // whose commands would run behind it.
                if (!Win32.IsWindowEnabled(Hwnd)) LeaveTray();
                else ShowTrayMenu((short)((long)position & 0xFFFF), (short)(((long)position >> 16) & 0xFFFF));
            }
        }

        private void ShowTrayMenu(int x, int y)
        {
            IntPtr menu = Win32.CreatePopupMenu();
            int choice;
            try
            {
                uint busy = _shuttingDown ? Win32.MF_GRAYED : Win32.MF_STRING;
                Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)MenuOpen, "&Open");
                Win32.AppendMenuW(menu, busy, (UIntPtr)MenuRecord, _isRecording ? "S&top Recording" : "&Start Recording");
                if (_isRecording)
                    Win32.AppendMenuW(menu, busy, (UIntPtr)MenuPause, _isPaused ? "R&esume" : "&Pause");
                Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)MenuExit, "E&xit");

                // Without these two the menu does not take the keyboard, or
                // stays open when something else is clicked.
                Win32.SetForegroundWindow(Hwnd);
                choice = Win32.TrackPopupMenu(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, x, y, 0, Hwnd, IntPtr.Zero);
                Win32.PostMessageW(Hwnd, Win32.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                Win32.DestroyMenu(menu);
            }

            switch (choice)
            {
                case MenuOpen: LeaveTray(); break;
                // The recording may have stopped by itself with the menu open.
                case MenuRecord: if (!_shuttingDown) ToggleRecording(); break;
                case MenuPause: if (_isRecording) TogglePause(); break;
                case MenuExit: HandleClose(); break;
            }
        }

        /// <summary>Asks a copy hidden in the system tray to show itself. False if there is none.</summary>
        public static bool ShowCopyInTray()
        {
            if (!Mutex.TryOpenExisting(TrayMutexName, out var held)) return false;
            held.Dispose();
            Win32.AllowSetForegroundWindow(uint.MaxValue);
            return Win32.PostMessageW(Win32.HWND_BROADCAST, ShowFromTrayMessage, IntPtr.Zero, IntPtr.Zero);
        }

        private void ShowStats(bool visible)
        {
            _statsVisible = visible;
            IntPtr h = Win32.GetDlgItem(Hwnd, IdStats);
            if (h == IntPtr.Zero) return;

            // Hiding the control that currently has focus would leave focus
            // nowhere and the screen reader silent, so hand it to the record
            // button first.
            if (!visible && Win32.GetFocus() == h)
                Win32.SetFocus(Win32.GetDlgItem(Hwnd, IdRecord));

            Win32.ShowWindow(h, visible ? Win32.SW_SHOW : 0);
        }

        /// <summary>
        /// Disables a button without losing keyboard focus. Disabling the
        /// focused control leaves focus nowhere: the window stays in front but
        /// ignores the keyboard until Alt+Tab reactivates it. Focus is parked on
        /// the window itself first, and <see cref="RestoreFocus"/> hands it back.
        /// </summary>
        private void Disable(int id)
        {
            IntPtr h = Win32.GetDlgItem(Hwnd, id);
            if (h != IntPtr.Zero && Win32.GetFocus() == h) Win32.SetFocus(Hwnd);
            Win32.EnableWindow(h, false);
        }

        /// <summary>Moves focus from wherever <see cref="Disable"/> parked it to a control.</summary>
        private void RestoreFocus(int id)
        {
            IntPtr f = Win32.GetFocus();
            if ((f == Hwnd || f == IntPtr.Zero) && IsForeground()) Focus(id);
        }

        /// <summary>Gives focus to the record button, or Exit if that is disabled, when nothing usable has it.</summary>
        private void EnsureFocus()
        {
            if (!IsForeground()) return;
            IntPtr f = Win32.GetFocus();
            if (f != IntPtr.Zero && f != Hwnd && Win32.IsWindowEnabled(f) && Win32.IsWindowVisible(f)) return;
            IntPtr rec = Win32.GetDlgItem(Hwnd, IdRecord);
            Focus(Win32.IsWindowEnabled(rec) ? IdRecord : IdExit);
        }

        private readonly Dictionary<int, string> _listShown = new();
        private readonly Dictionary<int, string> _listPending = new();

        /// <summary>
        /// Updates one of the read-only lists, but never while it has keyboard
        /// focus.
        ///
        /// The live stats are rewritten once a second. Rebuilding a list box
        /// under a screen reader that is sitting in it makes it re-announce and
        /// loses the reading position, so an update that arrives while the user
        /// is in the control is held back and applied when focus leaves. The
        /// value is also skipped entirely when nothing actually changed.
        /// </summary>
        private void SetList(int id, string text)
        {
            if (_listShown.TryGetValue(id, out string current) && current == text)
            {
                _listPending.Remove(id);
                return;
            }

            IntPtr h = Win32.GetDlgItem(Hwnd, id);
            if (h != IntPtr.Zero && Win32.GetFocus() == h)
            {
                _listPending[id] = text;
                return;
            }

            _listPending.Remove(id);
            _listShown[id] = text;
            Win32.ListSetLines(Hwnd, id, text);
        }

        /// <summary>Applies an update that was deferred while the list was focused.</summary>
        private void FlushList(int id)
        {
            if (!_listPending.TryGetValue(id, out string text)) return;
            _listPending.Remove(id);
            _listShown[id] = text;
            Win32.ListSetLines(Hwnd, id, text);
        }

        private void SetStats(string text) => SetList(IdStats, text);

        private string StatsText() => Win32.ListGetAll(Hwnd, IdStats);

        private void UpdateLiveStats()
        {
            if (!_isRecording || _rec == null) return;
            try
            {
                int sr = ParseInt(_cfg.SampleRate, 48000);

                long frames = _rec.TotalFramesWritten;
                long seconds = sr > 0 ? frames / sr : 0;
                double mb = _rec.CurrentFileBytes / (1024.0 * 1024);

                long m = seconds / 60, s = seconds % 60;
                string timeStr = "Recording time, " + (m > 0
                    ? m + " minutes, " + s + " seconds. "
                    : s + " seconds. ");

                string text;
                if (_cfg.AutoSplitSecs > 0)
                {
                    string splitInfo = _splitCount > 1 ? " (Split " + _splitCount + ")" : "";
                    text = timeStr + mb.ToString("F2", CultureInfo.InvariantCulture) +
                           " MB Storage used on current split" + splitInfo + ".";
                }
                else
                {
                    text = timeStr + mb.ToString("F2", CultureInfo.InvariantCulture) + " MB Storage used.";
                }
                SetStats(text);
            }
            catch
            {
            }
        }

        private static int ParseInt(string s, int fallback) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        // ---- feedback helpers ----

        private void Speak(string msg) => Speech.Speak(msg);

        /// <summary>
        /// Notification bodies are kept to one short sentence on purpose. The
        /// shell clips a toast after two or three lines, so anything longer
        /// gets cut off mid-thought; the full wording goes to the dialog and to
        /// the screen reader instead, neither of which has that limit.
        /// </summary>
        private void Notify(string title, string msg, string settingKey, Notifier.Level level = Notifier.Level.Info)
        {
            if (!_cfg.NotifyEnabled(settingKey)) return;
            Notifier.Notify(title, msg, level);
        }

        private void PlaySound(string eventName)
        {
            if (!_cfg.SndEnabled(eventName)) return;
            Sounds.Play(_cfg.SoundFor(eventName), _cfg.SndVolume);
        }

        // ---- settings ----

        private void OpenSettings()
        {
            PopulateDevices();
            var dlg = new SettingsDialog(_cfg, _devices);
            _inSettings = true;
            try { dlg.ShowModal(Hwnd); }
            finally { _inSettings = false; }

            // Refreshed however the dialog closed: Check for Updates Now saves
            // the settings too, and the dialog can then be closed with Escape.
            Win32.SetWindowTextW(Hwnd, _cfg.WindowTitle);
            Notifier.AppName = _cfg.WindowTitle; // notifications follow the window title
            UpdateDashboard();

            // A watcher waiting to resume holds the devices and folder it was
            // started with. Restart it so it waits for the ones now configured.
            if (_autoResume != null && _autoResume.IsRunning)
            {
                string missing = _autoResume.Missing;
                _autoResume.Stop();
                StartAutoResume(missing);
            }

            RunDeferred();
        }

        // ---- recording ----

        private void ToggleRecording()
        {
            Win32.KillTimer(Hwnd, (UIntPtr)TimerAutoStart);
            if (_statusMsg.StartsWith("Status: Auto-recording", StringComparison.Ordinal))
            {
                _statusMsg = "Status: Ready";
                UpdateDashboard();
            }

            if (_isRecording) StopRecording();
            else StartRecording();
        }

        private void StartRecording()
        {
            if (_isRecording || _shuttingDown) return;

            string folder = _cfg.SaveFolder;
            if (string.IsNullOrEmpty(folder))
            {
                Critical("Please select an output directory in settings before recording.", "Output Directory Error");
                return;
            }

            string root = Recorder.DriveRootOf(folder);
            if (root != null && !Directory.Exists(root))
            {
                Warn("The output drive you configured is currently disconnected.\r\n\r\n" +
                     "Like your microphone settings, this app does not automatically default to another location " +
                     "to prevent lost files.\r\n\r\nPlease reconnect the drive or select a new output folder in Settings.",
                    "Output Drive Missing");
                return;
            }

            int sr = ParseInt(_cfg.SampleRate, 48000);
            int bd = ParseInt(_cfg.BitDepth, 24);
            int ch = ParseInt(_cfg.Channels, 2);
            int bufSize = _cfg.BufferSize;

            bool lowSpace = false;
            try
            {
                var di = new DriveInfo(root);
                double bytesPerHour = (double)sr * ch * (bd / 8.0) * 3600;
                lowSpace = di.AvailableFreeSpace < bytesPerHour * 0.25;
            }
            catch (Exception e)
            {
                Log.Warn("Failed to check disk space: " + e.Message);
            }

            string devId = _cfg.DeviceId;
            if (string.IsNullOrEmpty(devId))
            {
                Warn("No audio device has been configured yet. Please open Settings and explicitly select an input device.",
                    "Warning");
                return;
            }

            var mic1 = _devices.Find(d => d.Id == devId);
            if (mic1 == null)
            {
                Warn("Input 1 is disconnected. Please reconnect it or open Settings and select a valid audio device.",
                    "Warning");
                return;
            }

            AudioDevice mic2 = null;
            string dev2Id = _cfg.Device2Id;
            if (dev2Id != "none" && !string.IsNullOrEmpty(dev2Id))
            {
                mic2 = _devices.Find(d => d.Id == dev2Id);
                if (mic2 == null)
                {
                    Warn("Input 2 is disconnected. Please reconnect or disable it in Settings.", "Warning");
                    return;
                }
            }

            if (bd != 16 && bd != 24 && bd != 32)
            {
                Critical("Unsupported bit depth: " + bd, "Audio Error");
                return;
            }

            string prefix = Naming.SanitizePrefix(_cfg.FilenamePrefix);

            try
            {
                _rec = new Recorder(_cfg)
                {
                    OnError = m => Post(() => HandleError(m)),
                    OnSplit = () => Post(OnSplitCompleted),
                    OnMicDisconnected = (n, cont) => Post(() => HandleMicDisconnect(n, cont)),
                    OnStallChanged = (n, stalled) => Post(() => HandleStallChanged(n, stalled)),
                };

                _isRecording = true;
                _isPaused = false;
                _splitCount = 1;
                _lastDiskWarningLevel = 0;

                Text(IdRecord, "S&top Recording");
                Enable(IdPause, true);
                Text(IdPause, "&Pause");
                Disable(IdSettings);
                RestoreFocus(IdRecord);

                _rec.Start(mic1, mic2, sr, ch, bd, bufSize, prefix);
                _driveMonitor.Start();

                int splitSecs = _cfg.AutoSplitSecs;
                if (splitSecs > 0) Win32.SetTimer(Hwnd, (UIntPtr)TimerSplit, (uint)(splitSecs * 1000), IntPtr.Zero);

                int maxLen = _cfg.MaxLengthSecs;
                if (maxLen > 0) Win32.SetTimer(Hwnd, (UIntPtr)TimerMaxLen, (uint)(maxLen * 1000L), IntPtr.Zero);

                Win32.SetTimer(Hwnd, (UIntPtr)TimerDisk, 5000, IntPtr.Zero);

                SetStats(splitSecs > 0
                    ? "Recording time, 0 seconds. 0.00 MB Storage used on current split."
                    : "Recording time, 0 seconds. 0.00 MB Storage used.");
                ShowStats(true);
                Win32.SetTimer(Hwnd, (UIntPtr)TimerLiveStats, 1000, IntPtr.Zero);

                Speak("Recording started");
                _statusMsg = splitSecs > 0
                    ? "Status: Recording Split " + _splitCount + " to " + Path.GetFileName(_rec.CurrentFilename)
                    : "Status: Recording to " + Path.GetFileName(_rec.CurrentFilename);
                UpdateDashboard();

                PlaySound("start");
                Notify("Recording Started", "Audio recording has begun.", "notify_start_stop");

                // Recording by hand settles what the watcher was waiting for.
                _autoResume?.Stop();
            }
            catch (Exception e)
            {
                _isRecording = false;
                Text(IdRecord, "&Start Recording");
                Enable(IdPause, false);
                Enable(IdSettings, true);
                ShowStats(false);
                Log.Error("Failed to start recording: " + e.Message, e);
                Critical("Failed to start recording.\r\n\r\nError: " + e.Message, "Audio Error");
                return;
            }

            // After the recording is running, so that one started unattended
            // does not sit waiting for someone to answer this.
            if (lowSpace)
                Warn("You have very little disk space left on this drive (less than 15 minutes of recording time)!",
                    "Low Disk Space");
        }

        private void TogglePause()
        {
            if (_rec == null) return;
            _isPaused = !_isPaused;
            _rec.IsPaused = _isPaused;

            if (_isPaused)
            {
                PlaySound("pause");
                Speak("Recording paused");
                Text(IdPause, "R&esume");
                _statusMsg = _cfg.AutoSplitSecs > 0
                    ? "Status: Paused (Split " + _splitCount + ")"
                    : "Status: Paused";
            }
            else
            {
                PlaySound("unpause");
                Speak("Recording resumed");
                Text(IdPause, "&Pause");
                _statusMsg = _cfg.AutoSplitSecs > 0
                    ? "Status: Recording Split " + _splitCount + " to " + Path.GetFileName(_rec.CurrentFilename)
                    : "Status: Recording to " + Path.GetFileName(_rec.CurrentFilename);
            }
            UpdateDashboard();
        }

        private void OnSplitCompleted()
        {
            if (!_isRecording) return;
            _splitCount++;
            string msg = "Split " + _splitCount + " started";
            Notify("File Split", msg, "notify_split");
            Speak(msg);
            _statusMsg = "Status: Recording Split " + _splitCount + " to " + Path.GetFileName(_rec?.CurrentFilename ?? "");
            UpdateDashboard();
        }

        private void ForceStopMaxLength()
        {
            if (!_isRecording) return;
            StopRecording(false);
            Notify("Max Length Reached", "Stopped: maximum recording length reached.", "notify_start_stop");
        }

        private void StopRecording(bool notify = true)
        {
            if (!_isRecording && !_shuttingDown) return;

            _isRecording = false;
            _isPaused = false;

            Win32.KillTimer(Hwnd, (UIntPtr)TimerSplit);
            Win32.KillTimer(Hwnd, (UIntPtr)TimerMaxLen);
            Win32.KillTimer(Hwnd, (UIntPtr)TimerLiveStats);
            Win32.KillTimer(Hwnd, (UIntPtr)TimerDisk);

            Disable(IdRecord);
            Disable(IdPause);
            Disable(IdSettings);

            _statusMsg = "Status: Stopping and finalizing recording...";
            UpdateDashboard();
            _shuttingDown = true;

            if (_rec?.Session != null) Log.Info("Stop event set for session: " + _rec.Session.SessionId);
            _rec?.Stop();

            _notifyOnStop = notify;
            _shutdownPollCount = 0;
            Win32.SetTimer(Hwnd, (UIntPtr)TimerShutdown, 100, IntPtr.Zero);
        }

        private void PollSessionShutdown()
        {
            _shutdownPollCount++;

            if (_rec != null && _rec.WriterAlive)
            {
                if (_shutdownPollCount > 100) Log.Error("Writer thread stuck during shutdown!");
                else return;
            }

            if (_rec != null && _rec.ReadersAlive)
            {
                if (_shutdownPollCount > 50)
                    Log.Warn("Reader threads stuck during shutdown! Forcing exit from shutdown poll.");
                else return;
            }

            Win32.KillTimer(Hwnd, (UIntPtr)TimerShutdown);
            _shuttingDown = false;
            // Nothing is being written now, so stop watching the drive.
            _driveMonitor?.Stop();

            if (_notifyOnStop) Speak("Recording stopped");

            Text(IdRecord, "&Start Recording");
            Enable(IdRecord, true);
            Text(IdPause, "&Pause");
            Enable(IdSettings, true);
            ShowStats(false);
            RestoreFocus(IdRecord);

            _statusMsg = _autoResume != null && _autoResume.IsRunning ? WaitingStatus(_autoResume.Missing) : "Status: Ready";
            UpdateDashboard();
            PlaySound("stop");

            var session = _rec?.Session;
            _rec = null;

            if (_notifyOnStop && session != null)
            {
                int dropped = session.DroppedBlocks;
                int silence = session.SilenceBlocks;
                string msg;
                var level = Notifier.Level.Info;

                switch (session.Finalization)
                {
                    case FinalizationStatus.FinalizationFailed:
                        msg = "File finalization failed. The recording may be incomplete.";
                        level = Notifier.Level.Error;
                        Speak("Warning. File finalization failed.");
                        break;
                    case FinalizationStatus.NothingRecorded:
                        msg = "Stopped before any audio was recorded.";
                        level = Notifier.Level.Warning;
                        Speak(msg);
                        break;
                    case FinalizationStatus.Recording:
                        // The writer is still busy after the wait ran out.
                        msg = "The file is still being written. Please check it before relying on it.";
                        level = Notifier.Level.Warning;
                        Speak(msg);
                        break;
                    case FinalizationStatus.ClosedWithWarnings:
                        msg = "Saved with warnings. Please verify the recording.";
                        level = Notifier.Level.Warning;
                        Speak("Recording saved with verification warnings.");
                        break;
                    default:
                        if (dropped > 0 || silence > 0)
                        {
                            msg = "Saved, but " + dropped + " blocks dropped and " +
                                  silence + " silence blocks substituted.";
                            level = Notifier.Level.Warning;
                            Speak("Recording saved with quality warnings.");
                        }
                        else
                        {
                            msg = "File safely saved to disk.";
                            Speak("Recording saved successfully.");
                        }
                        break;
                }
                Notify(session.Finalization is FinalizationStatus.Success or FinalizationStatus.ClosedWithWarnings
                    ? "Recording Saved" : "Recording Stopped", msg, "notify_start_stop", level);
            }

            if (_pendingClose)
            {
                _pendingClose = false;
                DestroyAndQuit();
                return;
            }

            RunDeferred();
        }

        // ---- failure handling ----

        private void HandleError(string message)
        {
            string root = Recorder.DriveRootOf(_cfg.SaveFolder);
            if (root != null && !Directory.Exists(root))
                return; // the drive monitor owns this case

            StopRecording(false);
            Notify("Error", "Recording failed.", "notify_error", Notifier.Level.Error);
            Critical(message, "Recording Error");
        }

        /// <summary>
        /// An input went quiet, or came back. This never stops the recording.
        ///
        /// The Python build routed this into the error path, so two seconds of
        /// no data from a device ended the session and popped a modal dialog,
        /// turning a transient glitch into the permanent end of an unattended
        /// recording. It is now a warning: the writer keeps going and fills the
        /// gap with silence, and recovery is announced when data returns.
        /// </summary>
        private void HandleStallChanged(int inputNumber, bool stalled)
        {
            if (!_isRecording) return;

            string what = _rec != null && _cfg.Device2Id != "none" ? "Input " + inputNumber : "The input";

            if (stalled)
            {
                Speak(what + " stopped delivering audio. Still recording.");
                Notify("Input Stalled",
                    what + " stopped delivering audio. Recording continues.",
                    "notify_error", Notifier.Level.Warning);
            }
            else
            {
                Speak(what + " is delivering audio again.");
                Notify("Input Recovered", what + " is delivering audio again.",
                    "notify_error");
            }
        }

        private void HandleDriveDisconnect(string drive)
        {
            if (_handlingDisconnect) return;
            _handlingDisconnect = true;
            try
            {
                bool wasRecording = _isRecording;
                if (_isRecording) StopRecording();

                if (_cfg.NotifyDriveDisconnect)
                {
                    Notify("Drive Disconnected",
                        wasRecording
                            ? "Drive " + drive + " disconnected. Recording stopped."
                            : "Drive " + drive + " disconnected.",
                        "notify_drive_disconnect", Notifier.Level.Error);
                }

                if (wasRecording && _cfg.AutoResumeUnattended)
                {
                    StartAutoResume("drive");
                    Speak(WaitingFor("drive"));
                    _statusMsg = WaitingStatus("drive");
                    UpdateDashboard();
                    return;
                }

                Critical("The output drive (" + drive + ") was suddenly removed or disconnected.\r\n\r\n" +
                    (wasRecording
                        ? "The active recording was automatically stopped. Recording is stopping. " +
                          "File integrity has not yet been confirmed.\r\n\r\n"
                        : "") +
                    "Please reconnect the drive or go to Settings to select a new Output Directory.",
                    "Drive Disconnected");
            }
            finally
            {
                _handlingDisconnect = false;
            }
        }

        private void HandleMicDisconnect(int micNum, bool willContinue)
        {
            // A reader ending because Stop was pressed is not an unplugged mic.
            if (!_isRecording) return;
            string msg = "CRITICAL ERROR: Microphone " + micNum + " was unplugged or disabled during recording!";

            if (willContinue)
            {
                msg += "\r\n\r\nHowever, because 'Continue recording' is enabled, the recording will continue " +
                       "using the remaining input.";
                Notify("Microphone Disconnected",
                    "Microphone " + micNum + " disconnected. Continuing on the remaining input.",
                    "notify_mic_disconnect", Notifier.Level.Warning);
                Critical(msg, "Microphone Disconnected");
                return;
            }

            msg += "\r\n\r\nRecording is stopping. File integrity has not yet been confirmed.";
            StopRecording();
            Notify("Microphone Disconnected",
                "Microphone " + micNum + " disconnected. Recording stopped.",
                "notify_mic_disconnect", Notifier.Level.Error);

            if (_cfg.AutoResumeUnattended)
            {
                StartAutoResume("mic");
                Speak(WaitingFor("mic"));
                _statusMsg = WaitingStatus("mic");
                UpdateDashboard();
                return;
            }

            Critical(msg, "Microphone Disconnected");
        }

        private static string WaitingFor(string missing) => missing switch
        {
            "drive" => "Waiting for output drive to reconnect before resuming...",
            "mic" => "Waiting for microphone to reconnect before resuming...",
            _ => "Waiting for output drive and microphone to reconnect before resuming...",
        };

        private static string WaitingStatus(string missing) => "Status: Error - " + WaitingFor(missing);

        private void StartAutoResume(string missing)
        {
            if (_autoResume != null && _autoResume.IsRunning)
            {
                _autoResume.Missing = "both";
                return;
            }
            _autoResume = new AutoResumeWatcher(_cfg.SaveFolder, _cfg.DeviceId, _cfg.Device2Id, missing,
                m => Post(() => HandleAutoResume(m)));
            _autoResume.Start();
        }

        private void HandleAutoResume(string missing)
        {
            _autoResume?.Stop();
            if (_isRecording) return; // already started by hand

            // Still finalizing the session that just failed, or Settings is
            // open: StartRecording would refuse or start behind the dialog,
            // and the watcher has already stopped, so nothing would retry.
            bool defer = _shuttingDown || _inSettings;

            Speak(missing switch
            {
                "drive" => "Output drive found. Recording again after error.",
                "mic" => "Microphone found. Recording again after error.",
                _ => "Devices found. Recording again after error.",
            });

            // The device list has to be rebuilt: the reconnected endpoint is a
            // fresh object that the cached list does not contain.
            if (defer)
            {
                _resumePending = true;
                return;
            }
            PopulateDevices();
            StartRecording();
        }

        private void CheckDiskSpace()
        {
            if (!_isRecording || _rec == null || string.IsNullOrEmpty(_rec.SessionFolder)) return;

            try
            {
                string root = Recorder.DriveRootOf(_rec.SessionFolder);
                if (root == null) return;

                var di = new DriveInfo(root);
                long free = di.AvailableFreeSpace;

                int sr = ParseInt(_cfg.SampleRate, 48000);
                int ch = ParseInt(_cfg.Channels, 2);
                int bd = ParseInt(_cfg.BitDepth, 24);

                // FLAC is judged at the WAV rate too: noise barely compresses, and
                // a warning that comes early costs less than one that comes late.
                double bytesPerSecond = (double)sr * ch * (bd / 8.0);
                if (bytesPerSecond == 0) return;

                double remainingBytes = free - (256.0 * 1024 * 1024);
                if (remainingBytes < 0) remainingBytes = 0;
                double remainingMinutes = remainingBytes / (bytesPerSecond * 60);

                if (remainingMinutes <= 1 && _lastDiskWarningLevel < 4)
                {
                    _lastDiskWarningLevel = 4;
                    string msg = "Emergency: Less than 1 minute of disk space! Stopping recording.";
                    Log.Error(msg);
                    Speak(msg);
                    StopRecording();
                }
                else if (remainingMinutes <= 5 && _lastDiskWarningLevel < 3)
                {
                    _lastDiskWarningLevel = 3;
                    string msg = "Urgent Warning: Less than 5 minutes of disk space remaining!";
                    Log.Warn(msg);
                    Speak(msg);
                }
                else if (remainingMinutes <= 15 && _lastDiskWarningLevel < 2)
                {
                    _lastDiskWarningLevel = 2;
                    string msg = "Critical Warning: Less than 15 minutes of disk space remaining.";
                    Log.Warn(msg);
                    Speak(msg);
                }
                else if (remainingMinutes <= 60 && _lastDiskWarningLevel < 1)
                {
                    _lastDiskWarningLevel = 1;
                    string msg = "Warning: Less than 60 minutes of disk space remaining.";
                    Log.Warn(msg);
                    Speak(msg);
                }
                else if (remainingMinutes > 60)
                {
                    _lastDiskWarningLevel = 0;
                }
            }
            catch (Exception e)
            {
                Log.Error("Error checking disk space: " + e.Message);
            }
        }

        // ---- crash recovery ----

        private List<(string Journal, string File)> FindUnfinishedRecordings()
        {
            var found = new List<(string, string)>();
            var paths = new List<string> { Path.Combine(Config.AppDataDir, "active_recording.json") };

            string saveFolder = _cfg.SaveFolder;
            if (!string.IsNullOrEmpty(saveFolder) && Directory.Exists(saveFolder))
            {
                paths.Add(Path.Combine(saveFolder, "active_recording.json"));
                try
                {
                    var subs = new List<DirectoryInfo>(new DirectoryInfo(saveFolder).GetDirectories());
                    subs.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                    for (int i = 0; i < Math.Min(5, subs.Count); i++)
                        paths.Add(Path.Combine(subs[i].FullName, "active_recording.json"));
                }
                catch
                {
                }
            }

            foreach (string journalPath in paths)
            {
                if (!File.Exists(journalPath)) continue;
                try
                {
                    var data = JsonObject.Parse(File.ReadAllText(journalPath));
                    string filepath = data.GetString("current_file", "");

                    if (string.IsNullOrEmpty(filepath) || !File.Exists(filepath))
                    {
                        TryDelete(journalPath);
                        continue;
                    }

                    // A journal only means a recording did not close cleanly if
                    // nothing is still writing to it. The Python build and this
                    // one share the same journal path, so a session running in
                    // either will leave one sitting there live; offering to
                    // "repair" a file that is being recorded right now is both
                    // alarming and useless. If the file is still locked for
                    // writing, leave it alone.
                    if (IsInUse(filepath))
                    {
                        Log.Info("Skipping recovery prompt: " + filepath +
                                 " is still open, so a recording is in progress.");
                        continue;
                    }

                    found.Add((journalPath, filepath));
                }
                catch (Exception e)
                {
                    Log.Error("Failed to process recovery journal: " + e.Message);
                }
            }
            return found;
        }

        private void PromptRepairs(List<(string Journal, string File)> unfinished)
        {
            foreach (var (journalPath, filepath) in unfinished)
            {
                try
                {
                    long res = (long)new RepairDialog(filepath).ShowModal(Hwnd);
                    if (res == 1)
                    {
                        if (RecordingFile.Repair(filepath))
                        {
                            Info("The audio file was successfully repaired and should now be playable.",
                                "Repair Successful");
                            TryDelete(journalPath);
                        }
                        else
                        {
                            Warn("Could not repair the audio file. It may be too corrupted or not a valid recording.",
                                "Repair Failed");
                        }
                    }
                    else if (res == 2)
                    {
                        TryDelete(journalPath);
                    }
                }
                catch (Exception e)
                {
                    Log.Error("Failed to process recovery journal: " + e.Message);
                }
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

        /// <summary>
        /// True when another process still holds the file open for writing.
        /// Opening with no sharing succeeds only if nobody else has it.
        /// </summary>
        internal static bool IsInUse(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (FileNotFoundException)
            {
                // Derives from IOException, so it has to be caught first: a
                // file that is not there is not a file in use.
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch
            {
                // Permission problems are not evidence of an active recording.
                return false;
            }
        }

        // ---- shutdown ----

        private void HandleClose()
        {
            if (_pendingClose)
            {
                // Quitting now would cut off the file being finalized.
                if (_shuttingDown) { Speak("Still finalizing the recording. Please wait."); return; }
                DestroyAndQuit();
                return;
            }

            if (_isRecording && _cfg.ConfirmExit)
            {
                string stats = _statsVisible ? StatsText() : "Recording in progress.";
                bool leave = AskYesNo(
                    "You are currently recording.\r\n\r\n" + stats + "\r\n\r\n" +
                    "Are you sure you'd like to exit? If you do, your recording will be saved, " +
                    "and if you have notifications enabled, you will be sent a notification before the program exits.",
                    "Confirm Exit");
                if (!leave) return;
            }

            if (_isRecording || _shuttingDown)
            {
                _pendingClose = true;
                Speak("Finalizing recording before exit. Please do not turn off the computer.");
                StopRecording();
                return;
            }

            DestroyAndQuit();
        }

        /// <summary>
        /// Windows is shutting down. Finalize synchronously, pumping messages so
        /// the shutdown poll timer can still run, then let the session end.
        /// </summary>
        private void HandleEndSession()
        {
            // Nothing held back may run now: starting a recording or showing
            // the update offer would hold up the shutdown.
            _sessionEnding = true;
            if (!_isRecording && !_shuttingDown) return;

            _pendingClose = false; // do not destroy the window mid-pump
            StopRecording(false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_shuttingDown && sw.Elapsed.TotalSeconds < 30)
            {
                while (Win32.PeekMessageW(out var m, IntPtr.Zero, 0, 0, 1))
                {
                    Win32.TranslateMessage(ref m);
                    Win32.DispatchMessageW(ref m);
                }
                System.Threading.Thread.Sleep(20);
            }
        }

        private void DestroyAndQuit()
        {
            _driveMonitor?.Stop();
            _autoResume?.Stop();
            RemoveTray();
            Win32.DestroyWindow(Hwnd);
            Win32.PostQuitMessage(0);
        }
    }
}
