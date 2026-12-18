using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using ShotX.Windows.Core;
using ShotX.Windows.Models;
using ShotX.Windows.Views;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace ShotX.Windows;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private NotifyIcon? _notifyIcon;
    private HotKeyManager? _hotKeyManager;
    private OverlayWindow? _currentOverlay;
    private PreferencesWindow? _preferencesWindow;
    private TranslationWindow? _translationWindow;
    private ClipboardHistoryWindow? _clipboardHistoryWindow;

    public static IntPtr LastExternalForegroundHwnd { get; private set; } = IntPtr.Zero;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12; // Alt
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_C = 0x43;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_MENU_CANCEL_DUMMY = 0xE8; // 未分配虚拟键，用于消除单按 Alt 触发菜单栏激活
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private bool _isTranslatingSelection = false;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 全局未捕获异常防护，彻底杜绝任何子窗口关闭或事件重入导致软件闪退
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => { };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
        };

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 1. 单实例互斥检查
        _singleInstanceMutex = new Mutex(true, "ShotX_Windows_SingleInstance_Mutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            ModernToast.ShowInfo("ShotX 已经在运行中，请按快捷键呼出截图或检查右下角系统托盘。");
            Shutdown();
            return;
        }

        // 2. 初始化偏好配置 (自动确保默认保存目录为 Downloads)
        PreferencesStore.Load();

        // 3. 初始化系统托盘图标
        InitNotifyIcon();

        // 4. 初始化全局快捷键
        InitGlobalHotkeys();

        // 5. 启动后台剪贴板与外部焦点窗口监听
        StartClipboardWatcher();
        StartExternalWindowTracker();
    }

    private void StartExternalWindowTracker()
    {
        uint currentPid = (uint)Environment.ProcessId;
        var trackerTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        trackerTimer.Tick += (_, _) =>
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return;
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == currentPid) return;

                var sb = new StringBuilder(64);
                GetClassName(fg, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("Progman", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                LastExternalForegroundHwnd = fg;
            }
            catch
            {
            }
        };
        trackerTimer.Start();
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath);
            }
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                var extracted = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (extracted != null) return extracted;
            }
        }
        catch
        {
        }
        return SystemIcons.Application;
    }

    private void InitNotifyIcon()
    {
        var contextMenu = new ContextMenuStrip
        {
            Renderer = new TrayMenuHelper.ModernMenuRenderer(),
            Font = new System.Drawing.Font("Microsoft YaHei UI", 9.25f, System.Drawing.FontStyle.Regular),
            ShowImageMargin = true,
            ShowCheckMargin = false,
            AutoClose = true
        };

        var textColor = TrayMenuHelper.TextColor;

        string GetShortcutDisplay(string key)
        {
            var curHotkeys = PreferencesStore.Current.Hotkeys;
            if (curHotkeys.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) && !val.Contains("未设置"))
            {
                return val.Trim();
            }
            return string.Empty;
        }

        // 1. 全能截图 (macOS 1:1 首项高亮风格)
        var heroItem = new ToolStripMenuItem("全能截图", TrayMenuHelper.CreateIcon("all_in_one", System.Drawing.Color.White, 16), (_, _) => Dispatcher.BeginInvoke(ShowAllInOneBar))
        {
            Tag = "Hero",
            Font = new System.Drawing.Font("Microsoft YaHei UI", 9.5f, System.Drawing.FontStyle.Bold)
        };
        contextMenu.Items.Add(heroItem);

        // 2. 区域截图
        var itemArea = new ToolStripMenuItem("区域截图", TrayMenuHelper.CreateIcon("area", textColor), (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Area)))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("Area")
        };
        contextMenu.Items.Add(itemArea);

        // 3. 上次区域截图
        var itemPrev = new ToolStripMenuItem("上次区域截图", TrayMenuHelper.CreateIcon("prev_area", textColor), (_, _) => Dispatcher.BeginInvoke(CapturePreviousArea))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("PreviousArea")
        };
        contextMenu.Opening += (_, _) => itemPrev.Enabled = LastCaptureStore.HasPrevious;
        contextMenu.Items.Add(itemPrev);

        // 4. 全屏截图
        var itemFull = new ToolStripMenuItem("全屏截图", TrayMenuHelper.CreateIcon("fullscreen", textColor), (_, _) => Dispatcher.BeginInvoke(CaptureFullscreen))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("Fullscreen")
        };
        contextMenu.Items.Add(itemFull);

        // 5. 窗口截图
        var itemWin = new ToolStripMenuItem("窗口截图", TrayMenuHelper.CreateIcon("window", textColor), (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Window)))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("Window")
        };
        contextMenu.Items.Add(itemWin);

        // 6. 定时截图
        var timerMenu = new ToolStripMenuItem("定时截图", TrayMenuHelper.CreateIcon("timer", textColor));
        timerMenu.DropDownItems.Add("3 秒", null, (_, _) => Dispatcher.BeginInvoke(() => StartTimerCapture(3)));
        timerMenu.DropDownItems.Add("5 秒", null, (_, _) => Dispatcher.BeginInvoke(() => StartTimerCapture(5)));
        timerMenu.DropDownItems.Add("10 秒", null, (_, _) => Dispatcher.BeginInvoke(() => StartTimerCapture(10)));
        contextMenu.Items.Add(timerMenu);

        // 7. 截图 OCR
        var itemOcr = new ToolStripMenuItem("截图 OCR", TrayMenuHelper.CreateIcon("ocr", textColor), (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.OCR)))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("OCR")
        };
        contextMenu.Items.Add(itemOcr);

        // 8. 从剪贴板贴图
        var itemPin = new ToolStripMenuItem("从剪贴板贴图", TrayMenuHelper.CreateIcon("pin", textColor), (_, _) => Dispatcher.BeginInvoke(PinFromClipboard))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("Pin")
        };
        contextMenu.Items.Add(itemPin);

        // 9. 改图-打开图片 (直接进入可编辑标注模式)
        var itemOpenImg = new ToolStripMenuItem("改图-打开图片", TrayMenuHelper.CreateIcon("open_image", textColor), (_, _) => Dispatcher.BeginInvoke(OpenFileForEdit));
        contextMenu.Items.Add(itemOpenImg);

        // 10. 改图-从剪贴板打开 (直接进入可编辑标注模式)
        var itemEditClip = new ToolStripMenuItem("改图-从剪贴板打开", TrayMenuHelper.CreateIcon("edit_clipboard", textColor), (_, _) => Dispatcher.BeginInvoke(EditFromClipboard))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("EditClipboard")
        };
        contextMenu.Items.Add(itemEditClip);

        // 11. 拾色器
        var itemColor = new ToolStripMenuItem("拾色器", TrayMenuHelper.CreateIcon("color_picker", textColor), (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.ColorPicker)))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("ColorPicker")
        };
        contextMenu.Items.Add(itemColor);

        contextMenu.Items.Add(new ToolStripSeparator());

        // 12. 屏幕录制
        var itemRec = new ToolStripMenuItem("屏幕录制", TrayMenuHelper.CreateIcon("screen_record", textColor), (_, _) => Dispatcher.BeginInvoke(StartScreenRecording))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("ScreenRecord")
        };
        contextMenu.Items.Add(itemRec);

        // 13. 声音录制
        var itemAudio = new ToolStripMenuItem("声音录制", TrayMenuHelper.CreateIcon("audio_record", textColor), (_, _) => Dispatcher.BeginInvoke(StartAudioRecording));
        contextMenu.Items.Add(itemAudio);

        contextMenu.Items.Add(new ToolStripSeparator());

        // 14. 划词翻译
        var itemTransSel = new ToolStripMenuItem("划词翻译", TrayMenuHelper.CreateIcon("translate_selection", textColor), (_, _) => Dispatcher.BeginInvoke(TranslateSelection))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("SelectionTranslation")
        };
        contextMenu.Items.Add(itemTransSel);

        // 15. 截图翻译
        var itemTransShot = new ToolStripMenuItem("截图翻译", TrayMenuHelper.CreateIcon("translate_screenshot", textColor), (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Translate)))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("ScreenshotTranslation")
        };
        contextMenu.Items.Add(itemTransShot);

        // 16. 输入翻译
        var itemTransWin = new ToolStripMenuItem("输入翻译", TrayMenuHelper.CreateIcon("translate_input", textColor), (_, _) => Dispatcher.BeginInvoke(ShowTranslationWindow))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("Translation")
        };
        contextMenu.Items.Add(itemTransWin);

        contextMenu.Items.Add(new ToolStripSeparator());

        // 17. 剪贴板历史
        var itemClipHist = new ToolStripMenuItem("剪贴板历史", TrayMenuHelper.CreateIcon("clipboard_history", textColor), (_, _) => Dispatcher.BeginInvoke(ShowClipboardHistoryWindow))
        {
            ShortcutKeyDisplayString = GetShortcutDisplay("ClipboardHistory")
        };
        contextMenu.Items.Add(itemClipHist);

        contextMenu.Items.Add(new ToolStripSeparator());

        // 18. 隐藏/显示桌面图标
        bool isDesktopVisible = DesktopIcons.IsVisible();
        var itemDesktop = new ToolStripMenuItem(
            isDesktopVisible ? "隐藏桌面图标" : "显示桌面图标",
            TrayMenuHelper.CreateIcon(isDesktopVisible ? "desktop_icons_slash" : "desktop_icons", textColor),
            (_, _) => ToggleDesktopIcons()
        );
        contextMenu.Opening += (_, _) =>
        {
            bool visible = DesktopIcons.IsVisible();
            itemDesktop.Text = visible ? "隐藏桌面图标" : "显示桌面图标";
            itemDesktop.Image = TrayMenuHelper.CreateIcon(visible ? "desktop_icons_slash" : "desktop_icons", textColor);

            itemArea.ShortcutKeyDisplayString = GetShortcutDisplay("Area");
            itemPrev.ShortcutKeyDisplayString = GetShortcutDisplay("PreviousArea");
            itemFull.ShortcutKeyDisplayString = GetShortcutDisplay("Fullscreen");
            itemWin.ShortcutKeyDisplayString = GetShortcutDisplay("Window");
            itemOcr.ShortcutKeyDisplayString = GetShortcutDisplay("OCR");
            itemPin.ShortcutKeyDisplayString = GetShortcutDisplay("Pin");
            itemEditClip.ShortcutKeyDisplayString = GetShortcutDisplay("EditClipboard");
            itemColor.ShortcutKeyDisplayString = GetShortcutDisplay("ColorPicker");
            itemRec.ShortcutKeyDisplayString = GetShortcutDisplay("ScreenRecord");
            itemTransSel.ShortcutKeyDisplayString = GetShortcutDisplay("SelectionTranslation");
            itemTransShot.ShortcutKeyDisplayString = GetShortcutDisplay("ScreenshotTranslation");
            itemTransWin.ShortcutKeyDisplayString = GetShortcutDisplay("Translation");
            itemClipHist.ShortcutKeyDisplayString = GetShortcutDisplay("ClipboardHistory");
        };
        contextMenu.Items.Add(itemDesktop);

        // 19. 历史记录
        var itemHistory = new ToolStripMenuItem("历史记录", TrayMenuHelper.CreateIcon("history", textColor), (_, _) => Dispatcher.BeginInvoke(() => ShowPreferences(initialTabIsHistory: true)));
        contextMenu.Items.Add(itemHistory);

        contextMenu.Items.Add(new ToolStripSeparator());

        // 20. 支持作者
        var itemSupport = new ToolStripMenuItem("支持作者", TrayMenuHelper.CreateIcon("support_author", textColor), (_, _) => Dispatcher.BeginInvoke(ShowSupportAuthorWindow));
        contextMenu.Items.Add(itemSupport);

        // 21. 偏好设置
        var itemPrefs = new ToolStripMenuItem("偏好设置", TrayMenuHelper.CreateIcon("preferences", textColor), (_, _) => Dispatcher.BeginInvoke(() => ShowPreferences(initialTabIsHistory: false)));
        contextMenu.Items.Add(itemPrefs);

        // 22. 检查更新
        var itemUpdates = new ToolStripMenuItem("检查更新", TrayMenuHelper.CreateIcon("check_update", textColor), (_, _) => Dispatcher.BeginInvoke(CheckForUpdates));
        contextMenu.Items.Add(itemUpdates);

        // 23. 关于 ShotX
        var itemAbout = new ToolStripMenuItem("关于 ShotX", TrayMenuHelper.CreateIcon("about", textColor), (_, _) => Dispatcher.BeginInvoke(() => ShowPreferences(initialTabIsHistory: false)));
        contextMenu.Items.Add(itemAbout);

        // 24. 退出 ShotX
        var itemExit = new ToolStripMenuItem("退出 ShotX", TrayMenuHelper.CreateIcon("exit", textColor), (_, _) => ExitApp());
        contextMenu.Items.Add(itemExit);

        _notifyIcon = new NotifyIcon
        {
            Text = "ShotX - 全能屏幕截图与录制神器",
            Icon = LoadTrayIcon(),
            ContextMenuStrip = contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Area));
    }

    public void ReloadGlobalHotkeys()
    {
        try
        {
            _hotKeyManager?.Dispose();
            _hotKeyManager = null;
        }
        catch { }
        InitGlobalHotkeys();
    }

    private void InitGlobalHotkeys()
    {
        try
        {
            _hotKeyManager = new HotKeyManager();

            RegisterConfiguredHotkey("AllInOne", () => Dispatcher.BeginInvoke(ShowAllInOneBar));
            RegisterConfiguredHotkey("Area", () => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Area)));
            RegisterConfiguredHotkey("PreviousArea", () => Dispatcher.BeginInvoke(CapturePreviousArea));
            RegisterConfiguredHotkey("Fullscreen", () => Dispatcher.BeginInvoke(CaptureFullscreen));
            RegisterConfiguredHotkey("Window", () => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Window)));
            RegisterConfiguredHotkey("OCR", () => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.OCR)));
            RegisterConfiguredHotkey("Pin", () => Dispatcher.BeginInvoke(PinFromClipboard));
            RegisterConfiguredHotkey("EditClipboard", () => Dispatcher.BeginInvoke(EditFromClipboard));
            RegisterConfiguredHotkey("ColorPicker", () => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.ColorPicker)));
            RegisterConfiguredHotkey("ScreenRecord", () => Dispatcher.BeginInvoke(StartScreenRecording));
            RegisterConfiguredHotkey("Translation", () => Dispatcher.BeginInvoke(ShowTranslationWindow));
            RegisterConfiguredHotkey("SelectionTranslation", () => Dispatcher.BeginInvoke(TranslateSelection));
            RegisterConfiguredHotkey("ScreenshotTranslation", () => Dispatcher.BeginInvoke(() => StartScreenshot(OverlayMode.Translate)));
            RegisterConfiguredHotkey("ClipboardHistory", () => Dispatcher.BeginInvoke(ShowClipboardHistoryWindow));
        }
        catch
        {
        }
    }

    private void RegisterConfiguredHotkey(string actionKey, Action callback)
    {
        if (_hotKeyManager == null) return;
        string text = PreferencesStore.GetHotkey(actionKey);
        if (TryParseShortcut(text, out var mods, out var key))
        {
            try
            {
                _hotKeyManager.Register(mods, key, callback);
            }
            catch { }
        }
    }

    public static bool TryParseShortcut(string? shortcutText, out ModifierKeys modifiers, out Key key)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;

        if (string.IsNullOrWhiteSpace(shortcutText) || shortcutText.Contains("未设置"))
        {
            return false;
        }

        string[] parts = shortcutText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Alt;
            }
            else if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Control;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Shift;
            }
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase) || part.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= ModifierKeys.Windows;
            }
            else if (Enum.TryParse<Key>(part, true, out var parsedKey))
            {
                key = parsedKey;
            }
        }

        return key != Key.None;
    }

    private void StartClipboardWatcher()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.2)
        };
        string lastText = "";
        timer.Tick += (_, _) =>
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    string txt = System.Windows.Clipboard.GetText().Trim();
                    if (!string.IsNullOrEmpty(txt) && txt != lastText)
                    {
                        lastText = txt;
                        HistoryStore.Add(HistoryType.Clipboard, txt, txt);
                    }
                }
            }
            catch
            {
            }
        };
        timer.Start();
    }

    public void StartScreenshot(OverlayMode mode = OverlayMode.Area)
    {
        try
        {
            if (_currentOverlay != null)
            {
                try { _currentOverlay.Close(); } catch { }
                _currentOverlay = null;
            }

            _currentOverlay = new OverlayWindow(mode);
            _currentOverlay.Closed += (_, _) => _currentOverlay = null;
            _currentOverlay.Show();
        }
        catch
        {
        }
    }

    public void StartTimerCapture(int seconds)
    {
        var win = new CountdownWindow(seconds, () => StartScreenshot(OverlayMode.Area));
        win.Show();
    }

    public void ShowAllInOneBar()
    {
        var bar = new AllInOneBarWindow();
        bar.Show();
    }

    /// <summary>
    /// 打开或激活设置中心单实例，支持直接定位到历史记录对应分类 (解决需求 6)
    /// </summary>
    public void ShowPreferences(bool initialTabIsHistory = false, HistoryType? filterType = null)
    {
        if (_preferencesWindow != null && _preferencesWindow.IsLoaded)
        {
            if (_preferencesWindow.WindowState == WindowState.Minimized)
            {
                _preferencesWindow.WindowState = WindowState.Normal;
            }
            _preferencesWindow.NavigateTo(initialTabIsHistory, filterType);
            _preferencesWindow.Topmost = true;
            _preferencesWindow.Activate();
            _preferencesWindow.Topmost = false;
            _preferencesWindow.Focus();
            return;
        }

        _preferencesWindow = new PreferencesWindow(initialTabIsHistory, filterType);
        _preferencesWindow.Closed += (_, _) => _preferencesWindow = null;
        _preferencesWindow.Show();
        _preferencesWindow.Activate();
    }

    public void StartScreenRecording()
    {
        var prep = new ScreenRecordingPrepWindow();
        prep.Show();
    }

    public void StartAudioRecording()
    {
        var audio = new AudioRecordingWindow();
        audio.Show();
    }

    private static bool IsAnyModifierPressed()
    {
        return (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0
            || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LSHIFT) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RSHIFT) & 0x8000) != 0
            || (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0
            || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
            || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp, bool extended = false)
    {
        uint flags = (keyUp ? KEYEVENTF_KEYUP : 0u) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };
    }

    /// <summary>
    /// 当热键包含 Alt（例如 Alt+F）时，Windows 会拦截 F 键但把 Alt 透传给前台窗口，
    /// 松开 Alt 时前台窗口会误判为“单按 Alt”并激活菜单栏（导致失去文本选区焦点）。
    /// 在松开 Alt 前发送一个无副作用的未分配虚拟键 0xE8，可彻底阻止菜单栏抢占焦点。
    /// </summary>
    private static void CancelAltMenuActivation()
    {
        if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0)
        {
            var dummy = new[]
            {
                MakeKeyInput(VK_MENU_CANCEL_DUMMY, false),
                MakeKeyInput(VK_MENU_CANCEL_DUMMY, true)
            };
            SendInput((uint)dummy.Length, dummy, Marshal.SizeOf<INPUT>());
        }
    }

    private static void ReleaseAllModifierKeys()
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_LMENU, true),
            MakeKeyInput(VK_RMENU, true, extended: true),
            MakeKeyInput(VK_LSHIFT, true),
            MakeKeyInput(VK_RSHIFT, true),
            MakeKeyInput(VK_LWIN, true, extended: true),
            MakeKeyInput(VK_RWIN, true, extended: true),
            MakeKeyInput(VK_LCONTROL, true),
            MakeKeyInput(VK_RCONTROL, true, extended: true)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendCtrlC()
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_LCONTROL, false),
            MakeKeyInput(VK_C, false),
            MakeKeyInput(VK_C, true),
            MakeKeyInput(VK_LCONTROL, true)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendCtrlInsert()
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_LCONTROL, false),
            MakeKeyInput(VK_INSERT, false, extended: true),
            MakeKeyInput(VK_INSERT, true, extended: true),
            MakeKeyInput(VK_LCONTROL, true)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>
    /// 优先通过 Windows UI Automation 直接读取当前焦点控件的选中文本（不依赖剪贴板、不触发菜单栏）。
    /// 带短超时保护，防止个别慢响应的 COM 窗口阻塞。
    /// </summary>
    private static async Task<string> TryGetSelectedTextViaUiAutomationAsync(int timeoutMs = 180)
    {
        var task = Task.Run(() =>
        {
            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused != null && focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) && patternObj is TextPattern textPattern)
                {
                    var ranges = textPattern.GetSelection();
                    if (ranges != null && ranges.Length > 0)
                    {
                        var sb = new StringBuilder();
                        foreach (var r in ranges)
                        {
                            string s = r.GetText(16000);
                            if (!string.IsNullOrEmpty(s))
                            {
                                if (sb.Length > 0) sb.AppendLine();
                                sb.Append(s);
                            }
                        }
                        return sb.ToString().Trim();
                    }
                }
            }
            catch
            {
            }
            return string.Empty;
        });

        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (completed == task)
        {
            try { return await task; } catch { }
        }
        return string.Empty;
    }

    private static async Task<string> ReadClipboardTextWithRetryAsync(int maxAttempts = 6, int delayMs = 35)
    {
        for (int i = 0; i < maxAttempts; i++)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    return System.Windows.Clipboard.GetText().Trim();
                }
            }
            catch
            {
            }
            await Task.Delay(delayMs);
        }
        return string.Empty;
    }

    /// <summary>
    /// 划词翻译：优先使用 UI Automation 无侵入读取选区；若不支持则消除 Alt 菜单栏激活后，
    /// 等待修饰键抬起并以硬件扫描码发送 Ctrl+C / Ctrl+Insert，基于剪贴板序列号读取并填入原文框。
    /// </summary>
    public async void TranslateSelection()
    {
        if (_isTranslatingSelection) return;
        _isTranslatingSelection = true;

        try
        {
            IntPtr targetHwnd = LastExternalForegroundHwnd;
            IntPtr currentFg = GetForegroundWindow();
            bool needRestoreFocus = true;

            if (currentFg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(currentFg, out uint fgPid);
                if (fgPid != (uint)Environment.ProcessId)
                {
                    var sb = new StringBuilder(64);
                    GetClassName(currentFg, sb, sb.Capacity);
                    string cls = sb.ToString();
                    if (!cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                        !cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        targetHwnd = currentFg;
                        needRestoreFocus = false;
                    }
                }
            }

            // 1. 若从托盘菜单或本程序窗口触发，先将焦点还给之前选中文字的外部窗口
            if (needRestoreFocus && targetHwnd != IntPtr.Zero)
            {
                SetForegroundWindow(targetHwnd);
                await Task.Delay(120);
            }

            // 2. 立即阻止 Alt+F 等含 Alt 热键松开后激活前台窗口菜单栏
            CancelAltMenuActivation();

            // 3. 优先尝试通过 UI Automation 直接获取当前选中文本（极速、不污染剪贴板）
            string text = await TryGetSelectedTextViaUiAutomationAsync(180);

            if (string.IsNullOrWhiteSpace(text))
            {
                // 4. 等待用户松开触发热键时的修饰键，避免 Ctrl+C 变成 Alt+Ctrl+C
                int waited = 0;
                while (IsAnyModifierPressed() && waited < 450)
                {
                    await Task.Delay(25);
                    waited += 25;
                }
                ReleaseAllModifierKeys();
                await Task.Delay(40);

                // 5. 记录剪贴板序列号并依次尝试 Ctrl+C（两次）与 Ctrl+Insert（兼容终端/部分编辑器）
                uint seqBefore = GetClipboardSequenceNumber();
                bool clipboardUpdated = false;

                for (int attempt = 0; attempt < 3 && !clipboardUpdated; attempt++)
                {
                    if (attempt < 2)
                    {
                        SendCtrlC();
                    }
                    else
                    {
                        SendCtrlInsert();
                    }

                    int pollMs = 0;
                    int maxPollMs = attempt == 0 ? 320 : 260;
                    while (pollMs < maxPollMs)
                    {
                        await Task.Delay(25);
                        pollMs += 25;
                        if (GetClipboardSequenceNumber() != seqBefore)
                        {
                            clipboardUpdated = true;
                            break;
                        }
                    }
                }

                if (clipboardUpdated)
                {
                    await Task.Delay(25);
                    text = await ReadClipboardTextWithRetryAsync();
                }
            }

            OpenOrUpdateTranslationWindow(text);
        }
        catch
        {
            ShowTranslationWindow();
        }
        finally
        {
            _isTranslatingSelection = false;
        }
    }

    public void OpenOrUpdateTranslationWindowWithResult(string source, string? result)
    {
        if (_translationWindow != null && _translationWindow.IsLoaded)
        {
            if (_translationWindow.WindowState == WindowState.Minimized)
            {
                _translationWindow.WindowState = WindowState.Normal;
            }
            _translationWindow.Activate();
            _translationWindow.SetSourceAndResult(source, result);
            return;
        }

        _translationWindow = new TranslationWindow();
        _translationWindow.Closed += (_, _) => _translationWindow = null;
        _translationWindow.Show();
        _translationWindow.Activate();
        _translationWindow.SetSourceAndResult(source, result);
    }

    private void OpenOrUpdateTranslationWindow(string? sourceText)
    {
        if (_translationWindow != null && _translationWindow.IsLoaded)
        {
            if (_translationWindow.WindowState == WindowState.Minimized)
            {
                _translationWindow.WindowState = WindowState.Normal;
            }
            _translationWindow.Activate();
            if (!string.IsNullOrWhiteSpace(sourceText))
            {
                _translationWindow.SetSourceText(sourceText);
            }
            return;
        }

        _translationWindow = new TranslationWindow();
        _translationWindow.Closed += (_, _) => _translationWindow = null;
        _translationWindow.Show();
        _translationWindow.Activate();
        if (!string.IsNullOrWhiteSpace(sourceText))
        {
            _translationWindow.SetSourceText(sourceText);
        }
    }

    public void ShowHistoryWindow()
    {
        ShowPreferences(initialTabIsHistory: true);
    }

    public void ShowSupportAuthorWindow()
    {
        var win = new SupportAuthorWindow();
        win.Show();
    }

    public void ShowAboutWindow()
    {
        var win = new AboutWindow();
        win.Show();
    }

    public void CheckForUpdates()
    {
        ShowAboutWindow();
    }

    public void CapturePreviousArea()
    {
        if (!LastCaptureStore.HasPrevious)
        {
            ModernToast.ShowInfo("暂无上一次截图区域记录，请先使用区域截图框选一次。");
            StartScreenshot(OverlayMode.Area);
            return;
        }

        if (_currentOverlay != null)
        {
            try { _currentOverlay.Close(); } catch { }
            _currentOverlay = null;
        }

        _currentOverlay = new OverlayWindow(OverlayMode.Area, LastCaptureStore.LastRect);
        _currentOverlay.Closed += (_, _) => _currentOverlay = null;
        _currentOverlay.Show();
    }

    /// <summary>
    /// 全屏截图：截取当前鼠标所在显示器的全屏，自动复制到剪贴板并保存到下载目录，同时支持立即标注 (解决需求 3, 9)
    /// </summary>
    public void CaptureFullscreen()
    {
        try
        {
            var currentScreen = ScreenCapture.GetCurrentMouseScreen();
            var bounds = currentScreen.Bounds;
            var (scaleX, scaleY) = ScreenCapture.GetMonitorDpiScale(bounds);

            using (var bmp = ScreenCapture.CaptureScreen(bounds))
            {
                try
                {
                    ScreenCapture.CopyBitmapToClipboard(bmp);
                }
                catch { }

                try
                {
                    string saveDir = PreferencesStore.GetValidSaveDir();
                    string fmt = (PreferencesStore.ImageFormat ?? "PNG").ToUpperInvariant();
                    string ext = fmt == "JPG" ? ".jpg" : ".png";
                    ImageFormat imgFmt = fmt == "JPG" ? ImageFormat.Jpeg : ImageFormat.Png;
                    string filePath = Path.Combine(saveDir, $"ShotX_Fullscreen_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}");
                    bmp.Save(filePath, imgFmt);
                }
                catch { }

                HistoryStore.AddCapture(bmp, "全屏截图");
                if (PreferencesStore.Current.PlaySound)
                {
                    System.Media.SystemSounds.Beep.Play();
                }
            }

            if (_currentOverlay != null)
            {
                try { _currentOverlay.Close(); } catch { }
                _currentOverlay = null;
            }

            var monitorDipRect = new Rect(0, 0, bounds.Width / scaleX, bounds.Height / scaleY);
            _currentOverlay = new OverlayWindow(OverlayMode.Area, monitorDipRect);
            _currentOverlay.Closed += (_, _) => _currentOverlay = null;
            _currentOverlay.Show();
        }
        catch
        {
        }
    }

    /// <summary>
    /// 改图-打开图片：选择本地图片后进入全功能标注编辑器 (解决需求 7)
    /// </summary>
    public void OpenFileForEdit()
    {
        try
        {
            using var ofd = new OpenFileDialog
            {
                Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*",
                Title = "ShotX 改图 - 选择要编辑标注的图片"
            };
            if (ofd.ShowDialog() == DialogResult.OK)
            {
                using var loaded = new Bitmap(ofd.FileName);
                var bmp = new Bitmap(loaded);

                if (_currentOverlay != null)
                {
                    try { _currentOverlay.Close(); } catch { }
                    _currentOverlay = null;
                }

                _currentOverlay = new OverlayWindow(bmp);
                _currentOverlay.Closed += (_, _) =>
                {
                    _currentOverlay = null;
                    try { bmp.Dispose(); } catch { }
                };
                _currentOverlay.Show();
            }
        }
        catch (Exception ex)
        {
            ModernToast.ShowWarning($"打开图片失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 改图-从剪贴板打开：从剪贴板读取图片并进入全功能标注编辑器 (解决需求 7)
    /// </summary>
    public void EditFromClipboard()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsImage())
            {
                var imgSource = System.Windows.Clipboard.GetImage();
                if (imgSource != null)
                {
                    var bmp = BitmapSourceToBitmap(imgSource);
                    if (_currentOverlay != null)
                    {
                        try { _currentOverlay.Close(); } catch { }
                        _currentOverlay = null;
                    }

                    _currentOverlay = new OverlayWindow(bmp);
                    _currentOverlay.Closed += (_, _) =>
                    {
                        _currentOverlay = null;
                        try { bmp.Dispose(); } catch { }
                    };
                    _currentOverlay.Show();
                    return;
                }
            }
            ModernToast.ShowInfo("剪贴板中暂无有效图片，请先截图或复制图片后再使用。");
        }
        catch (Exception ex)
        {
            ModernToast.ShowWarning($"读取剪贴板图片失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 从剪贴板贴图：将剪贴板图片悬浮置顶在屏幕上
    /// </summary>
    public void PinFromClipboard()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsImage())
            {
                var imgSource = System.Windows.Clipboard.GetImage();
                if (imgSource != null)
                {
                    var bmp = BitmapSourceToBitmap(imgSource);
                    var pinned = new PinnedWindow(bmp, new System.Windows.Point(200, 200));
                    pinned.Show();
                    return;
                }
            }
            ModernToast.ShowInfo("剪贴板中暂无有效图片，请先复制图片后再贴图。");
        }
        catch (Exception ex)
        {
            ModernToast.ShowWarning($"读取剪贴板图片失败: {ex.Message}");
        }
    }

    public void OpenFromClipboard() => EditFromClipboard();

    public void ToggleDesktopIcons()
    {
        DesktopIcons.Toggle();
    }

    private static Bitmap BitmapSourceToBitmap(BitmapSource source)
    {
        var formatted = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var bmp = new Bitmap(formatted.PixelWidth, formatted.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        formatted.CopyPixels(Int32Rect.Empty, data.Scan0, data.Height * data.Stride, data.Stride);
        bmp.UnlockBits(data);
        return bmp;
    }

    public void ShowTranslationWindow()
    {
        OpenOrUpdateTranslationWindow(null);
    }

    public void ShowClipboardHistoryWindow()
    {
        IntPtr fg = GetForegroundWindow();
        IntPtr target = LastExternalForegroundHwnd;
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out uint pid);
            uint currentPid = (uint)Environment.ProcessId;
            if (pid != currentPid)
            {
                var sb = new StringBuilder(64);
                GetClassName(fg, sb, sb.Capacity);
                string cls = sb.ToString();
                if (!cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                    !cls.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) &&
                    !cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) &&
                    !cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
                {
                    target = fg;
                }
            }
        }

        if (_clipboardHistoryWindow != null && _clipboardHistoryWindow.IsLoaded)
        {
            _clipboardHistoryWindow.UpdateTargetWindow(target);
            _clipboardHistoryWindow.Show();
            _clipboardHistoryWindow.Activate();
            return;
        }

        _clipboardHistoryWindow = new ClipboardHistoryWindow(target);
        _clipboardHistoryWindow.Closed += (_, _) => _clipboardHistoryWindow = null;
        _clipboardHistoryWindow.Show();
        _clipboardHistoryWindow.Activate();
    }

    public void ShowSettings()
    {
        ShowPreferences(initialTabIsHistory: false);
    }

    private void ExitApp()
    {
        _notifyIcon?.Dispose();
        _hotKeyManager?.Dispose();
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _notifyIcon?.Dispose();
        _hotKeyManager?.Dispose();
        base.OnExit(e);
    }
}
