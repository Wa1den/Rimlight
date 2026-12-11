using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Rimlight.Capture;
using Rimlight.Leds;
using Rimlight.Power;
using Rimlight.Text;

namespace Rimlight;

public partial class MainWindow : Window
{
    readonly RimlightConfig _cfg = RimlightConfig.Load();
    readonly RimlightEngine _engine = new();
    readonly PowerWatcher _power;
    readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromMilliseconds(50) };

    readonly List<MonitorInfo> _monitors = Native.EnumerateMonitors();
    readonly List<Rectangle> _previewShapes = new();
    readonly List<Border> _previewLabels = new();
    System.Windows.Forms.NotifyIcon? _tray;
    byte[] _previewColors = Array.Empty<byte>();

    readonly List<UIElement> _pages = new();

    readonly TextBlock[] _statLabels = new TextBlock[10];
    readonly TextBlock[] _statValues = new TextBlock[10];

    /// <summary>Window width to come back to when the preview is switched on again.</summary>
    double _wideWidth;

    ComboBox _monitorBox = null!, _portBox = null!, _cornerBox = null!, _modeBox = null!, _langBox = null!;
    TextBlock _totalText = null!;
    StackPanel _offsetHost = null!;
    StackPanel _powerHost = null!;
    TextBlock _countNote = null!;
    TextBlock _cropStatus = null!;
    LayoutOverlay? _overlay;
    Button _overlayButton = null!;
    Button? _patchButton;

    /// <summary>Redraws the note under the autostart box; set while the Main section exists.</summary>
    Action? _refreshAutostart;
    TextBlock? _patchText;
    int _overlayLayoutVersion = -1;

    /// <summary>
    /// Test colours for calibration, in the order they are worth going through: white and
    /// grey for the balance, the three primaries for the hue and saturation sliders, then
    /// the mixtures that show whether the primaries came out right.
    /// </summary>
    static readonly (string key, Color color)[] Patches =
    {
        ("calib.patch.white", Color.FromRgb(255, 255, 255)),
        ("calib.patch.grey", Color.FromRgb(128, 128, 128)),
        ("calib.patch.red", Color.FromRgb(255, 0, 0)),
        ("calib.patch.green", Color.FromRgb(0, 255, 0)),
        ("calib.patch.blue", Color.FromRgb(0, 0, 255)),
        ("calib.patch.yellow", Color.FromRgb(255, 255, 0)),
        ("calib.patch.orange", Color.FromRgb(255, 128, 0)),
        ("calib.patch.cyan", Color.FromRgb(0, 255, 255)),
        ("calib.patch.sky", Color.FromRgb(0, 128, 255)),
        ("calib.patch.magenta", Color.FromRgb(255, 0, 255))
    };

    int _patchIndex;

    /// <summary>Strip brightness under a test colour; session state, like the colour itself.</summary>
    double _patchBrightness = 0.5;

    /// <summary>
    /// Editing a count field fires per keystroke, and each rebuild reopens the port because
    /// the LED total lives in the frame header. Settling first means one rebuild per edit
    /// instead of one per character.
    /// </summary>
    readonly DispatcherTimer _relayoutDebounce = new() { Interval = TimeSpan.FromMilliseconds(600) };

    /// <summary>
    /// Windows reports the display configuration several times while a driver comes back,
    /// and each report would otherwise restart capture on its own.
    /// </summary>
    readonly DispatcherTimer _displayDebounce = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    int _previewLayoutVersion = -1;
    bool _dirty;
    bool _rebuildingUi;

    /// <summary>
    /// Whether the strip is meant to be lit at all, as told by the two buttons.
    ///
    /// Kept apart from the engine's own pause because the two are set by different hands:
    /// a display coming back on resumes what the power events paused, and without this it
    /// would resume what the user had stopped as well.
    ///
    /// Session state on purpose: the program's job is to light the strip, so every start
    /// begins with the output running.
    /// </summary>
    bool _outputWanted = true;

    /// <summary>
    /// The last applied configuration. Edits act on _cfg immediately so the strip responds
    /// live, but nothing reaches disk until Apply; Cancel copies this back.
    /// </summary>
    RimlightConfig _saved = null!;

    /// <summary>
    /// With "minimise to tray" on, the window's close button hides to the tray instead of
    /// quitting - the usual behaviour for background utilities. Exiting for real happens
    /// through the tray menu, which sets this first.
    /// </summary>
    bool _reallyClosing;

    /// <summary>Settings ask for it, or the copy that restarted this one was out of sight.</summary>
    readonly bool _startMinimized;

    RuntimeWatch? _runtime;

    /// <summary>Set when closing to restart onto a new runtime: whether the next copy starts hidden.</summary>
    bool? _restartMinimized;

    public MainWindow()
    {
        InitializeComponent();

        ProbeLog.Configure(RimlightConfig.LogPath, _cfg.WriteLog);
        if (RimlightConfig.MigrationNote != null) ProbeLog.Log("config", RimlightConfig.MigrationNote);
        Loc.Configure(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(RimlightConfig.Path)!, "lang"));
        Loc.Load(_cfg.Language);

        Icon = LoadIcon();
        SetupChrome();
        _saved = _cfg.Clone();

        // Реестр и есть настоящее состояние автозапуска. Читается один раз здесь, а не при
        // каждой пересборке страниц: пересборка затёрла бы снятую, но ещё не применённую галку.
        _cfg.Autostart = _saved.Autostart = Autostart.IsEnabled();

        // Settings written before the switch to the EDID model know only the device name.
        // Filling the model in now rather than at the next Apply: a cable can be moved
        // between ports before the user has any reason to press it. Written onto the
        // applied copy as well, which is what reaches disk on exit.
        if (_cfg.MonitorModel.Length == 0)
        {
            var known = ScreenChoice.Find(_monitors, _cfg.MonitorDeviceName, "");
            if (known != null && known.Model.Length > 0)
                _cfg.MonitorModel = _saved.MonitorModel = known.Model;
        }

        // The watcher only reports; deciding what counts as "nobody is looking" stays here,
        // because it is this application's settings that say so.
        _power = new PowerWatcher();
        _power.Changed += (_, state) => ApplyPowerState(state);

        RestoreWindowGeometry();

        // Set before Show rather than in Loaded. Minimising from Loaded left an empty frame
        // on screen for a second or two while the tray icon and the sections were built - at
        // logon, with autostart on, that frame was the first thing to appear. MouseKeep 0.7.2
        // had the same and was fixed the same way.
        _startMinimized = _cfg.StartMinimized
            || Array.IndexOf(Environment.GetCommandLineArgs(), RuntimeWatch.MinimizedArg) > 0;
        if (_startMinimized)
        {
            WindowState = WindowState.Minimized;
            ShowActivated = false;
            if (_cfg.MinimizeToTray) ShowInTaskbar = false;
        }

        for (int i = 0; i < _statLabels.Length; i++)
        {
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Text("", dim: true, size: 12);
            label.Margin = new Thickness(0, 0, 18, 3);
            Grid.SetRow(label, i);
            var value = Text("", size: 12);
            value.Margin = new Thickness(0, 0, 0, 3);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            StatsGrid.Children.Add(label);
            StatsGrid.Children.Add(value);
            _statLabels[i] = label;
            _statValues[i] = value;
        }

        // оба места для статистики объявлены в разметке и переживают перестроение
        // страниц, поэтому место выбирается один раз здесь и дальше только по галке
        PlaceStats();

        PreviewToggle.Checked += (_, _) => { if (_rebuildingUi) return; _cfg.ShowPreview = true; MarkDirty(); ApplyPreviewLayout(); };
        PreviewToggle.Unchecked += (_, _) => { if (_rebuildingUi) return; _cfg.ShowPreview = false; MarkDirty(); ApplyPreviewLayout(); };

        Nav.SelectionChanged += (_, _) =>
        {
            int i = Nav.SelectedIndex;
            if (i < 0 || i >= _pages.Count) return;
            PageHost.Content = _pages[i];
        };
        if (TryFindResource("AccentButtonStyle") is Style accent) ApplyButton.Style = accent;

        BuildSettings();

        // after BuildSettings: the compact width is added up from the section rail,
        // and the rail is empty until the sections are in it
        ApplyPreviewLayout();

        _displayDebounce.Tick += (_, _) =>
        {
            _displayDebounce.Stop();
            ApplyDisplayChange();
        };

        Loaded += (_, _) =>
        {
            _power.Attach(this);
            System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(SessionEndHook);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SetupTray();
            UpdateChromeMetrics();
            Restart();

            // Attach reports the display straight away, the lock state was read in the
            // watcher's constructor, and neither of them raises anything on its own.
            ApplyPowerState(_power.State);

            // the startup pass measured the left column before anything was laid out
            if (!_cfg.ShowPreview) ApplyPreviewLayout();

            // StateChanged is not raised for the state the window was shown in, so the move
            // into the tray is made here; the taskbar button comes back for when the window
            // is opened from the tray
            if (_startMinimized && _cfg.MinimizeToTray)
            {
                Hide();
                ShowInTaskbar = true;
            }

            _runtime = new RuntimeWatch();
            ProbeLog.Log(Loc.P("рантайм", "runtime"), Loc.P("слежу за ", "watching ") + _runtime.Describe());
            _runtime.Replaced += (old, now) =>
            {
                ProbeLog.Log(Loc.P("рантайм", "runtime"),
                    Loc.P($"{old} удалён обновлением, перезапуск на {now}",
                          $"{old} removed by an update, restarting on {now}"));
                _restartMinimized = !IsVisible || WindowState == WindowState.Minimized;
                _reallyClosing = true;
                Close();
            };

            // Окно собрано и порт открыт: старая копия, если она ждёт, может уходить.
            int? updatedFrom = Updater.StartedBy();
            if (updatedFrom is int oldPid) Updater.ReportIn(oldPid);
            Updater.Tidy(updatedFrom);

            // after the engine, and not awaited: a slow answer from GitHub must not hold
            // up the strip lighting
            if (_cfg.CheckUpdates) _ = AnnounceUpdateAsync();
        };

        // the overlay is shown without activation, so its own key handler only fires while
        // it happens to hold focus; catch Escape here as well
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _overlay != null)
            {
                _overlay.Close();
                e.Handled = true;
            }
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _cfg.MinimizeToTray)
                Hide();
        };

        // hidden for this session only - nothing is written down, so the next start says
        // it again if the release is still newer
        UpdateClose.Click += (_, _) => UpdateCard.Visibility = Visibility.Collapsed;
        UpdateButton.Click += (_, _) => OpenUpdateWindow();

        _ui.Tick += (_, _) => RefreshUi();
        _ui.Start();

        _relayoutDebounce.Tick += (_, _) =>
        {
            _relayoutDebounce.Stop();
            _engine.RequestRelayout();
        };

        ApplyButton.Click += (_, _) => ApplyChanges();
        CancelButton.Click += (_, _) => CancelChanges();

        OutputButton.Click += (_, _) => { if (_outputWanted) StopOutput(); else StartOutput(); };


        // a Windows shutdown must not be cancelled into the tray
        Application.Current.SessionEnding += (_, _) => _reallyClosing = true;

        Closing += (_, e) =>
        {
            if (!_reallyClosing && _cfg.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            SaveOnExit();
            _overlay?.Close();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _power.Dispose();
            _engine.Dispose();

            // после движка: новая копия открывает порт, который эта только что освободила
            if (_restartMinimized is bool minimized)
            {
                if (RuntimeWatch.Launch(minimized)) RuntimeWatch.EndNow();
                ProbeLog.Log(Loc.P("рантайм", "runtime"),
                    Loc.P("не удалось запустить новую копию", "could not start a new copy"));
            }
        };
    }

    /// <summary>
    /// Window geometry is not a setting the user is editing, so it persists on its own -
    /// written onto the last applied config so pending edits stay discarded.
    /// </summary>
    void SaveOnExit()
    {
        SaveWindowGeometry();
        _saved.WindowWidth = _cfg.WindowWidth;
        _saved.WindowHeight = _cfg.WindowHeight;
        _saved.WindowLeft = _cfg.WindowLeft;
        _saved.WindowTop = _cfg.WindowTop;
        _saved.WindowMaximized = _cfg.WindowMaximized;
        _saved.Save();
    }

    void ApplyPowerState(PowerState state)
    {
        string? reason =
            state.Suspended && _cfg.OffOnSuspend ? Loc.P("сон", "sleep") :
            state.Locked && _cfg.OffOnLock ? Loc.P("блокировка", "locked") :
            state.DisplayOff && _cfg.OffOnDisplayOff ? Loc.P("экран выключен", "display off") :
            null;

        // Движок, остановленный кнопкой, событие питания не поднимает и не гасит: гасить
        // нечего, а порт закрыт.
        if (!_engine.IsRunning) return;

        // Погашенный экран не отдаёт композицию вообще, поэтому захват на это время
        // снимается: голодать и перебирать источники впустую незачем.
        _engine.SuspendCapture(state.DisplayOff);

        // Экран погашен, а гасить ленту не просили: держим последний кадр. Выходной поток
        // продолжает слать его сам, захват для этого не нужен.
        _engine.Freeze(state.DisplayOff && !_cfg.OffOnDisplayOff);

        // сон повторяет чёрный кадр, даже если лента уже погашена вместе с экраном
        bool fallingAsleep = state.Suspended && !_lastPower.Suspended;
        _lastPower = state;

        if (reason != null) _engine.Pause(reason, resend: fallingAsleep);
        else if (_outputWanted) _engine.Resume(WakeHoldOffMs(state));
    }

    PowerState _lastPower;

    /// <summary>
    /// Darkens the strip while Windows waits for the answer to "may the session end".
    ///
    /// The Closing handler does the same on exit, but on shutdown WPF answers this message
    /// first and closes its windows afterwards, from the dispatcher queue, and Windows is
    /// free to end the process once the session-end messages have been answered. In a test
    /// the window closed 83 ms after the message.
    ///
    /// Nothing turns the strip back on if the shutdown is cancelled: WPF shuts the program
    /// down on this message alone, cancelled or not.
    /// </summary>
    IntPtr SessionEndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_QUERYENDSESSION = 0x0011;

        if (msg == WM_QUERYENDSESSION && _cfg.OffOnExit && _engine.IsRunning)
            _engine.Pause(Loc.P("завершение работы Windows", "Windows session ending"), resend: true);

        return IntPtr.Zero;
    }

    // ---- смена конфигурации экранов ----------------------------------------

    /// <summary>
    /// The event arrives on the SystemEvents thread and repeats while a driver settles, so
    /// it is handed to the debounce timer rather than acted on.
    /// </summary>
    void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            _displayDebounce.Stop();
            _displayDebounce.Start();
        });

    /// <summary>
    /// Resolves the configured screen against the screens attached now, and moves capture
    /// onto it.
    ///
    /// A display driver restart, a driver update among them, renumbers the GDI device
    /// names. In one session \\.\DISPLAY2 came back as \\.\DISPLAY7, and every capture path
    /// went on asking for the old name: Desktop Duplication found no output, CreateDC
    /// returned nothing, and the WGC session threw on a stale HMONITOR. Nothing re-read
    /// the screen, so the strip sat at zero frames per second for eleven minutes until the
    /// program was restarted by hand.
    ///
    /// The EDID model is what makes this work at all: it is the same string across the
    /// rename, and the device name it is matched back to is written into the settings here
    /// so that a later reconnect does not resurrect the old one.
    /// </summary>
    void ApplyDisplayChange()
    {
        var fresh = Native.EnumerateMonitors();
        var found = ScreenChoice.FindSame(fresh, _cfg.MonitorDeviceName, _cfg.MonitorModel);
        RefreshMonitorList(fresh, found);

        // Само событие тоже пишется: в логе не было ни строки о том, что конфигурация
        // экранов менялась.
        ProbeLog.Log(Loc.P("экраны", "screens"),
                     Loc.P($"конфигурация изменилась, экранов {fresh.Count}, выбран {found?.DeviceName ?? "-"}",
                           $"configuration changed, {fresh.Count} screens, chosen {found?.DeviceName ?? "-"}"));

        if (found == null)
        {
            ProbeLog.Log(Loc.P("экраны", "screens"),
                         Loc.P($"экран {ScreenLabel()} не найден", $"screen {ScreenLabel()} not found"));

            // Без экрана захватывать нечего, а подстановка соседнего увела бы свет на
            // чужую панель с зонами, посчитанными под эту.
            if (_engine.IsRunning) _engine.Stop(blackout: true);
            return;
        }

        // Имя устройства сменила Windows, поэтому оно пишется и в сохранённую копию:
        // это не правка настроек, и полоса несохранённого изменения не появляется.
        _cfg.MonitorDeviceName = _saved.MonitorDeviceName = found.DeviceName;

        if (!_outputWanted) return;

        // движок стоял без экрана: порт закрыт, и поднимать надо целиком
        if (!_engine.IsRunning) { Restart(); return; }

        if (!ScreenChoice.Same(_engine.Monitor, found)) _engine.Rebind(found);
    }

    /// <summary>What the log shows in place of a screen that is not there.</summary>
    string ScreenLabel() =>
        _cfg.MonitorModel.Length > 0 ? _cfg.MonitorModel + " " + _cfg.MonitorDeviceName : _cfg.MonitorDeviceName;

    /// <summary>
    /// Puts the screens attached now in the settings list, keeping the choice on the one
    /// capture is using.
    /// </summary>
    void RefreshMonitorList(List<MonitorInfo> fresh, MonitorInfo? chosen)
    {
        _monitors.Clear();
        _monitors.AddRange(fresh);

        bool rebuilding = _rebuildingUi;
        _rebuildingUi = true;
        _monitorBox.Items.Clear();
        foreach (var m in _monitors) _monitorBox.Items.Add(m.ToString());
        _monitorBox.SelectedIndex = chosen == null ? -1 : _monitors.IndexOf(chosen);
        _rebuildingUi = rebuilding;
    }

    // ---- старт и стоп -------------------------------------------------------

    void StartOutput()
    {
        _outputWanted = true;

        // Тем же путём, что и запуск программы: заново читаются экран и порт, поднимается
        // захват.
        if (!_engine.IsRunning) Restart();

        // Тем же путём, что и возврат из сна: если ленту гасит питание, кнопка её не
        // зажигает.
        ApplyPowerState(_power.State);

        Say(_engine.IsPaused
            ? string.Format(Loc.T("bar.paused"), _engine.PauseReason)
            : Loc.T("bar.started"), StatusHoldMs);
    }

    /// <summary>
    /// Takes capture down along with the colour, rather than darkening the strip and
    /// leaving the screen being read.
    ///
    /// Stopping the output used to pause the send and nothing else: Desktop Duplication,
    /// the GPU reduction and the frame bus went on running at full rate, so the button
    /// darkened the strip and left the capture load where it was. Anything attached to the
    /// frame bus loses the picture until Start.
    /// </summary>
    void StopOutput()
    {
        _outputWanted = false;
        _engine.Stop(blackout: true);
        Say(Loc.T("bar.stopped"), StatusHoldMs);
    }

    /// <summary>How long an answer to a button press stays up against the timer.</summary>
    const int StatusHoldMs = 4000;

    /// <summary>
    /// Puts a line in the status bar, and optionally keeps it there for a while.
    ///
    /// A hold is needed because the timer has something to say twenty times a second, and
    /// it would replace the answer to a button press before it could be read.
    /// </summary>
    /// <param name="warn">
    /// A fault rather than a state, painted in the warning colour. The line took over from
    /// a card in the settings column that said the same thing a second time.
    /// </param>
    void Say(string text, int holdMs = 0, bool warn = false)
    {
        StatusText.Text = text;

        // Полоса режет строку по многоточию, поэтому целиком она читается в подсказке.
        StatusText.ToolTip = text;
        StatusText.Foreground = Res(warn ? "Warn" : "FgDim");
        _holdUntil = holdMs > 0 ? Environment.TickCount64 + holdMs : 0;
    }

    /// <summary>
    /// What the timer has to say, which waits its turn while a held message is still up.
    /// Anything the user does speaks over it, since that is an answer to a button press.
    /// </summary>
    void SayFromTick(string text, bool warn = false)
    {
        if (Environment.TickCount64 < _holdUntil) return;
        if (StatusText.Text != text) Say(text, 0, warn);
    }

    long _holdUntil;

    /// <summary>
    /// The frame rate as the status line shows it, held still between refreshes.
    ///
    /// The line is rebuilt twenty times a second, and a figure that changes by one every
    /// tick is unreadable. A second is long enough that the number stands still and short
    /// enough that a stall is still visible in it.
    /// </summary>
    int ShownRate()
    {
        long now = Environment.TickCount64;
        if (now - _rateAt < RateEveryMs) return _rateShown;

        _rateAt = now;
        _rateShown = (int)Math.Round(_engine.OutputFps);
        return _rateShown;
    }

    const int RateEveryMs = 1000;
    long _rateAt;
    int _rateShown;

    /// <summary>
    /// The frame rate with its noun in the right case.
    ///
    /// Russian declines the noun after a number - one кадр, two кадра, five кадров - and a
    /// status line that reads "3 кадров" looks like a bug in everything around it.
    /// </summary>
    static string Rate(int n)
    {
        int tail = n % 100, last = n % 10;

        string word = tail is >= 11 and <= 14 ? Loc.P("кадров", "frames")
                    : last == 1 ? Loc.P("кадр", "frame")
                    : last is >= 2 and <= 4 ? Loc.P("кадра", "frames")
                    : Loc.P("кадров", "frames");

        return string.Format(Loc.P("{0} {1} в секунду", "{0} {1} per second"), n, word);
    }

    /// <summary>
    /// How long the strip is left dark after a wake before sending resumes.
    ///
    /// A USB serial adapter re-enumerated during sleep is not back the instant Windows
    /// reports the resume, and writing into it costs a dropped link and a reconnect that
    /// takes just as long anyway.
    /// </summary>
    const int ResumeHoldMs = 2000;

    int WakeHoldOffMs(PowerState state)
    {
        if (state.Suspended || _power.LastResumeTicks == 0) return 0;

        long since = Environment.TickCount64 - _power.LastResumeTicks;
        return since < ResumeHoldMs ? (int)(ResumeHoldMs - since) : 0;
    }

    // ---- window geometry ----------------------------------------------------

    void RestoreWindowGeometry()
    {
        _wideWidth = Math.Max(MinWidth, _cfg.WindowWidth);
        Width = Math.Max(MinWidth, _cfg.WindowWidth);
        Height = Math.Max(MinHeight, _cfg.WindowHeight);

        if (_cfg.WindowLeft is double left && _cfg.WindowTop is double top)
        {
            // only honour a saved position that still lands on an attached monitor
            var vs = SystemParameters.VirtualScreenWidth;
            var vt = SystemParameters.VirtualScreenHeight;
            if (left > -Width && left < vs && top > -Height && top < vt)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (_cfg.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>
    /// The preview is the whole right side, so hiding it also narrows the window: the
    /// compact width is fixed and the wide one is remembered for the way back. Only the
    /// wide width is ever persisted.
    /// </summary>
    const double WideMinWidth = 1317;

    /// <summary>
    /// The usual rates for a USB serial controller. The list stops at 2 Mbaud: on a 16 MHz
    /// AVR, as in an Arduino Nano, that is the smallest divider the UART has.
    /// </summary>
    static readonly int[] BaudRates = { 115200, 230400, 250000, 500000, 1000000, 2000000 };

    /// <summary>Width of the settings column, the same with the preview and without it.
    /// Declared in MainWindow.xaml as well, and the two have to stay in step.</summary>
    const double PageWidth = 430;

    /// <summary>
    /// Shows or hides the preview, and gives the window a width to match.
    ///
    /// Without the preview the width is fixed rather than sized to content: SizeToContent
    /// leaves the Width property holding a stale number, so returning to the wide size took
    /// two assignments to work at all, and it recomputes the height along with the width.
    /// A width of its own also means the window cannot be dragged wider into empty space.
    /// </summary>
    /// <summary>
    /// The Capture section's page, so the pinned statistics card can follow it. Compared by
    /// reference rather than by index, which a reordered section list would silently break.
    /// </summary>
    UIElement? _capturePage;

    /// <summary>
    /// Moves the statistics grid between its two places.
    ///
    /// One grid rather than a copy in each place: its rows are built once at startup and
    /// the refresh writes into them twenty times a second, and two sets would double both
    /// halves of that for the one that is not on screen.
    /// </summary>
    void PlaceStats()
    {
        Border host = _cfg.StatsUnderPreview ? StatsCard : StatsHost;

        if (StatsGrid.Parent is Border old)
        {
            if (ReferenceEquals(old, host)) return;
            old.Child = null;
        }

        host.Child = StatsGrid;
    }

    Image? _screenImage;
    UIElement? _screenToggle;
    byte[] _screenBuffer = Array.Empty<byte>();
    long _screenVersion;

    Button? _aspectButton;

    /// <summary>
    /// The two controls of the preview itself, over it in the title bar rather than on a
    /// settings page: they are ways of looking at the layout, used while working on it.
    /// Rebuilt whole on a language change, because their explanations live inside the
    /// elements and there is nothing to reassign.
    /// </summary>
    void BuildBarControls()
    {
        PreviewTools.Children.Clear();

        _aspectButton = new Button
        {
            Content = new TextBlock
            {
                Text = "",
                FontFamily = (FontFamily)FindResource("Icons"),
                FontSize = 12
            },
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,

            // всплывающая подсказка наследует шрифт значка, в котором букв нет
            ToolTip = new TextBlock
            {
                Text = Loc.T("bar.aspect"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12
            }
        };
        _aspectButton.Click += (_, _) => FitPreviewAspect();

        _screenToggle = Check(Loc.T("bar.screen"), _cfg.ShowScreen, v =>
        {
            _cfg.ShowScreen = v;
            UpdateScreenPreview();
        }, Loc.T("bar.screen.note"));

        if (_screenToggle is FrameworkElement fe)
            fe.VerticalAlignment = VerticalAlignment.Center;

        // кнопка у самого края, ближе к системным кнопкам окна
        PreviewTools.Children.Add(_screenToggle);
        PreviewTools.Children.Add(_aspectButton);

        ShowBarControls(_cfg.ShowPreview);
    }

    void ShowBarControls(bool on) =>
        PreviewTools.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Changes the window width so the preview holds the screen's own proportions.
    ///
    /// Width only: the height is where the settings page lives, and stretching it to fit a
    /// 21:9 screen would leave the page short. The two left columns are fixed, so a change
    /// in window width reaches the preview one for one.
    /// </summary>
    void FitPreviewAspect()
    {
        var monitor = _engine.Monitor;
        if (monitor == null || monitor.Height <= 0 || !_cfg.ShowPreview) return;

        double cw = PreviewCanvas.ActualWidth, ch = PreviewCanvas.ActualHeight;
        if (cw < 10 || ch < 10) return;

        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;

        double wanted = ch * monitor.Width / monitor.Height;

        // не уже узкого предела и не шире рабочей области: за её краем окно не подвинуть
        double max = Math.Max(WideMinWidth, SystemParameters.WorkArea.Width);
        Width = Math.Clamp(ActualWidth + (wanted - cw), WideMinWidth, max);

        // чтобы возврат из скрытого превью пришёл к этой же ширине
        _wideWidth = Width;
    }

    /// <summary>
    /// Puts the newest reduced frame under the zone ring.
    ///
    /// The frame is a couple of hundred pixels across, so building an image out of it on
    /// the UI tick costs little, and a tick where nothing new arrived does nothing at all.
    /// </summary>
    void UpdateScreenPreview()
    {
        bool on = _cfg.ShowScreen && _cfg.ShowPreview;
        _engine.ScreenWanted = on;

        if (_screenImage == null) return;

        if (!on || !_engine.IsRunning)
        {
            // ничего не захватывается, а застывший кадр читался бы как то, что на экране
            // сейчас
            if (_screenImage.Source == null) return;

            _screenImage.Source = null;
            _screenVersion = 0;
            return;
        }

        if (!_engine.TryTakeScreen(ref _screenBuffer, ref _screenVersion, out int w, out int h, out int stride))
            return;

        if (w <= 0 || h <= 0 || stride <= 0) return;

        var frame = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, _screenBuffer, stride);
        frame.Freeze();   // построен не в потоке отрисовки, поэтому только замороженным
        _screenImage.Source = frame;
    }

    void ApplyPreviewLayout()
    {
        if (_cfg.ShowPreview)
        {
            RightColumn.Visibility = Visibility.Visible;
            ShowBarControls(true);
            MaxWidth = double.PositiveInfinity;
            MinWidth = WideMinWidth;
            if (IsLoaded && WindowState == WindowState.Normal)
                Width = Math.Max(WideMinWidth, _wideWidth);
            return;
        }

        // capture only on the actual transition out of wide mode: a repeat call while
        // already compact (Apply, Cancel, a language rebuild) would capture the
        // compact width and the window would come back too narrow
        if (RightColumn.Visibility == Visibility.Visible
            && IsLoaded && WindowState == WindowState.Normal && ActualWidth >= WideMinWidth)
            _wideWidth = ActualWidth;

        double narrow = NarrowWidth();

        RightColumn.Visibility = Visibility.Collapsed;
        ShowBarControls(false);
        MinWidth = 0;
        Width = narrow;
        MinWidth = MaxWidth = narrow;
    }

    /// <summary>
    /// What is left of the window once the preview is gone: the left column and the
    /// settings page. Added up rather than asked of the layout, because the point is a
    /// width that does not depend on what is written in the window.
    ///
    /// The page column already holds the page's right margin, and the content covers the
    /// whole window frame, so that margin is the gap at the window edge.
    /// </summary>
    double NarrowWidth() => LeftColumnWidth() + PageWidth;

    /// <summary>
    /// The auto-sized first column: the wider of the section rail and the program name
    /// over it.
    ///
    /// Measured, not read: a language change rebuilds the section captions, and before the
    /// window is shown nothing has been laid out at all. DesiredSize covers the margins
    /// either way.
    /// </summary>
    double LeftColumnWidth()
    {
        var any = new Size(double.PositiveInfinity, double.PositiveInfinity);
        Rail.Measure(any);
        TitleName.Measure(any);
        return Math.Max(Rail.DesiredSize.Width, TitleName.DesiredSize.Width);
    }

    void SaveWindowGeometry()
    {
        _cfg.WindowMaximized = WindowState == WindowState.Maximized;

        // RestoreBounds holds the pre-maximise rectangle; ActualWidth would save the
        // maximised size and the window would never come back to its normal shape
        var r = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;

        if (r.Width > 100 && r.Height > 100)
        {
            // in compact mode the actual width is the auto-fit one; keep the wide width
            _cfg.WindowWidth = _cfg.ShowPreview ? r.Width : _wideWidth;
            _cfg.WindowHeight = r.Height;
            _cfg.WindowLeft = r.Left;
            _cfg.WindowTop = r.Top;
        }
    }

    // ---- tray ---------------------------------------------------------------

    /// <summary>
    /// The icon is embedded rather than shipped beside the exe: a content file cannot be
    /// resolved from a single-file publish, which crashed the published build outright.
    /// </summary>
    static System.Windows.Media.Imaging.BitmapFrame? LoadIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/icon.ico"))?.Stream;
            return s == null ? null : System.Windows.Media.Imaging.BitmapFrame.Create(s);
        }
        catch { return null; }
    }

    static System.Drawing.Icon TrayIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/icon.ico"))?.Stream;
            return s == null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(s);
        }
        catch { return System.Drawing.SystemIcons.Application; }
    }

    void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = TrayIcon(),
            Text = "Rimlight",
            // present for the whole session, not just while minimised - otherwise the only
            // way back from the tray is to already know the app is running
            Visible = _cfg.MinimizeToTray
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("tray.show"), null, (_, _) => RestoreFromTray());
        menu.Items.Add(Loc.T("main.exit"), null, (_, _) => { _reallyClosing = true; Close(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => RestoreFromTray();
    }

    void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    // ---- settings UI --------------------------------------------------------

    void BuildSettings()
    {
        int selected = Math.Max(0, Nav.SelectedIndex);   // survive a rebuild on the open section

        _rebuildingUi = true;
        Nav.Items.Clear();
        _pages.Clear();
        PreviewToggle.Content = Loc.T("nav.preview");
        PreviewToggle.IsChecked = _cfg.ShowPreview;    // guarded by _rebuildingUi
        BuildBarControls();

        AddTab(Loc.T("tab.main"), "", panel =>
        {
            _langBox = new ComboBox { Margin = new Thickness(0, 2, 0, 4) };
            foreach (var code in Loc.Available) _langBox.Items.Add(Loc.DisplayName(code));
            _langBox.SelectedIndex = Math.Max(0, Array.IndexOf(Loc.Available, Loc.Language));
            _langBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                _cfg.Language = Loc.Available[Math.Max(0, _langBox.SelectedIndex)];
                MarkDirty();
                Loc.Configure(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(RimlightConfig.Path)!, "lang"));
        Loc.Load(_cfg.Language);
                BuildSettings();          // the whole panel is built in code, so rebuild it
            };
            panel.Children.Add(Labeled(Loc.T("main.language"), _langBox, Loc.T("main.language.note")));

            panel.Children.Add(Header(Loc.T("main.window")));

            var backdropBox = new ComboBox { Margin = new Thickness(0, 2, 0, 4) };
            foreach (var backdrop in Backdrops) backdropBox.Items.Add(Loc.T(BackdropKey(backdrop)));
            backdropBox.SelectedIndex = Math.Max(0, Array.IndexOf(Backdrops, _cfg.Backdrop));
            backdropBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi || backdropBox.SelectedIndex < 0) return;

                // список поднимает событие и при входе в дерево, с тем же значением
                var chosen = Backdrops[backdropBox.SelectedIndex];
                if (chosen == _cfg.Backdrop) return;

                _cfg.Backdrop = chosen;
                ApplyBackdrop();
                MarkDirty();
            };
            panel.Children.Add(Labeled(Loc.T("main.backdrop"), backdropBox, Loc.T("main.backdrop.note")));

            // starting minimised only makes sense together with the tray, so the option
            // follows the tray checkbox
            CheckBox startMin = null!;
            panel.Children.Add(Check(Loc.T("main.tray"), _cfg.MinimizeToTray, v =>
            {
                _cfg.MinimizeToTray = v;
                if (_tray != null) _tray.Visible = v;
                startMin.IsEnabled = v;
                if (!v) startMin.IsChecked = false;
            }));
            startMin = (CheckBox)Check(Loc.T("main.startmin"), _cfg.StartMinimized, v => _cfg.StartMinimized = v);
            startMin.IsEnabled = _cfg.MinimizeToTray;
            panel.Children.Add(startMin);

            panel.Children.Add(Check(Loc.T("main.boost"), _cfg.PreviewBoost, v => _cfg.PreviewBoost = v,
                Loc.T("main.boost.note")));

            panel.Children.Add(Header(Loc.T("main.startup")));

            // галка остаётся включённой, если запись ведёт на другую копию: автозапуск есть,
            // просто не этот; снятие и повторная установка переводят его на эту копию
            var otherCopy = Text("", dim: true, size: 12);
            otherCopy.Margin = new Thickness(0, 0, 0, 6);
            _refreshAutostart = ShowOtherCopy;
            void ShowOtherCopy()
            {
                string? other = _cfg.Autostart ? Autostart.OtherCopy() : null;
                otherCopy.Text = other == null ? "" : string.Format(Loc.T("main.autostart.other"), other);
                otherCopy.Visibility = other == null ? Visibility.Collapsed : Visibility.Visible;
            }

            panel.Children.Add(Check(Loc.T("main.autostart"), _cfg.Autostart, v =>
            {
                _cfg.Autostart = v;      // в реестр уходит по «Применить»
                ShowOtherCopy();
            }));
            panel.Children.Add(otherCopy);
            ShowOtherCopy();

            panel.Children.Add(Header(Loc.T("main.settings"), Loc.T("main.settings.note")));

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var exportBtn = new Button { Content = Loc.T("main.export"), Padding = new Thickness(11, 5, 11, 6), Margin = new Thickness(0, 0, 6, 0) };
            exportBtn.Click += (_, _) => ExportConfig();
            var importBtn = new Button { Content = Loc.T("main.import"), Padding = new Thickness(11, 5, 11, 6), Margin = new Thickness(0, 0, 6, 0) };
            importBtn.Click += (_, _) => ImportConfig();
            var resetBtn = new Button { Content = Loc.T("main.reset"), Padding = new Thickness(11, 5, 11, 6) };
            resetBtn.Click += (_, _) => ResetConfig();
            row.Children.Add(exportBtn);
            row.Children.Add(importBtn);
            row.Children.Add(resetBtn);
            row.Children.Add(HelpIcon(Loc.T("main.reset.note")));
            panel.Children.Add(row);

            panel.Children.Add(Header(Loc.T("main.logs"), Loc.T("main.logs.note")));
            panel.Children.Add(Check(Loc.T("main.log"), _cfg.WriteLog, v =>
            {
                _cfg.WriteLog = v;
                ProbeLog.Configure(RimlightConfig.LogPath, v);
            }));
            panel.Children.Add(PathLink(RimlightConfig.LogPath));
        });

        AddTab(Loc.T("tab.device"), "", panel =>
        {
            _monitorBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
            foreach (var m in _monitors) _monitorBox.Items.Add(m.ToString());
            var chosen = ScreenChoice.Find(_monitors, _cfg.MonitorDeviceName, _cfg.MonitorModel);
            _monitorBox.SelectedIndex = chosen == null ? 0 : Math.Max(0, _monitors.IndexOf(chosen));
            // Without this the screen was applied live and then lost: only the applied
            // copy of the settings reaches disk, and nothing marked the choice as an edit.
            // The choice lands in the config here rather than in Restart: the unsaved bar
            // compares the two copies, and a change that has not reached the config yet is
            // a change it cannot see. Capture keeps running on the screen it resolved at
            // start-up until the reconnect button is pressed.
            _monitorBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;

                int i = _monitorBox.SelectedIndex;
                if (i >= 0 && i < _monitors.Count)
                {
                    _cfg.MonitorDeviceName = _monitors[i].DeviceName;
                    _cfg.MonitorModel = _monitors[i].Model;
                }
                MarkDirty();
            };
            panel.Children.Add(Labeled(Loc.T("device.monitor"), _monitorBox));

            // Before the port: which ports can be offered at all depends on it.
            var protocolBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
            protocolBox.Items.Add(Loc.T("device.protocol.adalight"));
            protocolBox.Items.Add(Loc.T("device.protocol.awa"));
            protocolBox.SelectedIndex = _cfg.Protocol == DeviceProtocol.Awa ? 1 : 0;
            protocolBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                SwitchProtocol(protocolBox.SelectedIndex == 1 ? DeviceProtocol.Awa : DeviceProtocol.Adalight);
            };
            panel.Children.Add(Labeled(Loc.T("device.protocol"), protocolBox, Loc.T("device.protocol.note")));

            // Only boards that can speak the chosen protocol are offered, and the list is
            // read again each time it opens: a board plugged in after start-up has to appear
            // without a restart of the program.
            _portBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
            FillPorts();
            _portBox.DropDownOpened += (_, _) => FillPorts();
            _portBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi || _fillingPorts || _portBox.SelectedItem is not string name) return;
                if (string.Equals(name, _cfg.PortName, StringComparison.OrdinalIgnoreCase)) return;

                _cfg.PortName = name;
                MarkDirty();
            };
            panel.Children.Add(Labeled(Loc.T("device.port"), _portBox));

            // A board with USB on the chip ignores the baud rate, so there is nothing to set.
            if (_cfg.Protocol == DeviceProtocol.Adalight)
            {

                // A value from an older settings file or a hand-edited one is kept in the list
                // rather than replaced: the firmware it matches is already flashed.
                var rates = new List<int>(BaudRates);
                if (_cfg.BaudRate > 0 && !rates.Contains(_cfg.BaudRate))
                {
                    rates.Add(_cfg.BaudRate);
                    rates.Sort();
                }

                var baudBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
                foreach (int rate in rates)
                    baudBox.Items.Add(rate.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', ' '));
                baudBox.SelectedIndex = rates.IndexOf(_cfg.BaudRate);
                baudBox.SelectionChanged += (_, _) =>
                {
                    if (_rebuildingUi || baudBox.SelectedIndex < 0) return;

                    // список поднимает событие и при входе в дерево, с тем же значением
                    int chosen = rates[baudBox.SelectedIndex];
                    if (chosen == _cfg.BaudRate) return;

                    _cfg.BaudRate = chosen;
                    MarkDirty();
                };
                panel.Children.Add(Labeled(Loc.T("device.baud"), baudBox, Loc.T("device.baud.note")));
            }

            var orderBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
            foreach (var order in ColorOrders.All) orderBox.Items.Add(order.ToString().ToUpperInvariant());
            orderBox.SelectedIndex = Array.IndexOf(ColorOrders.All, _cfg.ColorOrder);
            orderBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi || orderBox.SelectedIndex < 0) return;

                var chosen = ColorOrders.All[orderBox.SelectedIndex];
                if (chosen == _cfg.ColorOrder) return;

                _cfg.ColorOrder = chosen;
                MarkDirty();
            };
            panel.Children.Add(Labeled(Loc.T("device.order"), orderBox, Loc.T("device.order.note")));

            var apply = new Button { Content = Loc.T("device.apply"), Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(8, 5, 8, 5) };
            apply.Click += (_, _) => Restart();
            panel.Children.Add(apply);
        });

        AddTab(Loc.T("tab.layout"), "", panel =>
        {
            panel.Children.Add(IntBox(Loc.T("layout.top"), _cfg.TopCount, v => { _cfg.TopCount = v; CountChanged(); }));
            panel.Children.Add(IntBox(Loc.T("layout.bottom"), _cfg.BottomCount, v => { _cfg.BottomCount = v; CountChanged(); }));
            panel.Children.Add(IntBox(Loc.T("layout.left"), _cfg.LeftCount, v => { _cfg.LeftCount = v; CountChanged(); }));
            panel.Children.Add(IntBox(Loc.T("layout.right"), _cfg.RightCount, v => { _cfg.RightCount = v; CountChanged(); }));

            _cornerBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
            _cornerBox.Items.Add(Loc.T("layout.corner.br"));
            _cornerBox.Items.Add(Loc.T("layout.corner.bl"));
            _cornerBox.Items.Add(Loc.T("layout.corner.tl"));
            _cornerBox.Items.Add(Loc.T("layout.corner.tr"));
            _cornerBox.SelectedIndex = (int)_cfg.StartCorner;
            _cornerBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                _cfg.StartCorner = (Corner)Math.Max(0, _cornerBox.SelectedIndex);
                MarkDirty();
                _engine.RequestRelayout();
            };
            panel.Children.Add(Labeled(Loc.T("layout.corner"), _cornerBox));

            panel.Children.Add(Check(Loc.T("layout.ccw"), _cfg.CounterClockwise,
                v => { _cfg.CounterClockwise = v; _engine.RequestRelayout(); }));

            _offsetHost = new StackPanel();
            panel.Children.Add(_offsetHost);
            RebuildOffsetSlider();

            panel.Children.Add(Slider(Loc.T("layout.margin"), _cfg.EdgeMarginPercent, 0, 15, 0.1,
                v => { _cfg.EdgeMarginPercent = v; _engine.RequestRelayout(); }, help: Loc.T("layout.note")));
            panel.Children.Add(Slider(Loc.T("layout.marginV"), _cfg.EdgeMarginPercentV, 0, 15, 0.1,
                v => { _cfg.EdgeMarginPercentV = v; _engine.RequestRelayout(); }, help: Loc.T("layout.note")));
            panel.Children.Add(Slider(Loc.T("layout.depth"), _cfg.DepthPercent, 1, 25, 0.5,
                v => { _cfg.DepthPercent = v; _engine.RequestRelayout(); }, help: Loc.T("layout.note")));
            panel.Children.Add(Slider(Loc.T("layout.gap"), _cfg.BottomGapPercent, 0, 40, 0.5,
                v => { _cfg.BottomGapPercent = v; _engine.RequestRelayout(); }, help: Loc.T("layout.gap.note")));

            var totalRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            _totalText = Text("");
            _totalText.FontWeight = FontWeights.Bold;
            totalRow.Children.Add(_totalText);
            var totalHelp = HelpIcon("");
            _countNote = (TextBlock)totalHelp.ToolTip;    // firmware warning, text set in UpdateTotal
            totalRow.Children.Add(totalHelp);
            panel.Children.Add(totalRow);
            UpdateTotal();

            // belongs next to the counters it talks about, not in the status panel where it
            // read as a permanent alarm
            var overlayRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            _overlayButton = new Button
            {
                Content = Loc.T(_overlay != null && _overlay.Patch == null ? "layout.overlay.hide" : "layout.overlay.show"),
                Padding = new Thickness(8, 5, 8, 5)
            };
            _overlayButton.Click += (_, _) => ToggleOverlay();
            overlayRow.Children.Add(_overlayButton);
            overlayRow.Children.Add(HelpIcon(Loc.T("layout.overlay.note")));
            panel.Children.Add(overlayRow);
        });

        AddTab(Loc.T("tab.crop"), "", panel =>
        {
            panel.Children.Add(Note(Loc.T("crop.head")));

            // everything below the main switch follows it, the way "start minimised"
            // follows the tray checkbox
            var tuning = new List<UIElement>();
            void Tune(UIElement e) { tuning.Add(e); panel.Children.Add(e); }

            panel.Children.Add(Check(Loc.T("crop.enable"), _cfg.AdaptiveCrop, v =>
            {
                _cfg.AdaptiveCrop = v;
                foreach (var e in tuning) e.IsEnabled = v;
            }, Loc.T("crop.enable.note")));

            _cropStatus = Text("", dim: true);
            _cropStatus.Margin = new Thickness(0, 2, 0, 10);
            panel.Children.Add(_cropStatus);

            Tune(Check(Loc.T("crop.vertical"), _cfg.CropVertical,
                v => _cfg.CropVertical = v, Loc.T("crop.vertical.note")));
            Tune(Check(Loc.T("crop.horizontal"), _cfg.CropHorizontal,
                v => _cfg.CropHorizontal = v, Loc.T("crop.horizontal.note")));

            // the mapping changes without the bars having moved, so the zones have to be
            // rebuilt by hand - the detector itself has nothing new to report
            Tune(Check(Loc.T("crop.stretch"), _cfg.CropStretch,
                v => { _cfg.CropStretch = v; _engine.RequestRelayout(); }, Loc.T("crop.stretch.note")));

            Tune(Slider(Loc.T("crop.min"), _cfg.CropMinPercent, 0, 10, 0.5,
                v => _cfg.CropMinPercent = v, v => v.ToString("0.#"), Loc.T("crop.min.note")));
            Tune(Slider(Loc.T("crop.max"), _cfg.CropMaxPercent, 5, 40, 1,
                v => _cfg.CropMaxPercent = v, v => v.ToString("0"), Loc.T("crop.max.note")));
            Tune(Slider(Loc.T("crop.level"), _cfg.CropBlackLevel, 0, 48, 1,
                v => _cfg.CropBlackLevel = (int)v, v => v.ToString("0"), Loc.T("crop.level.note")));
            Tune(Slider(Loc.T("crop.overlook"), _cfg.CropOverlookPercent, 0, 10, 0.5,
                v => _cfg.CropOverlookPercent = v, v => v.ToString("0.#"), Loc.T("crop.overlook.note")));
            Tune(Slider(Loc.T("crop.hold"), _cfg.CropHoldMs / 1000.0, 0.1, 3.0, 0.05,
                v => _cfg.CropHoldMs = v * 1000.0, v => v.ToString("0.00"), Loc.T("crop.hold.note")));
            Tune(Slider(Loc.T("crop.inset"), _cfg.CropInsetPercent, 0, 3, 0.1,
                v => _cfg.CropInsetPercent = v,
                v => v <= 0 ? Loc.T("off") : v.ToString("0.0"), Loc.T("crop.inset.note")));

            foreach (var e in tuning) e.IsEnabled = _cfg.AdaptiveCrop;
        });

        // Brightness is kept apart from colour: how much light the strip makes is a
        // different question from what colour it makes, and these are the settings reached
        // for when the room is dark rather than when the wall is the wrong shade. The keys
        // keep their "color." prefix - renaming them would silently drop the matching
        // lines out of anyone's own translation file.
        AddTab(Loc.T("tab.brightness"), "", panel =>
        {
            panel.Children.Add(Slider(Loc.T("color.brightness"), _cfg.MaxBrightness, 0, 1, 0.01,
                v => _cfg.MaxBrightness = v, help: Loc.T("color.brightness.note")));

            panel.Children.Add(Slider(Loc.T("color.boost"), _cfg.Boost, 1, 5, 0.1,
                v => _cfg.Boost = v,
                v => v <= 1.0 ? Loc.T("off") : "×" + v.ToString("0.0"),
                Loc.T("color.boost.note")));

            // cubic response: the useful range is the bottom few percent, and a linear
            // slider spends nearly all its travel on values that just black the strip out
            panel.Children.Add(Slider(Loc.T("color.minluma"), Math.Pow(_cfg.MinLuma / 0.3, 1.0 / 3.0), 0, 1, 0.005,
                v => _cfg.MinLuma = Math.Pow(v, 3) * 0.3,
                v => v <= 0 ? Loc.T("off") : (Math.Pow(v, 3) * 0.3).ToString("0.0000"),
                Loc.T("color.minluma.note")));

            panel.Children.Add(Slider(Loc.T("color.shadow"), _cfg.ShadowNeutral, 0, 0.4, 0.01,
                v => _cfg.ShadowNeutral = v,
                v => v <= 0 ? Loc.T("off") : v.ToString("0.00"),
                Loc.T("color.shadow.note")));

            panel.Children.Add(Slider(Loc.T("color.backlight"), _cfg.MinBacklight, 0, 0.25, 0.005,
                v => _cfg.MinBacklight = v,
                v => v <= 0 ? Loc.T("off") : (v * 255).ToString("0"),
                Loc.T("color.backlight.note")));

            // Потолок тока тоже про то, сколько света даёт лента. Ключ остаётся с
            // префиксом power., по той же причине, что и color. выше.
            panel.Children.Add(Header(Loc.T("power.supply")));

            // the travel depends on how many LEDs there are, so it is rebuilt with the
            // count rather than only at startup - the same arrangement as the offset
            _powerHost = new StackPanel();
            panel.Children.Add(_powerHost);
            RebuildPowerSlider();
        });

        AddTab(Loc.T("tab.color"), "", panel =>
        {
            panel.Children.Add(Slider(Loc.T("color.saturation"), _cfg.Saturation, 0, 2.5, 0.05, v => _cfg.Saturation = v));

            // Шкала со знаком вокруг нейтральной гаммы 1, по логарифму: равный шаг ползунка
            // даёт равное относительное изменение. Плюс доходит до прежних 3,5, минус до 0,5.
            const double GammaUp = 3.5, GammaDown = 0.5;
            static double GammaFromPos(double v) => Math.Pow(v >= 0 ? GammaUp : 1 / GammaDown, v);
            static double PosFromGamma(double g) =>
                Math.Clamp(Math.Log(Math.Max(g, GammaDown)) / Math.Log(g >= 1 ? GammaUp : 1 / GammaDown), -1, 1);

            panel.Children.Add(Slider(Loc.T("color.gamma"), PosFromGamma(_cfg.Gamma), -1, 1, 0.01,
                v => _cfg.Gamma = GammaFromPos(v),
                v => Math.Abs(v) < 0.005 ? "0" : v.ToString("+0.00;−0.00"),
                Loc.T("color.gamma.note")));

            // При калибровке белая точка берётся из её раздела, и эти четыре ползунка не
            // читаются. Блокировку показывает прозрачность: отключённый ползунок Fluent
            // выглядит как включённый.
            if (_cfg.Calibration) panel.Children.Add(Note(Loc.T("color.calibrated")));
            var balance = new[]
            {
                Slider(Loc.T("color.temperature"), _cfg.TemperatureK, 2000, 10000, 100, v => _cfg.TemperatureK = (int)v),
                Slider(Loc.T("color.gainR"), _cfg.GainR, 0, 2, 0.01, v => _cfg.GainR = v),
                Slider(Loc.T("color.gainG"), _cfg.GainG, 0, 2, 0.01, v => _cfg.GainG = v),
                Slider(Loc.T("color.gainB"), _cfg.GainB, 0, 2, 0.01, v => _cfg.GainB = v)
            };
            foreach (var row in balance)
            {
                row.IsEnabled = !_cfg.Calibration;
                row.Opacity = _cfg.Calibration ? DisabledOpacity : 1;
                panel.Children.Add(row);
            }

            panel.Children.Add(Check(Loc.T("color.dither"), _cfg.Dithering, v => _cfg.Dithering = v,
                Loc.T("color.dither.note")));

            panel.Children.Add(Slider(Loc.T("color.rise"), _cfg.SmoothingRise, 0.02, 1, 0.01,
                v => _cfg.SmoothingRise = v, help: Loc.T("color.rise.note")));
            panel.Children.Add(Slider(Loc.T("color.fall"), _cfg.SmoothingFall, 0.02, 1, 0.01,
                v => _cfg.SmoothingFall = v, help: Loc.T("color.fall.note")));
        });

        AddTab(Loc.T("tab.calibration"), "", panel =>
        {
            panel.Children.Add(Note(Loc.T("calib.head")));

            var patchRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            _patchButton = new Button { Padding = new Thickness(8, 5, 8, 5) };
            _patchButton.Click += (_, _) => TogglePatch();
            patchRow.Children.Add(_patchButton);
            patchRow.Children.Add(HelpIcon(Loc.T("calib.patches.note")));
            panel.Children.Add(patchRow);

            // стрелки стоят перед названием цвета и не сдвигаются при его смене
            var stepRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var back = new Button { Content = "", FontFamily = (FontFamily)FindResource("Icons"), Padding = new Thickness(10, 8, 10, 8) };
            var forward = new Button { Content = "", FontFamily = (FontFamily)FindResource("Icons"), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(6, 0, 0, 0) };
            back.Click += (_, _) => StepPatch(-1);
            forward.Click += (_, _) => StepPatch(1);
            _patchText = Text("");
            _patchText.Margin = new Thickness(12, 0, 0, 0);
            _patchText.VerticalAlignment = VerticalAlignment.Center;
            stepRow.Children.Add(back);
            stepRow.Children.Add(forward);
            stepRow.Children.Add(_patchText);
            panel.Children.Add(stepRow);

            panel.Children.Add(Slider(Loc.T("calib.patches.brightness"), _patchBrightness, 0.1, 1, 0.05,
                v => { _patchBrightness = v; UpdatePatchControls(); },
                v => (v * 100).ToString("0") + " %", Loc.T("calib.patches.brightness.note")));
            UpdatePatchControls();

            var tuning = new List<UIElement>();
            void Tune(UIElement e) { tuning.Add(e); panel.Children.Add(e); }

            panel.Children.Add(Check(Loc.T("calib.enable"), _cfg.Calibration, v =>
            {
                // первое включение начинает с белого, уже подобранного в разделе «Цвет»
                if (v && _cfg.CalWhiteR >= 1 && _cfg.CalWhiteG >= 1 && _cfg.CalWhiteB >= 1)
                    _cfg.SeedCalibrationWhite();
                _cfg.Calibration = v;

                // пересборка ставит _rebuildingUi, и отметка после обработчика не сработает
                MarkDirty();
                BuildSettings();
            }, Loc.T("calib.enable.note")));

            Tune(Header(Loc.T("calib.white"), Loc.T("calib.white.note")));
            Tune(Slider(Loc.T("calib.white.r"), _cfg.CalWhiteR, 0.2, 1, 0.005, v => _cfg.CalWhiteR = v, v => v.ToString("0.000")));
            Tune(Slider(Loc.T("calib.white.g"), _cfg.CalWhiteG, 0.2, 1, 0.005, v => _cfg.CalWhiteG = v, v => v.ToString("0.000")));
            Tune(Slider(Loc.T("calib.white.b"), _cfg.CalWhiteB, 0.2, 1, 0.005, v => _cfg.CalWhiteB = v, v => v.ToString("0.000")));

            // Шкалы оттенка и насыщенности идут по восприятию, а не по доле подмешанного
            // канала: доля считается в линейном свете, а глаз видит её примерно в степени
            // 1/2,2. На линейной шкале насыщенность от 0,95 до 1 давала заметно больше, чем
            // весь остальной ход. Ползунок хранит положение, настройка получает долю.
            const double Curve = 2.2, HueMax = 0.5;
            static double HueFromPos(double v) => Math.Sign(v) * HueMax * Math.Pow(Math.Abs(v), Curve);
            static double PosFromHue(double h) => Math.Sign(h) * Math.Pow(Math.Min(1, Math.Abs(h) / HueMax), 1 / Curve);
            static double SatFromPos(double v) => 1 - Math.Pow(1 - v, Curve);
            static double PosFromSat(double k) => 1 - Math.Pow(Math.Clamp(1 - k, 0, 1), 1 / Curve);

            void Primary(string name, string plus, string minus, double hue, Action<double> setHue,
                         double sat, Action<double> setSat)
            {
                Tune(Header(Loc.T(name)));
                Tune(Slider(Loc.T("calib.hue"), PosFromHue(hue), -1, 1, 0.01, v => setHue(HueFromPos(v)),
                    v => Math.Abs(v) < 0.005 ? "0"
                        : string.Format(Loc.T(v > 0 ? plus : minus), Math.Abs(v).ToString("0.00")),
                    Loc.T("calib.hue.note")));
                Tune(Slider(Loc.T("calib.sat"), PosFromSat(sat), 0, 1, 0.01, v => setSat(SatFromPos(v)),
                    v => v.ToString("0.00"), Loc.T("calib.sat.note")));
            }

            Primary("calib.patch.red", "calib.toYellow", "calib.toMagenta",
                _cfg.CalHueR, v => _cfg.CalHueR = v, _cfg.CalSatR, v => _cfg.CalSatR = v);
            Primary("calib.patch.green", "calib.toCyan", "calib.toYellow",
                _cfg.CalHueG, v => _cfg.CalHueG = v, _cfg.CalSatG, v => _cfg.CalSatG = v);
            Primary("calib.patch.blue", "calib.toMagenta", "calib.toCyan",
                _cfg.CalHueB, v => _cfg.CalHueB = v, _cfg.CalSatB, v => _cfg.CalSatB = v);

            foreach (var e in tuning)
            {
                e.IsEnabled = _cfg.Calibration;
                e.Opacity = _cfg.Calibration ? 1 : DisabledOpacity;
            }
        });

        AddTab(Loc.T("tab.capture"), "", panel =>
        {
            _modeBox = new ComboBox { Margin = new Thickness(0, 2, 0, 4) };
            _modeBox.Items.Add(Loc.T("capture.auto"));
            _modeBox.Items.Add(Loc.T("capture.dda"));
            _modeBox.Items.Add(Loc.T("capture.wgc"));
            _modeBox.Items.Add(Loc.T("capture.gdi"));
            _modeBox.SelectedIndex = (int)_cfg.CaptureMode;
            _modeBox.SelectionChanged += (_, _) =>
            {
                if (_rebuildingUi) return;
                _cfg.CaptureMode = (CaptureMode)Math.Max(0, _modeBox.SelectedIndex);
                MarkDirty();
                _engine.RestartCapture();     // applies at once; the port is left alone
            };
            panel.Children.Add(Labeled(Loc.T("capture.method"), _modeBox, Loc.T("capture.method.note")));

            // The top of the scale is "no limit" rather than a number, and it is where the
            // slider starts out. Above about 135 fps there is nothing left to cap anyway -
            // the controller's own cycle is already the floor - and the cap costs latency,
            // because a frame arriving inside its window is dropped rather than held.
            const double fpsFree = 145;
            panel.Children.Add(Slider(Loc.T("capture.fps"), _cfg.MaxFps <= 0 ? fpsFree : _cfg.MaxFps,
                10, fpsFree, 1,
                v => _cfg.MaxFps = v >= fpsFree ? 0 : (int)v,
                v => v >= fpsFree ? Loc.T("capture.fps.free") : v.ToString("0"),
                Loc.T("capture.fps.note")));

            // Один ползунок на две противоположные вещи, ноль посередине: включить обе
            // сразу нельзя, вторая отменяла бы первую. Шкала целая, в процентах: при
            // дробном шаге ноль не попадается ровно, и выключить настройку нечем.
            panel.Children.Add(Slider(Loc.T("capture.sharpness"), _cfg.Sharpness,
                -FrameFilter.MaxPercent, FrameFilter.MaxPercent, 1,
                v => _cfg.Sharpness = (int)Math.Round(v),
                DescribeSharpness,
                Loc.T("capture.sharpness.note")));

            panel.Children.Add(Check(Loc.T("capture.onchange"), _cfg.SendOnlyOnChange, v => _cfg.SendOnlyOnChange = v,
                Loc.T("capture.onchange.note")));

            // Takes effect on the next output tick without restarting the engine, so no
            // port reopen and no bootloader pause for a checkbox.
            panel.Children.Add(Check(Loc.T("capture.publish"), _cfg.PublishFrames, v => _cfg.PublishFrames = v,
                Loc.T("capture.publish.note")));

            // The keys keep their "main." prefix from when these lived in the Main section:
            // renaming them would drop the matching lines out of anyone's own translation.
            panel.Children.Add(Header(Loc.T("capture.stats")));

            // detail follows the block it belongs to, the way "start minimised" follows
            // the tray checkbox
            CheckBox detailed = null!;
            CheckBox placed = null!;
            panel.Children.Add(Check(Loc.T("main.stats"), _cfg.ShowStats, v =>
            {
                _cfg.ShowStats = v;
                detailed.IsEnabled = v;
                placed.IsEnabled = v;
                if (!v) detailed.IsChecked = false;
            }, Loc.T("main.stats.note")));

            panel.Children.Add(Check(Loc.T("main.stats.place"), _cfg.StatsUnderPreview, v =>
            {
                _cfg.StatsUnderPreview = v;
                PlaceStats();
            }, Loc.T("main.stats.place.note"), out placed));
            placed.IsEnabled = _cfg.ShowStats;

            panel.Children.Add(Check(Loc.T("main.stats.detailed"), _cfg.DetailedStats,
                v => _cfg.DetailedStats = v, Loc.T("main.stats.detailed.note"), out detailed));
            detailed.IsEnabled = _cfg.ShowStats;
        });

        // страница «Захват» только что добавлена; статистика показывается под ней
        _capturePage = _pages[^1];

        AddTab(Loc.T("tab.power"), "", panel =>
        {
            var head = Text(Loc.T("power.head"));
            head.FontWeight = FontWeights.Bold;
            head.Margin = new Thickness(0, 0, 0, 6);
            panel.Children.Add(head);

            panel.Children.Add(Check(Loc.T("power.exit"), _cfg.OffOnExit, v => _cfg.OffOnExit = v));
            panel.Children.Add(Check(Loc.T("power.display"), _cfg.OffOnDisplayOff, v => _cfg.OffOnDisplayOff = v));
            panel.Children.Add(Check(Loc.T("power.lock"), _cfg.OffOnLock, v => _cfg.OffOnLock = v));
            panel.Children.Add(Check(Loc.T("power.suspend"), _cfg.OffOnSuspend, v => _cfg.OffOnSuspend = v));
        });

        AddTab(Loc.T("tab.about"), "", panel =>
        {
            var head = Text(Loc.T("about.head"));
            head.FontWeight = FontWeights.Bold;
            head.Margin = new Thickness(0, 0, 0, 2);
            panel.Children.Add(head);

            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var verText = Text(string.Format(Loc.T("about.version"),
                $"{ver?.Major ?? 1}.{ver?.Minor ?? 0}.{ver?.Build ?? 0}"), dim: true);
            verText.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(verText);

            panel.Children.Add(Note(Loc.T("about.text")));
            panel.Children.Add(Note(Loc.T("about.text2")));

            panel.Children.Add(Check(Loc.T("about.updates"), _cfg.CheckUpdates,
                v => _cfg.CheckUpdates = v));

            panel.Children.Add(LinkLine(Loc.T("about.repo"),
                "https://github.com/Wa1den/Rimlight"));
            panel.Children.Add(LinkLine(Loc.T("about.firmware"),
                "https://github.com/AlexGyver/Arduino_Ambilight"));
            panel.Children.Add(LinkLine(Loc.T("about.firmware.awa"),
                "https://github.com/awawa-dev/HyperSerialPico"));
        });

        _rebuildingUi = false;
        Nav.SelectedIndex = Math.Min(selected, Nav.Items.Count - 1);
        ApplyPreviewLayout();    // rebuild paths include Cancel and Import, which may flip it

        // та же причина: фон мог смениться отменой, импортом или сбросом
        ApplyBackdrop();
    }

    /// <summary>Each half of the scale says which of the two is running and how far.</summary>
    static string DescribeSharpness(double v) =>
        v <= -1 ? string.Format(Loc.T("capture.blur"), (int)Math.Round(-v)) :
        v >= 1 ? string.Format(Loc.T("capture.sharp"), (int)Math.Round(v)) :
        Loc.T("off");

    /// <summary>
    /// What the detector currently sees, live. Without it the settings are guesswork: the
    /// numbers only mean something against the material actually on screen, and the strip
    /// alone does not say whether a bar was found or merely suspected.
    /// </summary>
    void UpdateCropStatus()
    {
        if (_cropStatus == null) return;

        if (!_cfg.AdaptiveCrop)
        {
            _cropStatus.Text = Loc.T("crop.status.off");
            return;
        }

        var r = _engine.Crop;
        bool v = r.Y0 > 0.001, h = r.X0 > 0.001;

        // whole sentences per case rather than one assembled from pieces: word order is
        // not the same in every language, and a translator cannot change it in a join
        _cropStatus.Text =
            v && h ? string.Format(Loc.T("crop.status.both"), r.Y0 * 100, r.X0 * 100) :
            v ? string.Format(Loc.T("crop.status.v"), r.Y0 * 100) :
            h ? string.Format(Loc.T("crop.status.h"), r.X0 * 100) :
            Loc.T("crop.status.none");
    }

    void CountChanged()
    {
        UpdateTotal();
        _relayoutDebounce.Stop();
        _relayoutDebounce.Start();
    }

    void UpdateTotal()
    {
        if (_totalText == null) return;
        _totalText.Text = string.Format(Loc.T("layout.total"), _cfg.TotalLeds);
        if (_countNote != null) _countNote.Text = string.Format(Loc.T("warn.count"), _cfg.TotalLeds);
        RebuildOffsetSlider();
        RebuildPowerSlider();
    }

    /// <summary>
    /// The ceiling is set in amperes, and how many amperes the strip can possibly draw is
    /// the LED count times what one LED costs - so the whole travel of the slider moves
    /// when the count does, and the top of it means "no ceiling" only because past that
    /// figure there is nothing left to limit.
    /// </summary>
    void RebuildPowerSlider()
    {
        if (_powerHost == null) return;

        double full = Math.Max(0.6, Math.Ceiling(_cfg.FullWhiteAmps * 10) / 10.0);
        double value = _cfg.PowerLimitAmps <= 0 ? full : Math.Clamp(_cfg.PowerLimitAmps, 0.5, full);

        _powerHost.Children.Clear();
        _powerHost.Children.Add(Slider(Loc.T("color.power"), value, 0.5, full, 0.1,
            v => _cfg.PowerLimitAmps = v >= full ? 0 : v,
            v => v >= full
                ? Loc.T("off")
                : string.Format(Loc.T("color.power.value"), v, full),
            string.Format(Loc.T("color.power.note"), _cfg.TotalLeds, _cfg.FullWhiteAmps)));
    }

    /// <summary>
    /// A start corner alone cannot say where the first LED physically sits - heading up
    /// from a corner puts it on the side, heading sideways puts it on the bottom. The
    /// offset covers both, and applies live so it can be dialled in against the strip.
    /// </summary>
    void RebuildOffsetSlider()
    {
        if (_offsetHost == null) return;

        int n = Math.Max(1, _cfg.TotalLeds);
        _cfg.IndexOffset = Math.Clamp(_cfg.IndexOffset, -n, n);

        _offsetHost.Children.Clear();
        _offsetHost.Children.Add(Slider(Loc.T("layout.offset"), _cfg.IndexOffset, -n, n, 1,
            v => { _cfg.IndexOffset = (int)v; _engine.RequestRelayout(); }));
    }

    bool _fillingPorts;

    /// <summary>
    /// Refills the port list with the ports whose board fits the protocol in use. The one in
    /// the settings stays selected if it is among them; a port that is not is left alone
    /// rather than swapped for another - quietly moving to a different port is how frames end
    /// up in a device that has nothing to do with the strip.
    /// </summary>
    void FillPorts()
    {
        if (_portBox == null) return;

        _fillingPorts = true;
        try
        {
            var ports = SerialDevices.For(_cfg.Protocol);
            _portBox.Items.Clear();

            if (ports.Count == 0)
            {
                _portBox.Items.Add(new ComboBoxItem { Content = Loc.T("device.port.none"), IsEnabled = false });
                _portBox.SelectedIndex = 0;
                return;
            }

            foreach (var p in ports) _portBox.Items.Add(p);
            _portBox.SelectedIndex = ports.FindIndex(p => string.Equals(p, _cfg.PortName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _fillingPorts = false;
        }
    }

    /// <summary>
    /// Changes the controller: puts away the layout, brightness, colour and port of the
    /// protocol being left, brings back those of the new one, and reconnects at once. Waiting
    /// for the reconnect button would leave the old board lit with the new board's settings
    /// until it was pressed.
    ///
    /// The port of a profile can belong to a board that is no longer there, or - the first
    /// time a protocol is used - to the other protocol's board. Here, and only here, it is
    /// moved to the first fitting board present: the user has just asked for a change of
    /// controller, which is what makes the move safe.
    /// </summary>
    void SwitchProtocol(DeviceProtocol next)
    {
        if (next == _cfg.Protocol) return;

        _cfg.SwitchProtocol(next);

        var ports = SerialDevices.For(next);
        if (ports.Count > 0 && !ports.Exists(p => string.Equals(p, _cfg.PortName, StringComparison.OrdinalIgnoreCase)))
            _cfg.PortName = ports[0];

        BuildSettings();
        MarkDirty();
        Restart();
    }

    void Restart()
    {
        if (_monitorBox.SelectedIndex >= 0 && _monitorBox.SelectedIndex < _monitors.Count)
        {
            // модель из EDID - основной признак, имя устройства только различает
            // два одинаковых экрана
            var chosen = _monitors[_monitorBox.SelectedIndex];
            _cfg.MonitorDeviceName = chosen.DeviceName;
            _cfg.MonitorModel = chosen.Model;
        }

        // Порт не читается из списка: там может стоять «нет подходящих устройств», и эта
        // строка ушла бы в настройки именем порта. Список сам пишет выбор в _cfg.

        // Ручной стоп переживает смену порта и экрана: выбор запоминается, а движок ждёт
        // нажатия «Старт».
        if (!_outputWanted) return;

        _engine.Start(_cfg);
        RebuildPreview();
    }

    /// <summary>The numbered map; it replaces a test colour in the same window.</summary>
    void ToggleOverlay()
    {
        if (_overlay != null && _overlay.Patch == null) { _overlay.Close(); return; }   // Closed tidies up
        ShowOverlay(null);
    }

    void TogglePatch()
    {
        if (_overlay?.Patch != null) { _overlay.Close(); return; }
        ShowOverlay(Patches[_patchIndex].color);
    }

    void StepPatch(int step)
    {
        _patchIndex = (_patchIndex + step + Patches.Length) % Patches.Length;
        if (_overlay?.Patch != null) _overlay.SetPatch(Patches[_patchIndex].color);
        UpdatePatchControls();
    }

    void UpdatePatchControls()
    {
        _engine.PatchDim = _overlay?.Patch != null ? _patchBrightness : 1.0;

        if (_overlayButton != null)
            _overlayButton.Content = Loc.T(_overlay != null && _overlay.Patch == null
                ? "layout.overlay.hide" : "layout.overlay.show");
        if (_patchButton != null)
            _patchButton.Content = Loc.T(_overlay?.Patch != null ? "calib.patches.hide" : "calib.patches.show");
        if (_patchText != null)
        {
            var (key, c) = Patches[_patchIndex];
            _patchText.Text = string.Format(Loc.T("calib.patch.value"), Loc.T(key), c.R, c.G, c.B);
        }
    }

    void ShowOverlay(Color? patch)
    {
        if (_overlay != null)
        {
            _overlay.SetPatch(patch);
            UpdatePatchControls();
            return;
        }

        var monitor = _engine.Monitor;
        if (monitor == null) return;

        // No special mode is needed: the overlay sits on the monitor being captured, so its
        // white cells land in the very zones being sampled and reach the strip through the
        // normal path. That also makes the check worth more - it proves the geometry and
        // the whole pipeline, not just the numbering.
        _overlay = new LayoutOverlay(monitor);
        _overlay.Closed += (_, _) =>
        {
            _overlay = null;
            _overlayLayoutVersion = -1;
            UpdatePatchControls();
        };

        _overlay.Show();
        _overlay.SetZones(_engine.Zones);
        _overlay.SetPatch(patch);
        _overlayLayoutVersion = _engine.LayoutVersion;
        UpdatePatchControls();
    }

    /// <summary>
    /// Compared against the last applied copy rather than latched, so putting a slider
    /// back where it was takes the bar away again instead of leaving the user with a
    /// change they cannot find.
    /// </summary>
    void MarkDirty()
    {
        if (_rebuildingUi) return;
        _dirty = !_cfg.SameSettingsAs(_saved);
    }

    /// <summary>
    /// Writes the autostart flag to the Run entry on Apply, and only when it differs from what
    /// is there. Unticking removes the entry whichever copy it points to; ticking writes this
    /// copy's path.
    ///
    /// Cancel and Defaults used to write the entry on the spot, unconditionally, which moved
    /// autostart onto whichever copy the button was pressed in - a build being tried out took
    /// it over through Cancel alone.
    /// </summary>
    void SyncAutostart()
    {
        if (_cfg.Autostart != Autostart.IsEnabled()) Autostart.Set(_cfg.Autostart);
        _refreshAutostart?.Invoke();
    }

    void ApplyChanges()
    {
        SyncAutostart();
        _cfg.Save();
        _saved = _cfg.Clone();
        _dirty = false;
        Say(Loc.T("bar.applied"), StatusHoldMs);
    }

    void CancelChanges()
    {
        // Смена протокола переподключает сразу, поэтому и её отмена должна переподключить
        // обратно - иначе лента осталась бы на плате, которую только что отменили.
        bool protocolBack = _cfg.Protocol != _saved.Protocol;

        _cfg.CopyFrom(_saved);
        _dirty = false;

        Loc.Configure(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(RimlightConfig.Path)!, "lang"));
        Loc.Load(_cfg.Language);
        ProbeLog.Configure(RimlightConfig.LogPath, _cfg.WriteLog);

        BuildSettings();      // restores the open section itself

        if (protocolBack)
        {
            Restart();
        }
        else
        {
            _engine.RequestRelayout();
            _engine.RestartCapture();
        }

        // после BuildSettings: перестроение страницы заново назначает подписи, но не
        // трогает полосу внизу
        Say(Loc.T("bar.cancelled"), StatusHoldMs);
    }

    // ---- import / export ----------------------------------------------------

    /// <summary>A caption followed by a clickable address.</summary>
    TextBlock LinkLine(string caption, string url)
    {
        var t = Text("", dim: true);
        t.Margin = new Thickness(0, 6, 0, 0);
        t.Inlines.Add(caption + " ");

        var link = new System.Windows.Documents.Hyperlink(
            new System.Windows.Documents.Run(url));
        StyleLink(link);
        link.Click += (_, _) => OpenUrl(url);
        t.Inlines.Add(link);
        return t;
    }

    internal static void OpenUrl(string url)
    {
        try
        {
            // UseShellExecute hands it to the default browser; without it .NET tries to
            // execute the address as a program
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ProbeLog.Log("ссылка", "не удалось открыть " + url + ": " + ex.Message);
        }
    }

    static void ShowInFolder(string path)
    {
        try
        {
            // /select opens the folder with the file itself highlighted; without it a file
            // that does not exist yet - a log nobody switched on - would open nothing
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = System.IO.File.Exists(path)
                    ? $"/select,\"{path}\""
                    : $"\"{System.IO.Path.GetDirectoryName(path)}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ProbeLog.Log("настройки", "не удалось открыть папку: " + ex.Message);
        }
    }

    void ExportConfig()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = Loc.T("dialog.filter"),
            FileName = "ambilight-config.json"
        };
        if (dlg.ShowDialog() != true) return;

        try { _cfg.SaveTo(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(Loc.T("dialog.saveFail") + ex.Message); }
    }

    void ImportConfig()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("dialog.filter") };
        if (dlg.ShowDialog() != true) return;

        try
        {
            // copy onto the existing instance - the engine holds this very object
            _cfg.CopyFrom(RimlightConfig.LoadFrom(dlg.FileName));

            // автозапуск принадлежит этой машине и этой копии, а не файлу настроек
            _cfg.Autostart = Autostart.IsEnabled();
            _cfg.Save();
            _saved = _cfg.Clone();

            Loc.Configure(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(RimlightConfig.Path)!, "lang"));
        Loc.Load(_cfg.Language);
            ProbeLog.Configure(RimlightConfig.LogPath, _cfg.WriteLog);
            BuildSettings();
            Restart();

            MessageBox.Show(Loc.T("dialog.loaded"));
        }
        catch (Exception ex) { MessageBox.Show(Loc.T("dialog.loadFail") + ex.Message); }
    }

    /// <summary>
    /// Applied live like any other edit rather than written straight to disk: a reset is a
    /// large change to look at, and the Cancel button has to be able to take it back.
    /// </summary>
    void ResetConfig()
    {
        if (MessageBox.Show(Loc.T("dialog.reset"), Loc.T("main.reset"),
                            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _cfg.ResetToDefaults();

        ProbeLog.Configure(RimlightConfig.LogPath, _cfg.WriteLog);

        BuildSettings();
        ApplyPreviewLayout();
        MarkDirty();

        // the zones themselves are untouched, but the crop settings above them are not
        _engine.RequestRelayout();
    }

    // ---- updates ------------------------------------------------------------

    Release? _release;

    /// <summary>Why the last install did not take, shown again when the window is reopened.</summary>
    string? _updateError;

    static Version CurrentVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    /// <summary>
    /// Says once, on the way in, that a newer release exists. Silent otherwise - including
    /// when the check itself failed, which is not news the user asked for.
    ///
    /// Started from the dispatcher and never configured away from it, so the continuation
    /// after the request comes back on the UI thread and can touch the window directly.
    /// </summary>
    async System.Threading.Tasks.Task AnnounceUpdateAsync()
    {
        var found = await UpdateCheck.FindNewerAsync(CurrentVersion);
        if (found == null) return;

        _release = found;
        string text = string.Format(Loc.T("update.available"), found.Version.ToString(3));
        ProbeLog.Log(Loc.P("обновление", "update"), text);

        // With the tray in use the window may not be on screen at all, so the notice also
        // has to leave the window. The card is shown either way: a toast that was missed
        // leaves nothing behind, and the card is what the user comes back to.
        if (_cfg.MinimizeToTray && _tray != null)
        {
            _tray.BalloonTipClicked -= OnUpdateBalloonClicked;
            _tray.BalloonTipClicked += OnUpdateBalloonClicked;
            _tray.ShowBalloonTip(10000, "Rimlight", text, System.Windows.Forms.ToolTipIcon.Info);
        }

        ShowUpdateCard(text);
        UpdateButton.Content = Loc.T("update.details");

        // the button's own font is the icon set, which has no letters in it - the popup
        // inherits that font unless it is told otherwise, the same trap as HelpIcon
        UpdateClose.ToolTip = new TextBlock
        {
            Text = Loc.T("update.hide"),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12
        };
        UpdateCard.Visibility = Visibility.Visible;
    }

    void ShowUpdateCard(string text, bool warn = false)
    {
        UpdateText.Text = text;
        UpdateText.Foreground = Res(warn ? "Warn" : "Fg");
    }

    void OnUpdateBalloonClicked(object? sender, EventArgs e)
    {
        RestoreFromTray();
        OpenUpdateWindow();
    }

    /// <summary>The notes and the install button; the install itself runs from here.</summary>
    async void OpenUpdateWindow()
    {
        if (_release == null || OwnedWindows.Count > 0) return;

        var window = new UpdateWindow(this, _release, CurrentVersion, _updateError);
        if (window.ShowDialog() == true) await InstallUpdateAsync(_release);
    }

    /// <summary>
    /// Swaps the downloaded file in and hands over to the new copy. The settings are saved
    /// and the port is closed first, because the new copy reads the one and opens the other
    /// on its way up. If the new copy does not report in, the old file is back in place by
    /// the time HandOffAsync returns, and this copy simply starts its output again.
    /// </summary>
    async System.Threading.Tasks.Task InstallUpdateAsync(Release release)
    {
        string version = release.Version.ToString(3);

        string? error = Updater.Swap();
        if (error == null)
        {
            ShowUpdateCard(string.Format(Loc.T("update.restarting"), version));
            UpdateButton.IsEnabled = false;
            UpdateClose.IsEnabled = false;

            ProbeLog.Log(Loc.P("обновление", "update"),
                Loc.P($"переход на {version}", $"moving to {version}"));
            SaveOnExit();
            _overlay?.Close();
            _engine.Stop();

            bool minimized = !IsVisible || WindowState == WindowState.Minimized;
            error = await Updater.HandOffAsync(minimized);
            if (error == null)
            {
                // без этого значок висит в трее, пока над ним не проведут мышью
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
                Environment.Exit(0);
                return;
            }

            UpdateButton.IsEnabled = true;
            UpdateClose.IsEnabled = true;
            Restart();
            ApplyPowerState(_power.State);
            error = string.Format(Loc.T("update.failed.start"), version, error);
        }

        _updateError = error;
        ShowUpdateCard(error, warn: true);
        UpdateCard.Visibility = Visibility.Visible;
    }

    // ---- preview ------------------------------------------------------------

    void RebuildPreview()
    {
        PreviewCanvas.Children.Clear();
        _previewShapes.Clear();
        _previewLabels.Clear();

        // первым ребёнком, чтобы кольцо зон рисовалось поверх кадра
        _screenImage = new Image { Stretch = Stretch.Fill };
        PreviewCanvas.Children.Add(_screenImage);

        // a soft theme-coloured outline keeps the grid readable while the cells are dark;
        // the first LED is rung in the accent colour instead of shouting in white
        var accent = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? Brushes.White;

        var zones = _engine.Zones;
        for (int i = 0; i < zones.Length; i++)
        {
            bool first = i == 0;
            var r = new Rectangle
            {
                Fill = Brushes.Black,
                RadiusX = 3,
                RadiusY = 3,
                Stroke = first ? accent : Res("CellStroke"),
                StrokeThickness = first ? 2 : 1
            };
            PreviewCanvas.Children.Add(r);
            _previewShapes.Add(r);
        }

        // numbers every ten, plus the first: enough to read direction at a glance
        for (int i = 0; i < zones.Length; i++)
        {
            if (i != 0 && (i + 1) % 10 != 0) continue;
            var chip = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(5, 1, 5, 1),
                Tag = i,
                Child = new TextBlock
                {
                    Text = (i + 1).ToString(),
                    FontSize = 10,
                    Foreground = Brushes.White
                }
            };
            PreviewCanvas.Children.Add(chip);
            _previewLabels.Add(chip);
        }

        _previewColors = new byte[zones.Length * 3];
        LayoutPreview();
    }

    /// <summary>Thickness of the preview bands, in pixels, independent of window size.</summary>
    const double PreviewBandPx = 46;

    /// <summary>
    /// Whole pixels for a shape whose outline is one pixel wide.
    ///
    /// A one-pixel stroke is centred on the edge, so at a fractional position it covers
    /// half of each neighbouring row and is drawn as two grey rows instead of one line.
    /// </summary>
    static double Crisp(double v) => Math.Max(1, Math.Round(v));

    /// <summary>Puts a shape on whole pixels, its outline half a pixel inside them.</summary>
    static void Snap(UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, Math.Round(x) + 0.5);
        Canvas.SetTop(e, Math.Round(y) + 0.5);
    }

    void LayoutPreview()
    {
        double cw = PreviewCanvas.ActualWidth, ch = PreviewCanvas.ActualHeight;
        if (cw < 10 || ch < 10) return;

        // One fixed thickness for all four sides. On the real screen the depth is the same
        // number of pixels all round, so deriving it from each stretched axis made the side
        // bands look thicker or thinner than the top ones. Tying it to the canvas size did
        // not help either: the bands then grew with the window, which just looked wrong -
        // the preview shows strip order and colour, not the sampling depth to scale.
        const double band = PreviewBandPx;

        // во весь холст, а не внутрь кольца: тогда точка кадра лежит ровно под той зоной,
        // которая с неё читает
        if (_screenImage != null)
        {
            Canvas.SetLeft(_screenImage, 0);
            Canvas.SetTop(_screenImage, 0);
            _screenImage.Width = cw;
            _screenImage.Height = ch;
        }

        // Радиус берётся у карточки, в которой холст лежит: одно число на оба, и скругление
        // не разъедется, если карточку когда-нибудь перерисуют. CornerRadius бордюра сам по
        // себе детей не режет, поэтому холсту задаётся Clip.
        double radius = PreviewCanvas.Parent is Border card ? card.CornerRadius.TopLeft : 0;
        PreviewCanvas.Clip = new RectangleGeometry(new Rect(0, 0, cw, ch), radius, radius);

        var zones = _engine.Zones;
        for (int i = 0; i < _previewShapes.Count && i < zones.Length; i++)
        {
            var z = zones[i];
            var r = _previewShapes[i];

            if (z.Side is Side.Top or Side.Bottom)
            {
                r.Width = Crisp(Math.Max(2, (z.X1 - z.X0) * cw - 2));
                r.Height = band;
                Snap(r, z.X0 * cw, z.Side == Side.Top ? 0 : ch - band);
            }
            else
            {
                r.Width = band;
                r.Height = Crisp(Math.Max(2, (z.Y1 - z.Y0) * ch - 2));
                Snap(r, z.Side == Side.Left ? 0 : cw - band, z.Y0 * ch);
            }
        }

        foreach (var t in _previewLabels)
        {
            int i = (int)t.Tag;
            if (i >= zones.Length) continue;
            var z = zones[i];
            var r = _previewShapes[i];

            double cx = Canvas.GetLeft(r) + r.Width / 2;
            double cy = Canvas.GetTop(r) + r.Height / 2;

            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(t, Math.Clamp(cx - t.DesiredSize.Width / 2, 0, Math.Max(0, cw - t.DesiredSize.Width)));
            Canvas.SetTop(t, Math.Clamp(cy - t.DesiredSize.Height / 2, 0, Math.Max(0, ch - t.DesiredSize.Height)));
        }
    }

    /// <summary>
    /// Preview-only brightening. Strip and monitor are different media: a value of 30 is
    /// plainly visible on a WS2812 in a dim room and nearly black on screen.
    /// </summary>
    static byte Boost(byte v) => (byte)Math.Clamp(Math.Pow(v / 255.0, 0.55) * 255.0, 0, 255);

    void RefreshUi()
    {
        if (_engine.LayoutVersion != _previewLayoutVersion)
        {
            _previewLayoutVersion = _engine.LayoutVersion;
            RebuildPreview();
        }

        if (_overlay != null && _engine.LayoutVersion != _overlayLayoutVersion)
        {
            _overlayLayoutVersion = _engine.LayoutVersion;
            _overlay.SetZones(_engine.Zones);
        }

        LayoutPreview();
        UpdateScreenPreview();

        if (_previewColors.Length > 0)
        {
            _engine.CopyPreview(_previewColors);
            for (int i = 0; i < _previewShapes.Count; i++)
            {
                int o = i * 3;
                if (o + 2 >= _previewColors.Length) break;
                var c = _cfg.PreviewBoost
                    ? Color.FromRgb(Boost(_previewColors[o]), Boost(_previewColors[o + 1]), Boost(_previewColors[o + 2]))
                    : Color.FromRgb(_previewColors[o], _previewColors[o + 1], _previewColors[o + 2]);
                if (_previewShapes[i].Fill is SolidColorBrush sb && sb.Color == c) continue;
                _previewShapes[i].Fill = new SolidColorBrush(c);
            }
        }

        var cap = _engine.Capture;

        // rolls the 100 ms rate buckets. Without this every frame lands in one bucket and
        // the "per 5 s" figure becomes a running total - it read 1000 fps and climbing.
        cap?.Metrics.Tick();

        // без счётчика переключений: он переехал в строку метода, чтобы обе помещались
        string capLine = cap == null ? Loc.T("stats.notrunning") : cap.SourceShare();
        string activeNow = cap?.ActiveSource ?? "-";
        if (_cfg.CaptureMode == CaptureMode.Auto) activeNow += $" ({Loc.T("capture.autoSuffix")})";
        var snap = cap?.Metrics.Snapshot();

        _statLabels[0].Text = Loc.T("stats.monitor") + ":";
        _statLabels[1].Text = Loc.T("stats.method") + ":";
        _statLabels[2].Text = Loc.T("stats.capture") + ":";
        _statLabels[3].Text = Loc.T("stats.output") + ":";
        _statLabels[4].Text = Loc.T("stats.port") + ":";
        // everything past the port row is diagnostic. The rows are Auto height, so
        // collapsing the text collapses the row with it.
        var detail = _cfg.DetailedStats ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 5; i < _statLabels.Length; i++)
        {
            _statLabels[i].Visibility = detail;
            _statValues[i].Visibility = detail;
        }

        if (_cfg.DetailedStats)
        {
            _statLabels[5].Text = Loc.T("stats.latency") + ":";
            _statLabels[6].Text = Loc.T("stats.dropped") + ":";
            _statLabels[7].Text = Loc.T("stats.stages") + ":";
            _statLabels[8].Text = Loc.T("stats.sources") + ":";
            _statLabels[9].Text = Loc.T("stats.current") + ":";
        }

        string ms = Loc.T("stats.ms");

        _statValues[0].Text = $"{_engine.Monitor?.DisplayName ?? "?"}; {_engine.Monitor?.Width}x{_engine.Monitor?.Height}";
        // счётчик переключений стоит здесь, а не в строке источников: вместе с долями
        // он в одну строку не помещался
        _statValues[1].Text = cap == null ? activeNow
            : $"{activeNow}; {Loc.T("stats.switches")} {cap.Switches}";
        _statValues[2].Text = $"{(snap?.FpsAvg5s ?? 0):F1} fps; p50 {(snap?.P50Ms ?? 0):F1}; p99 {(snap?.P99Ms ?? 0):F1} {ms}";
        _statValues[3].Text = $"{_engine.OutputFps:F1} fps; {Loc.T("stats.sent")} {_engine.FramesSent}; {Loc.T("stats.skipped")} {_engine.FramesSkipped}";
        _statValues[4].Text = $"{_engine.DeviceStatus}; {Loc.T("stats.reconnects")} {_engine.Reconnects}";
        // end to end: from the moment the compositor put the picture on screen to the
        // moment its colours went out of the port
        if (_cfg.DetailedStats)
        {
            _statValues[5].Text = $"{_engine.FrameAgeMs:F1}" +
                                  $"; p99 {_engine.FrameAgeP99Ms:F1}" +
                                  $"; {Loc.T("stats.worst")} {_engine.FrameAgeMaxMs:F1} {ms}";
            _statValues[6].Text = $"{Loc.T("stats.drop.queue")} {_engine.FramesQueueFull}" +
                                  $"; {Loc.T("stats.drop.rate")} {_engine.FramesTooSoon}";
            _statValues[7].Text = $"{Loc.T("stats.stage.grab")} {_engine.StageGrabMs:F1}" +
                                  $"; {Loc.T("stats.stage.reduce")} {_engine.StageReduceMs:F1}" +
                                  $"; {Loc.T("stats.stage.relay")} {_engine.StageRelayMs:F1}" +
                                  $"; {Loc.T("stats.stage.out")} {_engine.StageOutMs:F1}";
            _statValues[8].Text = capLine;

            // against the ceiling in the same line, because the only question this answers
            // is whether the ceiling is doing anything
            double amps = _cfg.TotalLeds * (RimlightConfig.AmpsPerLedIdle +
                                            RimlightConfig.AmpsPerLedWhite * _engine.MeanDuty);
            _statValues[9].Text = _cfg.PowerLimitAmps > 0
                ? string.Format(Loc.T("stats.current.limited"), amps, _cfg.FullWhiteAmps, _cfg.PowerLimitAmps)
                : string.Format(Loc.T("stats.current.free"), amps, _cfg.FullWhiteAmps);
        }

        // обе галки применяются живо, поэтому видимость обеих карточек ставится каждый тик
        StatsCard.Visibility = _cfg.ShowStats && _cfg.StatsUnderPreview
            ? Visibility.Visible : Visibility.Collapsed;
        StatsHost.Visibility = _cfg.ShowStats && !_cfg.StatsUnderPreview
                               && ReferenceEquals(PageHost.Content, _capturePage)
            ? Visibility.Visible : Visibility.Collapsed;

        UpdateCropStatus();

        // Остановленный вывод показывается прежде ошибки порта: лента погашена нажатием
        // кнопки, и порт в этот момент ни при чём.
        if (!_outputWanted) SayFromTick(string.Format(Loc.T("bar.paused"), Loc.T("bar.byhand")));
        // Экран, с которого шёл захват, исчез. Без этой ветки строка сообщала об идущем
        // выводе, которого нет.
        else if (!_engine.IsRunning) SayFromTick(Loc.T("warn.screen"), warn: true);
        else if (_engine.IsPaused) SayFromTick(string.Format(Loc.T("bar.paused"), _engine.PauseReason));
        else if (_engine.DeviceHasError) SayFromTick(Loc.T("warn.port"), warn: true);
        else SayFromTick(string.Format(Loc.T("bar.running"), Rate(ShownRate())));

        DirtyBar.Visibility = _dirty ? Visibility.Visible : Visibility.Collapsed;
        DirtyText.Text = Loc.T("unsaved");
        ApplyButton.Content = Loc.T("apply");
        CancelButton.Content = Loc.T("cancel");

        // Подпись по намерению, а не по состоянию движка: когда лента погашена по событию
        // питания, кнопка остаётся «Стоп», и нажатие останавливает вывод совсем.
        OutputButton.Content = Loc.T(_outputWanted ? "bar.stop" : "bar.start");
    }

    // ---- small control helpers ---------------------------------------------

    /// <summary>
    /// Window.Resources only searches the window's own dictionary, so the brushes declared
    /// in App.xaml come back null through the indexer and text falls back to system black
    /// on our dark panels. FindResource walks up to the application.
    /// </summary>
    Brush Res(string key) => (Brush)FindResource(key);

    TextBlock Text(string text, bool dim = false, double size = 14) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Res(dim ? "FgDim" : "Fg"),
        TextWrapping = TextWrapping.Wrap
    };

    /// <summary>Settings that are switched off by another one; see the colour section.</summary>
    const double DisabledOpacity = 0.45;

    TextBlock Note(string text)
    {
        var t = Text(text, dim: true);
        t.Margin = new Thickness(0, 0, 0, 8);
        return t;
    }

    /// <summary>
    /// A group heading, which may itself carry the explanation for the group: what an export
    /// file contains belongs to no single button.
    /// </summary>
    UIElement Header(string text, string? help = null)
    {
        var caption = Text(text);
        caption.FontWeight = FontWeights.SemiBold;
        caption.VerticalAlignment = VerticalAlignment.Center;

        FrameworkElement header = caption;
        if (help != null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(caption);
            row.Children.Add(HelpIcon(help));
            header = row;
        }

        header.Margin = new Thickness(0, 16, 0, 6);
        return header;
    }

    /// <summary>A file path that opens its folder with the file selected.</summary>
    TextBlock PathLink(string path)
    {
        var t = Text("", dim: true);
        t.Margin = new Thickness(0, 4, 0, 0);

        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(path));
        StyleLink(link);
        link.Click += (_, _) => ShowInFolder(path);
        t.Inlines.Add(link);
        return t;
    }

    /// <summary>
    /// The stock WPF hyperlink is web-blue with a red hover, both hardcoded in its default
    /// style and neither readable on the dark theme. A local foreground wins over the
    /// style triggers, so links stay in the theme's accent text colour.
    /// </summary>
    static void StyleLink(System.Windows.Documents.Hyperlink link) =>
        link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty,
            "AccentTextFillColorPrimaryBrush");

    /// <summary>A question-mark glyph revealing the explanation on hover.</summary>
    TextBlock HelpIcon(string text)
    {
        var icon = new TextBlock
        {
            Text = "",
            FontFamily = (FontFamily)FindResource("Icons"),
            FontSize = 12,
            Foreground = Res("FgDim"),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Help,
            // the popup inherits the icon font, which has no letters - be explicit
            ToolTip = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12
            }
        };
        ToolTipService.SetInitialShowDelay(icon, 200);
        ToolTipService.SetShowDuration(icon, 60000);
        return icon;
    }

    void AddTab(string title, string glyph, Action<StackPanel> fill)
    {
        var panel = new StackPanel();
        fill(panel);

        var body = new Border
        {
            Style = (Style)FindResource("Card"),
            Child = panel
        };

        _pages.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = body
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = (FontFamily)FindResource("Icons"),
            FontSize = 16,
            Foreground = Res("Fg"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var label = Text(title);
        label.Margin = new Thickness(12, 0, 0, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Nav.Items.Add(new ListBoxItem { Content = row });
    }

    StackPanel Labeled(string label, UIElement control, string? help = null)
    {
        var sp = new StackPanel();
        var caption = Text(label, dim: true);
        if (help == null) sp.Children.Add(caption);
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(caption);
            row.Children.Add(HelpIcon(help));
            sp.Children.Add(row);
        }
        sp.Children.Add(control);
        return sp;
    }

    StackPanel Slider(string label, double value, double min, double max, double tick,
                      Action<double> onChange, Func<double, string>? format = null,
                      string? help = null)
    {
        var text = Text("");
        var slider = new System.Windows.Controls.Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(value, min, max),
            TickFrequency = tick,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 0, 0, 6)
        };

        void Show() => text.Text = label + ": " +
            (format != null ? format(slider.Value) : slider.Value.ToString("0.###"));
        Show();
        slider.ValueChanged += (_, _) =>
        {
            if (_rebuildingUi) return;
            onChange(slider.Value);
            Show();
            MarkDirty();
        };

        var sp = new StackPanel();
        if (help == null) sp.Children.Add(text);
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(text);
            row.Children.Add(HelpIcon(help));
            sp.Children.Add(row);
        }
        sp.Children.Add(slider);
        return sp;
    }

    StackPanel IntBox(string label, int value, Action<int> onChange, string? help = null)
    {
        var box = new TextBox { Text = value.ToString(), Margin = new Thickness(0, 2, 0, 8) };
        box.TextChanged += (_, _) =>
        {
            if (_rebuildingUi) return;
            if (int.TryParse(box.Text, out int v) && v >= 0) { onChange(v); MarkDirty(); }
        };
        return Labeled(label, box, help);
    }

    /// <summary>
    /// Same, handing back the box itself - for options that enable one another, where the
    /// help text turns the return value into the row rather than the checkbox.
    /// </summary>
    UIElement Check(string label, bool value, Action<bool> onChange, string? help, out CheckBox box)
    {
        var element = Check(label, value, onChange, help);
        box = element as CheckBox ?? (CheckBox)((StackPanel)element).Children[0];
        return element;
    }

    UIElement Check(string label, bool value, Action<bool> onChange, string? help = null)
    {
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = value,
            Foreground = Res("Fg"),
            Margin = new Thickness(0, 3, 0, 3),
            // the Fluent style reserves 120px; a short label would push its help icon
            // far to the right of the text
            MinWidth = 0
        };
        cb.Checked += (_, _) => { if (!_rebuildingUi) { onChange(true); MarkDirty(); } };
        cb.Unchecked += (_, _) => { if (!_rebuildingUi) { onChange(false); MarkDirty(); } };
        if (help == null) return cb;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(cb);
        row.Children.Add(HelpIcon(help));
        return row;
    }
}
