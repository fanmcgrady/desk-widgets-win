using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskWidgets.Services;
using DesktopBox;
using Markdig;
using Microsoft.Web.WebView2.Core;
using DrawingColor = System.Drawing.Color;
using DrawingIcon = System.Drawing.Icon;
using DrawingPoint = System.Drawing.Point;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using Microsoft.Win32;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow : Window
{
    /// <summary>待办、邮件列表、大模型、笔记窄态；网安/读书满屏。</summary>
    private const double PanelWidthDip = 320;
    /// <summary>笔记加宽 / 邮件详情·写信；网安/读书满屏时也作下限参考。</summary>
    private const double PanelWidthMailDip = 560;
    /// <summary>文件搜索页：路径较长，与邮件宽栏同宽。</summary>
    private const double PanelWidthFileDip = 560;
    private const string WereadHomeUrl = "https://weread.qq.com/";
    private const int EdgeHitDip = 12;
    /// <summary>贴边需停留多久才展开，减少路过/滚轮时误触。</summary>
    private const int EdgeExpandDwellMs = 70;

    private enum TabMode { Note, Todo, Mail, Agent, Cyber, File, Read }
    private enum CyberListMode { Hot, Fav, Sources }

    private readonly Store _store = new();
    private readonly NoteFiles _notes = new();
    private readonly MsToDoSync _sync;
    private ImapSmtpMailService? _mailService;
    private ImapSmtpMailService _mail => _mailService ??= new();
    private readonly CursorAgentClient _agent = new();
    private CyberNewsService? _newsService;
    private CyberNewsService _cyberNews => _newsService ??= new();
    private CyberNewsItem? _cyberNewsOpen;
    private bool _cyberNewsLoading;
    private bool _cyberWebReady;
    private Microsoft.Web.WebView2.Wpf.WebView2? _cyberWeb;
    private Task? _cyberWebInit;
    private bool _wereadWebReady;
    private bool _wereadNavigated;
    private Microsoft.Web.WebView2.Wpf.WebView2? _wereadWeb;
    private Task? _wereadWebInit;
    /// <summary>详情导航代数：连按切换时只认最新一次。</summary>
    private int _cyberWebNavEpoch;
    private string? _cyberWebTargetUrl;
    private CancellationTokenSource? _cyberNavCts;
    private DateTime _cyberScrollAtUtc = DateTime.MinValue;
    private CyberListMode _cyberListMode = CyberListMode.Hot;
    private static MarkdownPipeline? _agentMdPipeline;
    private static MarkdownPipeline AgentMdPipeline => _agentMdPipeline ??= new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();
    private bool _agentHasSession;
    private bool _agentBusy;
    private bool _agentTimelineReady;
    private Task? _agentTimelineInitTask;
    private bool _agentWelcomeShown;
    private bool _agentStreaming;
    private string _agentStreamText = "";
    private CancellationTokenSource? _agentCts;
    private enum MailView { List, Read, Compose, Settings }
    private MailView _mailView = MailView.List;
    private MailMessageDetail? _mailCurrent;
    private bool _mailBusy;
    private bool _mailHtmlReady;
    private bool _mailHtmlHooksBound;
    private int _mailUnread;
    private List<MailMessageSummary> _mailCache = new();
    private MailInboxIdentity? _mailCacheInbox;
    private readonly Dictionary<MailAccountIdentity, (string To, string Subject, string Body)> _mailDrafts = new();
    private DateTime _mailCacheAtUtc = DateTime.MinValue;
    private static readonly TimeSpan MailCacheTtl = TimeSpan.FromMinutes(3);
    private readonly DispatcherTimer _edgeTimer;
    private readonly DispatcherTimer _syncTimer;
    private DispatcherTimer? _displayDebounce;
    private WinForms.NotifyIcon? _tray;
    private DrawingIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _trayFencesItem;
    private bool _trayFenceMenuUpdating;
    private HwndSource? _hwndSource;
    private bool _keyboardHookInstalled;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private LowLevelKeyboardProc? _keyboardProc; // 防 GC 回收
    private bool _mouseHookInstalled;
    private IntPtr _mouseHook = IntPtr.Zero;
    private LowLevelMouseProc? _mouseProc;
    private bool _ctrlHeld;
    private bool _ctrlChorded;
    private DateTime _ctrlDownUtc = DateTime.MinValue;
    private DateTime _lastCtrlTapUtc = DateTime.MinValue;
    private bool _altSpaceHeld;
    private bool _ctrlSpaceHeld;
    /// <summary>按下 Ctrl+空格 后的一小段时间内，壳层抢焦点要改把焦点放进大模型输入框。</summary>
    private DateTime _agentFocusRequestedUtc = DateTime.MinValue;
    private DispatcherTimer? _agentFocusTimer;
    private int _agentFocusTicks;
    private bool _agentFocusBusy;
    private bool _agentFocusHooked;
    private DateTime _fileFocusRequestedUtc = DateTime.MinValue;
    private DispatcherTimer? _fileFocusTimer;
    private int _fileFocusTicks;
    private bool _fileFocusBusy;

    // 全局唤醒：连按两下 Ctrl；消失：Esc；文件：Alt+空格；大模型：Ctrl+空格；展开时 Alt+1..7 用 RegisterHotKey
    private const int HotkeyIdTabBase = 0xD510; // +1..+7
    private const uint ModAlt = 0x0001;
    private const uint ModNoRepeat = 0x4000;
    private const uint WmHotkey = 0x0312;
    private const int WmWindowPosChanging = 0x0046;
    private const uint VkSpace = 0x20;
    private const uint LlKhfInjected = 0x10;
    private const uint LlKhfAltDown = 0x20;
    private int _registeredTabHotkeys; // 第 i 位表示 Alt+i 注册成功
    private uint _lastHookFlags;
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;
    private const uint MouseXButton1 = 1;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint VkControl = 0x11;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const uint VkMenu = 0x12; // Alt
    private const uint VkShift = 0x10;
    private const uint VkF1 = 0x70;
    private const uint VkEscape = 0x1B;
    private const uint VkLeft = 0x25;
    private const uint VkUp = 0x26;
    private const uint VkRight = 0x27;
    private const uint VkDown = 0x28;
    private const uint VkD = 0x44;
    private const uint GaRoot = 2;
    /// <summary>单次 Ctrl 轻点最长按住时间。</summary>
    private static readonly TimeSpan EscTapMaxHold = TimeSpan.FromMilliseconds(400);
    /// <summary>两次 Ctrl 轻点间隔上限。</summary>
    private static readonly TimeSpan DoubleEscWindow = TimeSpan.FromMilliseconds(450);
    private FileSystemWatcher? _noteWatcher;
    private WinForms.Screen? _dockScreen;
    /// <summary>投屏锁与「等鼠标进入再允许收起」。</summary>
    private readonly EdgeDockGate _dock = new();
    private int _lastPlaceX = int.MinValue;
    private int _lastPlaceY = int.MinValue;
    private int _lastPlaceW = int.MinValue;
    private int _lastPlaceH = int.MinValue;

    private bool _expanded;
    /// <summary>钉子固定：置顶且不因鼠标离开自动收起。</summary>
    private bool _pinned;
    private bool _allowClose;
    /// <summary>贴左缘开始计时，满 dwell 才 Expand。</summary>
    private DateTime? _edgeHoverSince;
    private int _year;
    private int _month;
    private DateTime _selected;
    private TabMode _tab = TabMode.Note;
    private bool _showDone;
    private bool _filterByDay;
    private bool _inputFocused;
    /// <summary>行内编辑等：Esc 先取消编辑。</summary>
    private Action? _inlineEscCancel;
    private bool _syncing;
    private string? _editingTodoId; // 从待办「编辑」进入时，笔记区改的是这条待办
    private bool _noteLoading;
    private bool _noteDirty;
    private bool _noteFilePending;
    private string? _noteWatchedFileId;
    /// <summary>笔记页是否用宽栏（560）；其它页签不受影响。</summary>
    private bool _noteWide;
    private DispatcherTimer? _noteSaveTimer;
    private DispatcherTimer? _noteReloadDebounce;
    private DispatcherTimer? _powerResumeTimer;
    private bool _powerSuspended;
    // 待办拖拽排序
    private string? _todoDragId;
    private System.Windows.Point _todoDragStart;
    private bool _todoDragging;
    private bool _todoDragSuppressClick;
    private Border? _todoDragRow;
    private Border? _todoInsertLine;
    private int _todoInsertIndex = -1;
    private const double TodoDragThreshold = 6;
    /// <summary>勾选后短时间内，静默同步完成不要立刻整表刷新，避免闪回未完成。</summary>
    private DateTime _todoToggleGuardUtc = DateTime.MinValue;
    private DispatcherTimer? _todoSyncDebounce;

    public MainWindow()
    {
        InitializeComponent();
        AgentTimeline.IsVisibleChanged += OnPreviewWebVisibilityChanged;

        _sync = new MsToDoSync(_store);
        var now = DateTime.Today;
        _year = now.Year;
        _month = now.Month;
        _selected = now;

        _edgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _edgeTimer.Tick += EdgeTimer_Tick;

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _syncTimer.Tick += async (_, _) =>
        {
            if (_sync.HasClientId && !_syncing)
                await TrySyncSilentAsync();
        };

        _fileSearchTimer.Tick += async (_, _) =>
        {
            _fileSearchTimer.Stop();
            await RunFileSearchAsync();
        };

        Loaded += OnLoaded;
        Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            Collapse();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SetupTray();
        StyleTabs();
        UpdatePinButton();
        UpdateDueHint();
        UpdateTodoPlaceholder();
        UpdateSyncHint();
        ReloadNoteList();
        LoadActiveNote();
        UpdateNoteChrome();
        LoadNoteWidthPref();
        UpdateNoteWidthButton();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _dockScreen = PickDefaultDockScreen();
        // 先装钩子/热键，再直接收起。托盘、左缘、双击 Ctrl 再展开。
        RegisterWakeHotkey();
        _expanded = false;
        PlaceCollapsed();
        SyncEdgeTimerInterval();
        Activated += (_, _) => { if (_expanded) RegisterTabHotkeys(); };
        Deactivated += (_, _) => UnregisterTabHotkeys();
        _edgeTimer.Start();
        // 启动后拉一次 To Do，避免本地库缺列/空库时列表空白
        _ = TrySyncSilentAsync();
        // 不启动邮件/网安后台轮询；进对应页签时再拉
        Dispatcher.BeginInvoke(UpdateCyberBadge, DispatcherPriority.ApplicationIdle);

        // 默认启动桌面围栏（含电池）；托盘/设置可关
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!DesktopBoxRuntime.TryStart(allowOnBattery: true))
                    System.Diagnostics.Debug.WriteLine("DesktopBoxRuntime: skipped or mutex busy");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("DesktopBoxRuntime: " + ex.Message);
            }
        }, DispatcherPriority.ApplicationIdle);

        Dispatcher.BeginInvoke(() =>
        {
            try { Autostart.ApplyPreferred(); } catch { /* ignore */ }
        }, DispatcherPriority.ContextIdle);

        StartupWatchWindow.ShowIfFreshBoot();

        // 启动后不再预拉邮件未读/网安，等用户进页再请求
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // 投屏时 DisplaySettingsChanged 会连打多次，合并成一次再重定位
        Dispatcher.BeginInvoke(() =>
        {
            _displayDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            _displayDebounce.Stop();
            _displayDebounce.Tick -= OnDisplayDebounceTick;
            _displayDebounce.Tick += OnDisplayDebounceTick;
            _displayDebounce.Start();
            // 抖动期内先锁停靠屏，EdgeTimer 不换屏、不因坐标乱跳而乱展开
            _dock.Lock(TimeSpan.FromSeconds(5));
        });
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        // 系统线程回调，切回 UI
        Dispatcher.BeginInvoke(() =>
        {
            if (e.Mode == PowerModes.Suspend)
                EnterPowerSuspend();
            else if (e.Mode == PowerModes.Resume)
                SchedulePowerResume();
        });
    }

    private void EnterPowerSuspend()
    {
        _powerSuspended = true;
        _powerResumeTimer?.Stop();
        try
        {
            // 先卸全局钩子，避免醒来时 UI 卡住导致整机键鼠假死
            UninstallKeyboardHook();
            _edgeTimer.Stop();
            _syncTimer.Stop();
            DesktopBoxRuntime.NotifyPowerSuspend();
        }
        catch
        {
            // ignore
        }
    }

    private void SchedulePowerResume()
    {
        // 合并多次 Resume，等网卡/显示稍稳再恢复
        _powerResumeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _powerResumeTimer.Stop();
        _powerResumeTimer.Tick -= OnPowerResumeTick;
        _powerResumeTimer.Tick += OnPowerResumeTick;
        _powerResumeTimer.Start();
        _dock.Lock(TimeSpan.FromSeconds(6));
    }

    private void OnPowerResumeTick(object? sender, EventArgs e)
    {
        _powerResumeTimer?.Stop();
        LeavePowerSuspend();
    }

    private void LeavePowerSuspend()
    {
        _powerSuspended = false;
        try
        {
            InstallKeyboardHook();
            if (_expanded)
                InstallMouseHook();
            SyncEdgeTimerInterval();
            _edgeTimer.Start();
            _syncTimer.IsEnabled = _sync.HasClientId;
            DesktopBoxRuntime.NotifyPowerResume();
        }
        catch
        {
            // ignore
        }
    }

    private void OnDisplayDebounceTick(object? sender, EventArgs e)
    {
        _displayDebounce?.Stop();
        _dock.Lock(TimeSpan.FromSeconds(3));

        // 始终回到主屏，不跟着扩展屏或投屏走
        _dockScreen = PickDefaultDockScreen();

        // 强制重放一次（忽略上次坐标缓存）
        _lastPlaceX = int.MinValue;
        if (_expanded) PlaceExpanded();
        else PlaceCollapsed();
    }

    private bool IsDockLocked() => _dock.IsLocked;

}
