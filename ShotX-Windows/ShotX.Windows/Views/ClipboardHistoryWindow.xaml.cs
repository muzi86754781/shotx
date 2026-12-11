using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ShotX.Windows.Core;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace ShotX.Windows.Views;

public partial class ClipboardHistoryWindow : Window
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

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

    private const int SW_RESTORE = 9;
    private const uint INPUT_KEYBOARD = 1;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_V = 0x56;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private bool _isPasting = false;

    public class ClipboardItemViewModel
    {
        public string Title { get; set; } = string.Empty;
        public string Snippet { get; set; } = string.Empty;
        public string FullText { get; set; } = string.Empty;
        public string TimeString { get; set; } = string.Empty;
        public HistoryItem? RawItem { get; set; }
    }

    private readonly List<ClipboardItemViewModel> _allItems = new();
    private readonly DispatcherTimer _toastTimer;
    private IntPtr _targetExternalHwnd = IntPtr.Zero;

    public ClipboardHistoryWindow(IntPtr targetExternalHwnd = default)
    {
        _targetExternalHwnd = targetExternalHwnd != IntPtr.Zero ? targetExternalHwnd : App.LastExternalForegroundHwnd;

        _toastTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1800)
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            if (ToastBanner != null)
            {
                ToastBanner.Visibility = Visibility.Collapsed;
            }
        };

        InitializeComponent();
        LoadData();
    }

    public void UpdateTargetWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            _targetExternalHwnd = hwnd;
        }
        LoadData();
    }

    private void ShowToast(string message)
    {
        if (TxtToastMessage == null || ToastBanner == null) return;
        TxtToastMessage.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void TopBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
        else if (e.Key == Key.Enter && LstHistory.SelectedItem is ClipboardItemViewModel model)
        {
            e.Handled = true;
            _ = PasteItemToTargetAsync(model);
        }
    }

    private void LoadData()
    {
        _allItems.Clear();
        var rawList = HistoryStore.GetItemsByType(HistoryType.Clipboard);

        if (rawList.Count == 0)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        HistoryStore.Add(HistoryType.Clipboard, text, text);
                        rawList = HistoryStore.GetItemsByType(HistoryType.Clipboard);
                    }
                }
            }
            catch { }
        }

        foreach (var it in rawList)
        {
            string line1 = it.Content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? it.Content;
            string preview = it.Content.Replace("\r\n", " ").Replace("\n", " ").Trim();
            if (preview.Length > 85) preview = preview[..85] + "...";

            _allItems.Add(new ClipboardItemViewModel
            {
                Title = line1,
                Snippet = preview,
                FullText = it.Content,
                TimeString = it.Timestamp.ToString("MM-dd HH:mm:ss"),
                RawItem = it
            });
        }

        RefreshFilteredList();
    }

    private void RefreshFilteredList()
    {
        if (TxtSearch == null || LstHistory == null || TxtFooter == null) return;

        string query = TxtSearch.Text.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _allItems.ToList()
            : _allItems.Where(i => i.FullText.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        // 强制重新绑定新列表引用，确保删除或清空后 WPF ListBox 立即刷新 (解决需求 8)
        LstHistory.ItemsSource = null;
        LstHistory.ItemsSource = filtered;

        if (EmptyStatePanel != null)
        {
            EmptyStatePanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        TxtFooter.Text = $"双击任意记录直接粘贴到光标位置 · 共 {filtered.Count} 条记录";
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtPlaceholder != null && TxtSearch != null)
        {
            TxtPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshFilteredList();
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T matched) return matched;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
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

    private static void SendCtrlV()
    {
        var releaseMods = new[]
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
        SendInput((uint)releaseMods.Length, releaseMods, Marshal.SizeOf<INPUT>());

        var paste = new[]
        {
            MakeKeyInput(VK_LCONTROL, false),
            MakeKeyInput(VK_V, false),
            MakeKeyInput(VK_V, true),
            MakeKeyInput(VK_LCONTROL, true)
        };
        SendInput((uint)paste.Length, paste, Marshal.SizeOf<INPUT>());
    }

    private async Task PasteItemToTargetAsync(ClipboardItemViewModel model)
    {
        if (_isPasting) return;
        _isPasting = true;

        try
        {
            // 1. 写入系统剪贴板（带重试机制，防止剪贴板被临时占用）
            for (int retry = 0; retry < 6; retry++)
            {
                try
                {
                    Clipboard.SetDataObject(model.FullText, true);
                    break;
                }
                catch
                {
                    await Task.Delay(25);
                }
            }

            IntPtr targetHwnd = _targetExternalHwnd != IntPtr.Zero
                ? _targetExternalHwnd
                : App.LastExternalForegroundHwnd;

            // 2. 在本窗口仍拥有前台权限时先将目标窗口置前（注意：绝不调用 SetFocus(targetHwnd)，
            //    否则会把输入焦点从目标窗口内部子控件/编辑器光标处抢走导致无法粘贴！）
            if (targetHwnd != IntPtr.Zero)
            {
                if (IsIconic(targetHwnd))
                {
                    ShowWindow(targetHwnd, SW_RESTORE);
                }

                uint currentThreadId = GetCurrentThreadId();
                uint targetThreadId = GetWindowThreadProcessId(targetHwnd, out _);
                bool attached = false;
                try
                {
                    if (targetThreadId != 0 && targetThreadId != currentThreadId)
                    {
                        attached = AttachThreadInput(currentThreadId, targetThreadId, true);
                    }
                    BringWindowToTop(targetHwnd);
                    SetForegroundWindow(targetHwnd);
                }
                finally
                {
                    if (attached)
                    {
                        AttachThreadInput(currentThreadId, targetThreadId, false);
                    }
                }
            }

            // 3. 隐藏剪贴板历史窗口，让系统彻底把输入焦点还给目标窗口内的原光标位置
            Hide();

            // 4. 轮询等待目标窗口真正成为前台窗口，并再次兜底 SetForegroundWindow
            if (targetHwnd != IntPtr.Zero)
            {
                int waited = 0;
                while (GetForegroundWindow() != targetHwnd && waited < 300)
                {
                    SetForegroundWindow(targetHwnd);
                    await Task.Delay(25);
                    waited += 25;
                }
            }

            // 等待目标应用恢复内部光标焦点后再发送带硬件扫描码的 Ctrl+V
            await Task.Delay(70);
            SendCtrlV();
        }
        catch
        {
            try { Clipboard.SetText(model.FullText); } catch { }
        }
        finally
        {
            _isPasting = false;
        }
    }

    private void LstHistory_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 如果双击在右侧复制/删除按钮上，不触发双击粘贴
        if (e.OriginalSource is DependencyObject dep && FindVisualParent<Button>(dep) != null)
        {
            return;
        }

        if (LstHistory.SelectedItem is ClipboardItemViewModel model)
        {
            e.Handled = true;
            _ = PasteItemToTargetAsync(model);
        }
    }

    private void BtnItemCopy_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is ClipboardItemViewModel model)
        {
            try
            {
                Clipboard.SetText(model.FullText);
                ShowToast("✓ 已复制到剪贴板");
            }
            catch { }
        }
    }

    private void BtnItemDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is ClipboardItemViewModel model)
        {
            if (model.RawItem != null)
            {
                HistoryStore.Delete(model.RawItem);
            }
            _allItems.Remove(model);
            RefreshFilteredList();
            ShowToast("🗑️ 已删除该条记录");
        }
    }

    private void BtnClearAll_Click(object sender, RoutedEventArgs e)
    {
        HistoryStore.Clear(HistoryType.Clipboard);
        _allItems.Clear();
        RefreshFilteredList();
        ShowToast("🗑️ 已清空全部剪贴板记录");
    }
}
