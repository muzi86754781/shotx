using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ShotX.Windows.Core;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using ComboBox = System.Windows.Controls.ComboBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace ShotX.Windows.Views;

public partial class TranslationWindow : Window
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;

    public class EngineResultItem : INotifyPropertyChanged
    {
        private string _translatedText = string.Empty;

        public string EngineKey { get; set; } = "BuiltIn";
        public string BadgeText { get; set; } = "G";
        public SolidColorBrush BadgeBrush { get; set; } = new(Color.FromRgb(234, 67, 53));
        public string EngineLabel { get; set; } = "谷歌翻译 (免密钥 · 默认推荐)";

        public string TranslatedText
        {
            get => _translatedText;
            set
            {
                if (_translatedText != value)
                {
                    _translatedText = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TranslatedText)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<EngineResultItem> _engineResults = new();
    private readonly DispatcherTimer _debounceTimer;
    private CancellationTokenSource? _cts;
    private SpeechSynthesizer? _synth;
    private bool _isReady = false;
    private bool _isPinned = true;

    public TranslationWindow()
    {
        _debounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(380)
        };
        _debounceTimer.Tick += DebounceTimer_Tick;

        InitializeComponent();
        if (LstEngineResults != null)
        {
            LstEngineResults.ItemsSource = _engineResults;
        }
        SyncEngineCards();

        _isReady = true;
        Loaded += (_, _) =>
        {
            ApplyPinState();
            UpdateActiveEngineBadge();
            TxtSource?.Focus();
            if (!string.IsNullOrWhiteSpace(TxtSource?.Text))
            {
                TriggerTranslation();
            }
        };
        Activated += (_, _) =>
        {
            UpdateActiveEngineBadge();
            if (SyncEngineCards() && !string.IsNullOrWhiteSpace(TxtSource?.Text))
            {
                TriggerTranslation();
            }
        };
        Deactivated += (_, _) =>
        {
            // 未勾选置顶时，窗口失去焦点自动关闭
            if (!_isPinned && IsLoaded)
            {
                try { Close(); } catch { }
            }
        };
    }

    private bool SyncEngineCards()
    {
        var enabled = PreferencesStore.EnabledTranslationEngines;
        bool changed = _engineResults.Count != enabled.Count
            || !enabled.SequenceEqual(_engineResults.Select(r => r.EngineKey), StringComparer.OrdinalIgnoreCase);

        if (!changed) return false;

        var existingTexts = _engineResults.ToDictionary(r => r.EngineKey, r => r.TranslatedText, StringComparer.OrdinalIgnoreCase);
        _engineResults.Clear();
        foreach (var eng in enabled)
        {
            var (badge, hex) = AiTranslationService.GetEngineBadge(eng);
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            _engineResults.Add(new EngineResultItem
            {
                EngineKey = eng,
                BadgeText = badge,
                BadgeBrush = brush,
                EngineLabel = AiTranslationService.GetEngineDetailLabel(eng),
                TranslatedText = existingTexts.TryGetValue(eng, out var oldText) ? oldText : string.Empty
            });
        }
        return true;
    }

    private void UpdateActiveEngineBadge()
    {
        var enabled = PreferencesStore.EnabledTranslationEngines;
        if (TxtActiveEngineBadge != null)
        {
            TxtActiveEngineBadge.Text = enabled.Count == 1
                ? AiTranslationService.GetEngineDisplayName(enabled[0])
                : $"已启用 {enabled.Count} 个翻译引擎";
        }
    }

    public TranslationWindow(string sourceText) : this()
    {
        SetSourceText(sourceText);
    }

    public void SetSourceText(string text)
    {
        if (TxtSource == null) return;
        _debounceTimer?.Stop();
        TxtSource.Text = text ?? string.Empty;
        TxtSource.CaretIndex = TxtSource.Text.Length;
        if (TxtSourcePlaceholder != null)
        {
            TxtSourcePlaceholder.Visibility = string.IsNullOrEmpty(TxtSource.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        if (TxtCharCount != null)
        {
            TxtCharCount.Text = $"{TxtSource.Text.Length} 字";
        }
        if (IsLoaded && !string.IsNullOrWhiteSpace(TxtSource.Text))
        {
            _debounceTimer?.Stop();
            TriggerTranslation();
        }
    }

    public void SetSourceAndResult(string source, string? result)
    {
        if (TxtSource == null) return;
        TxtSource.Text = source ?? string.Empty;
        TxtSource.CaretIndex = TxtSource.Text.Length;
        if (TxtSourcePlaceholder != null)
        {
            TxtSourcePlaceholder.Visibility = string.IsNullOrEmpty(TxtSource.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        if (TxtCharCount != null)
        {
            TxtCharCount.Text = $"{TxtSource.Text.Length} 字";
        }
        SyncEngineCards();
        if (!string.IsNullOrWhiteSpace(result) && _engineResults.Count > 0)
        {
            _engineResults[0].TranslatedText = result;
        }
        else if (IsLoaded && !string.IsNullOrWhiteSpace(TxtSource.Text))
        {
            TriggerTranslation();
        }
    }

    private void TopBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void ApplyPinState()
    {
        Topmost = _isPinned;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(
                    hwnd,
                    _isPinned ? HWND_TOPMOST : HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }
        catch { }

        if (PinPath != null)
        {
            PinPath.Stroke = _isPinned
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 103, 192))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
            PinPath.Fill = _isPinned
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 219, 254))
                : System.Windows.Media.Brushes.Transparent;
        }
        if (BtnPin != null)
        {
            BtnPin.Background = _isPinned
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(224, 242, 254))
                : System.Windows.Media.Brushes.Transparent;
            BtnPin.ToolTip = _isPinned ? "已固定在最前（点击取消）" : "未固定（点击置顶）";
        }
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isPinned = !_isPinned;
        ApplyPinState();
        ModernToast.ShowInfo(_isPinned ? "翻译窗口已置顶" : "已取消窗口置顶");
    }

    private void BtnHistory_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            // 点击翻译窗口右上角历史记录：直接跳转到设置中心的历史记录->翻译分类，且复用已有设置窗口不重复打开 (解决需求 6)
            app.ShowPreferences(initialTabIsHistory: true, filterType: HistoryType.Translation);
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.ShowPreferences(initialTabIsHistory: false);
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
        else if (e.Key == Key.Enter && (Keyboard.Modifiers == ModifierKeys.Control || Keyboard.Modifiers == ModifierKeys.None))
        {
            TriggerTranslation();
        }
    }

    private void TxtSource_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady || TxtSource == null || _debounceTimer == null) return;

        string text = TxtSource.Text;
        if (TxtSourcePlaceholder != null)
        {
            TxtSourcePlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        }
        if (TxtCharCount != null)
        {
            TxtCharCount.Text = $"{text.Length} 字";
        }

        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void DebounceTimer_Tick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        TriggerTranslation();
    }

    private void Lang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || !IsLoaded) return;
        TriggerTranslation();
    }

    private void BtnSwap_Click(object sender, RoutedEventArgs e)
    {
        if (CmbSourceLang == null || CmbTargetLang == null) return;

        // 1. 将首个有效译文框内容替换到输入框后并翻译
        string currentResult = _engineResults
            .Select(r => r.TranslatedText?.Trim() ?? "")
            .FirstOrDefault(t => !string.IsNullOrEmpty(t) && t != "正在翻译中..." && !t.StartsWith("（"))
            ?? string.Empty;
        bool hasValidResult = !string.IsNullOrEmpty(currentResult);

        if (hasValidResult)
        {
            TxtSource.Text = currentResult;
            TxtSource.CaretIndex = TxtSource.Text.Length;
        }

        // 2. 互换语言选项
        string? srcName = (CmbSourceLang.SelectedItem as ComboBoxItem)?.Content?.ToString();
        string? tgtName = (CmbTargetLang.SelectedItem as ComboBoxItem)?.Content?.ToString();

        SelectLanguageInCombo(CmbSourceLang, tgtName, currentResult, true);
        SelectLanguageInCombo(CmbTargetLang, srcName, currentResult, false);

        // 3. 立即翻译
        TriggerTranslation();
    }

    private void SelectLanguageInCombo(ComboBox combo, string? targetLangName, string sampleText, bool isSource)
    {
        if (string.IsNullOrWhiteSpace(targetLangName) || targetLangName.Contains("自动"))
        {
            bool hasChinese = sampleText.Any(c => (c >= 0x4e00 && c <= 0x9fff) || (c >= 0x3400 && c <= 0x4dbf));
            string preferred = isSource ? (hasChinese ? "中文" : "英语") : (hasChinese ? "英语" : "中文");
            MatchComboItem(combo, preferred);
            return;
        }

        MatchComboItem(combo, targetLangName);
    }

    private static void MatchComboItem(ComboBox combo, string langKeyword)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Content != null)
            {
                string text = item.Content.ToString() ?? "";
                if (text.Contains(langKeyword.Replace(" (简体)", "").Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private string GetLangCode(string? langName, bool isSource, string text = "")
    {
        if (string.IsNullOrWhiteSpace(langName) || langName.Contains("自动"))
        {
            if (isSource) return "auto";

            // 检测到中文自动翻译为英文，检测到英文自动翻译为中文 (解决需求 3)
            bool hasChinese = !string.IsNullOrEmpty(text) && text.Any(c => (c >= 0x4e00 && c <= 0x9fff) || (c >= 0x3400 && c <= 0x4dbf));
            return hasChinese ? "en" : "zh-CN";
        }

        if (langName.Contains("中文")) return "zh-CN";
        if (langName.Contains("英语")) return "en";
        if (langName.Contains("日语")) return "ja";
        if (langName.Contains("韩语")) return "ko";
        if (langName.Contains("法语")) return "fr";
        if (langName.Contains("德语")) return "de";
        if (langName.Contains("俄语")) return "ru";
        if (langName.Contains("西班牙语")) return "es";
        return isSource ? "auto" : "zh-CN";
    }

    private async void TriggerTranslation()
    {
        if (!_isReady || TxtSource == null || CmbSourceLang == null || CmbTargetLang == null)
        {
            return;
        }

        UpdateActiveEngineBadge();
        SyncEngineCards();

        string text = TxtSource.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            foreach (var item in _engineResults) item.TranslatedText = string.Empty;
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        string sl = GetLangCode((CmbSourceLang.SelectedItem as ComboBoxItem)?.Content?.ToString(), true, text);
        string tl = GetLangCode((CmbTargetLang.SelectedItem as ComboBoxItem)?.Content?.ToString(), false, text);

        if (sl == tl && sl != "auto")
        {
            tl = (sl == "zh-CN") ? "en" : "zh-CN";
        }

        var cards = _engineResults.ToList();
        foreach (var item in cards)
        {
            item.TranslatedText = "正在翻译中...";
        }

        string? firstValidForHistory = null;
        var tasks = cards.Select(async card =>
        {
            try
            {
                string result = await AiTranslationService.TranslateWithEngineAsync(card.EngineKey, text, sl, tl, ct);
                if (ct.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(result))
                {
                    card.TranslatedText = result;
                    if (firstValidForHistory == null && !result.StartsWith("（"))
                    {
                        firstValidForHistory = result;
                    }
                }
                else
                {
                    card.TranslatedText = "（翻译接口繁忙或未配置有效密钥，请重试）";
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    card.TranslatedText = "（翻译遇到问题，请检查网络）";
                }
            }
        }).ToList();

        await Task.WhenAll(tasks);
        if (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(firstValidForHistory))
        {
            HistoryStore.Add(HistoryType.Translation, text, firstValidForHistory);
        }
    }

    private void BtnSpeakSource_Click(object sender, RoutedEventArgs e)
    {
        if (TxtSource != null) Speak(TxtSource.Text);
    }

    private void BtnSpeakEngineResult_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is EngineResultItem item)
        {
            Speak(item.TranslatedText);
        }
    }

    private void Speak(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            _synth ??= new SpeechSynthesizer();
            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(text);
        }
        catch { }
    }

    private void BtnCopySource_Click(object sender, RoutedEventArgs e)
    {
        if (TxtSource != null && !string.IsNullOrEmpty(TxtSource.Text))
        {
            try
            {
                Clipboard.SetText(TxtSource.Text);
                ModernToast.ShowSuccess("已复制原文");
            }
            catch { }
        }
    }

    private void BtnCopyEngineResult_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is EngineResultItem item && !string.IsNullOrEmpty(item.TranslatedText))
        {
            try
            {
                Clipboard.SetText(item.TranslatedText);
                ModernToast.ShowSuccess("已复制译文");
            }
            catch { }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        try
        {
            _debounceTimer?.Stop();
            _cts?.Cancel();
            _synth?.Dispose();
        }
        catch { }
    }
}
