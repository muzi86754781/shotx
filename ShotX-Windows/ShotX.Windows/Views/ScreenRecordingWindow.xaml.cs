using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ShotX.Windows.Core;

namespace ShotX.Windows.Views;

public partial class ScreenRecordingWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("winmm.dll", EntryPoint = "mciSendStringW", CharSet = CharSet.Unicode)]
    private static extern int mciSendString(string lpstrCommand, StringBuilder? lpstrReturnString, int uReturnLength, IntPtr hwndCallback);

    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private class ClickRipple
    {
        public int ScreenX { get; init; }
        public int ScreenY { get; init; }
        public DateTime CreatedAt { get; init; }
        public bool IsRightClick { get; init; }
    }

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _inputMonitorTimer;
    private readonly Stopwatch _stopwatch = new();
    private readonly object _rippleLock = new();
    private readonly List<ClickRipple> _activeRipples = new();

    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;
    private string? _captureError;
    private string _outputFile = string.Empty;
    private string _stamp = string.Empty;
    private string _targetDir = string.Empty;

    private Rectangle _captureBounds;
    private bool _isGif = false;
    private bool _enableMic = false;
    private bool _enableSpeaker = false;
    private bool _enableCursor = true;
    private bool _enableClickHighlight = false;
    private bool _audioRecordingActive = false;
    private bool _wasLeftDown = false;
    private bool _wasRightDown = false;
    private bool _recordingStarted = false;
    private bool _isStopping = false;
    private bool _savedToHistory = false;
    private WebcamOverlayWindow? _webcamWindow;

    public ScreenRecordingWindow()
    {
        InitializeComponent();

        var screen = ScreenCapture.GetCurrentMouseScreen();
        var (scaleX, scaleY) = ScreenCapture.GetMonitorDpiScale(screen.Bounds);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = (screen.Bounds.Left / scaleX) + ((screen.Bounds.Width / scaleX) - Width) / 2.0;
        Top = (screen.Bounds.Top / scaleY) + 32;

        _captureBounds = screen.Bounds;

        _uiTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _uiTimer.Tick += (_, _) =>
        {
            var elapsed = _stopwatch.Elapsed;
            int totalSec = (int)elapsed.TotalSeconds;
            int m = totalSec / 60;
            int s = totalSec % 60;
            TxtTimer.Text = $"{m:00}:{s:00}";
            DotRecording.Opacity = (elapsed.Milliseconds < 500) ? 1.0 : 0.3;
        };

        _inputMonitorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _inputMonitorTimer.Tick += (_, _) => PollMouseClickHighlight();

        SourceInitialized += (_, _) =>
        {
            try
            {
                if (Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 19041)
                {
                    var hwnd = new WindowInteropHelper(this).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
                    }
                }
            }
            catch { }
        };

        Loaded += (_, _) => StartRecordingSession();
    }

    public ScreenRecordingWindow(bool asGif, int width, int height) : this()
    {
        _isGif = asGif;
        TxtFormat.Text = asGif ? "GIF" : "MP4";
    }

    public ScreenRecordingWindow(bool asGif, Rectangle captureBounds) : this(asGif, captureBounds.Width, captureBounds.Height)
    {
        _captureBounds = captureBounds;
    }

    public ScreenRecordingWindow(
        bool asGif,
        Rectangle captureBounds,
        bool enableMic,
        bool enableSpeaker,
        bool enableCursor,
        bool enableClickHighlight,
        WebcamOverlayWindow? webcamWindow
    ) : this(asGif, captureBounds)
    {
        _enableMic = enableMic;
        _enableSpeaker = enableSpeaker;
        _enableCursor = enableCursor;
        _enableClickHighlight = enableClickHighlight;
        _webcamWindow = webcamWindow;
    }

    private void StartRecordingSession()
    {
        if (_recordingStarted) return;
        _recordingStarted = true;

        try
        {
            _targetDir = PreferencesStore.GetValidRecordDir();
            Directory.CreateDirectory(_targetDir);
            _stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string ext = _isGif ? ".gif" : ".mp4";
            _outputFile = Path.Combine(_targetDir, $"ShotX_Record_{_stamp}{ext}");

            if (!_isGif && (_enableMic || _enableSpeaker))
            {
                StartAudioCapture();
            }

            _stopwatch.Restart();
            _uiTimer.Start();
            _inputMonitorTimer.Start();

            _captureCts = new CancellationTokenSource();
            var ct = _captureCts.Token;
            _captureTask = Task.Run(() => CaptureLoop(ct), ct);
        }
        catch (Exception ex)
        {
            ModernToast.ShowError($"启动录屏失败: {ex.Message}");
            Close();
        }
    }

    private void StartAudioCapture()
    {
        try
        {
            mciSendString("close shotx_scr_audio", null, 0, IntPtr.Zero);
            int res = mciSendString("open new Type waveaudio Alias shotx_scr_audio", null, 0, IntPtr.Zero);
            if (res == 0)
            {
                mciSendString("record shotx_scr_audio", null, 0, IntPtr.Zero);
                _audioRecordingActive = true;
            }
        }
        catch
        {
        }
    }

    private void PollMouseClickHighlight()
    {
        if (!_enableClickHighlight) return;

        bool leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        bool rightDown = (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;

        lock (_rippleLock)
        {
            if ((leftDown && !_wasLeftDown) || (rightDown && !_wasRightDown))
            {
                if (GetCursorPos(out var pt) && _captureBounds.Contains(pt.X, pt.Y))
                {
                    _activeRipples.Add(new ClickRipple
                    {
                        ScreenX = pt.X,
                        ScreenY = pt.Y,
                        CreatedAt = DateTime.UtcNow,
                        IsRightClick = rightDown && !_wasRightDown
                    });
                }
            }

            _wasLeftDown = leftDown;
            _wasRightDown = rightDown;
            _activeRipples.RemoveAll(r => (DateTime.UtcNow - r.CreatedAt).TotalMilliseconds > 480);
        }
    }

    private long GetElapsedHns()
    {
        return (long)((_stopwatch.ElapsedTicks * 10_000_000.0) / Stopwatch.Frequency);
    }

    /// <summary>
    /// 后台实时流式抓帧与编码循环：
    /// 始终以真实墙钟时间差（nowHns - pendingTimeHns）作为每帧持续时长写入视频/GIF，
    /// 无帧数上限、内存恒定（仅保留当前 1 帧），确保录制 1 分钟以上视频时长与实际 1:1 完全一致。
    /// </summary>
    private void CaptureLoop(CancellationToken ct)
    {
        int targetIntervalMs = _isGif ? 100 : 50; // GIF: 10 FPS, MP4: 20 FPS
        long defaultFrameDurHns = targetIntervalMs * 10_000L;

        Mp4VideoWriter? mp4Writer = null;
        AnimatedGifWriter? gifWriter = null;
        Bitmap? pendingFrame = null;
        long pendingTimeHns = 0;
        long nextTickMs = 0;

        try
        {
            if (_isGif)
            {
                gifWriter = new AnimatedGifWriter(_outputFile, _captureBounds.Width, _captureBounds.Height);
            }
            else
            {
                mp4Writer = new Mp4VideoWriter(_outputFile, _captureBounds.Width, _captureBounds.Height, targetFps: 20);
            }

            while (!ct.IsCancellationRequested)
            {
                long nowHns = GetElapsedHns();
                Bitmap? fresh = CaptureCompositeFrame();

                if (fresh != null)
                {
                    if (pendingFrame != null)
                    {
                        long durHns = Math.Max(100_000L, nowHns - pendingTimeHns);
                        WriteEncodedFrame(mp4Writer, gifWriter, pendingFrame, pendingTimeHns, durHns);
                        pendingFrame.Dispose();
                    }

                    pendingFrame = fresh;
                    pendingTimeHns = nowHns;
                }

                nextTickMs += targetIntervalMs;
                long currentMs = _stopwatch.ElapsedMilliseconds;
                if (nextTickMs < currentMs)
                {
                    nextTickMs = currentMs;
                }
                int sleepMs = (int)Math.Max(1, nextTickMs - currentMs);

                try
                {
                    if (ct.WaitHandle.WaitOne(sleepMs))
                    {
                        break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _captureError = ex.Message;
        }
        finally
        {
            if (pendingFrame != null)
            {
                try
                {
                    long finalHns = GetElapsedHns();
                    long lastDurHns = Math.Max(defaultFrameDurHns, finalHns - pendingTimeHns);
                    WriteEncodedFrame(mp4Writer, gifWriter, pendingFrame, pendingTimeHns, lastDurHns);
                }
                catch { }
                finally
                {
                    pendingFrame.Dispose();
                }
            }

            try { mp4Writer?.Complete(); } catch (Exception ex) { _captureError ??= ex.Message; }
            try { gifWriter?.Complete(); } catch (Exception ex) { _captureError ??= ex.Message; }
            try { mp4Writer?.Dispose(); } catch { }
            try { gifWriter?.Dispose(); } catch { }
        }
    }

    private void WriteEncodedFrame(Mp4VideoWriter? mp4Writer, AnimatedGifWriter? gifWriter, Bitmap frame, long sampleTimeHns, long durationHns)
    {
        try
        {
            if (_isGif)
            {
                int delayMs = Math.Max(20, (int)Math.Round(durationHns / 10_000.0));
                gifWriter?.WriteFrame(frame, delayMs);
            }
            else
            {
                mp4Writer?.WriteFrame(frame, sampleTimeHns, durationHns);
            }
        }
        catch
        {
        }
    }

    private Bitmap? CaptureCompositeFrame()
    {
        try
        {
            var bmp = ScreenCapture.CaptureScreen(_captureBounds);

            ClickRipple[]? ripplesSnapshot = null;
            if (_enableClickHighlight)
            {
                lock (_rippleLock)
                {
                    if (_activeRipples.Count > 0)
                    {
                        ripplesSnapshot = _activeRipples.ToArray();
                    }
                }
            }

            if (_enableCursor || ripplesSnapshot != null)
            {
                using var g = Graphics.FromImage(bmp);
                g.SmoothingMode = SmoothingMode.AntiAlias;

                // 1. 绘制高亮鼠标点击波纹
                if (ripplesSnapshot != null)
                {
                    var now = DateTime.UtcNow;
                    foreach (var ripple in ripplesSnapshot)
                    {
                        double elapsed = (now - ripple.CreatedAt).TotalMilliseconds;
                        if (elapsed < 0 || elapsed > 480) continue;
                        double progress = elapsed / 480.0;
                        float radius = (float)(10.0 + progress * 26.0);
                        int alpha = Math.Max(0, Math.Min(255, (int)((1.0 - progress) * 210)));

                        float rx = ripple.ScreenX - _captureBounds.Left;
                        float ry = ripple.ScreenY - _captureBounds.Top;

                        var baseCol = ripple.IsRightClick
                            ? Color.FromArgb(alpha, 56, 189, 248)
                            : Color.FromArgb(alpha, 255, 214, 10);
                        var fillCol = Color.FromArgb(alpha / 3, baseCol.R, baseCol.G, baseCol.B);

                        using var fillBrush = new SolidBrush(fillCol);
                        using var ringPen = new Pen(baseCol, 3.0f);
                        g.FillEllipse(fillBrush, rx - radius, ry - radius, radius * 2, radius * 2);
                        g.DrawEllipse(ringPen, rx - radius, ry - radius, radius * 2, radius * 2);
                    }
                }

                // 2. 绘制鼠标光标箭头
                if (_enableCursor && GetCursorPos(out var curPt) && _captureBounds.Contains(curPt.X, curPt.Y))
                {
                    float cx = curPt.X - _captureBounds.Left;
                    float cy = curPt.Y - _captureBounds.Top;
                    PointF[] arrowPts =
                    {
                        new(cx, cy),
                        new(cx, cy + 17),
                        new(cx + 4.5f, cy + 13.2f),
                        new(cx + 7.8f, cy + 19.5f),
                        new(cx + 10.2f, cy + 18.2f),
                        new(cx + 6.9f, cy + 12.0f),
                        new(cx + 12.2f, cy + 12.0f)
                    };
                    using var cursorFill = new SolidBrush(Color.White);
                    using var cursorBorder = new Pen(Color.FromArgb(230, 20, 20, 24), 1.6f) { LineJoin = LineJoin.Round };
                    g.FillPolygon(cursorFill, arrowPts);
                    g.DrawPolygon(cursorBorder, arrowPts);
                }
            }

            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        await StopAndFinalizeAsync(showToast: true);
        Close();
    }

    private async Task StopAndFinalizeAsync(bool showToast)
    {
        if (_isStopping) return;
        _isStopping = true;

        _uiTimer.Stop();
        _inputMonitorTimer.Stop();
        Hide();

        if (_webcamWindow != null)
        {
            try { _webcamWindow.Close(); } catch { }
            _webcamWindow = null;
        }

        if (_audioRecordingActive)
        {
            try
            {
                string audioPath = Path.Combine(_targetDir, $"ShotX_Record_{_stamp}_Audio.wav");
                mciSendString("stop shotx_scr_audio", null, 0, IntPtr.Zero);
                mciSendString($"save shotx_scr_audio \"{audioPath}\"", null, 0, IntPtr.Zero);
                mciSendString("close shotx_scr_audio", null, 0, IntPtr.Zero);
            }
            catch
            {
            }
            _audioRecordingActive = false;
        }

        try
        {
            _captureCts?.Cancel();
            if (_captureTask != null)
            {
                await _captureTask;
            }
        }
        catch
        {
        }

        _stopwatch.Stop();
        int totalSeconds = Math.Max(1, (int)Math.Round(_stopwatch.Elapsed.TotalSeconds));

        try
        {
            try { _captureCts?.Dispose(); } catch { }
            _captureCts = null;

            if (!string.IsNullOrEmpty(_captureError))
            {
                if (showToast)
                {
                    ModernToast.ShowError($"保存录屏文件失败: {_captureError}");
                }
                return;
            }

            if (!_savedToHistory && !string.IsNullOrEmpty(_outputFile) && File.Exists(_outputFile))
            {
                _savedToHistory = true;
                HistoryStore.Add(HistoryType.ScreenRecord, _outputFile, $"屏幕录制 ({(_isGif ? "GIF" : "MP4")}) - 耗时 {totalSeconds} 秒");
                if (showToast)
                {
                    ModernToast.ShowSuccess($"录屏已保存 ({totalSeconds} 秒): {Path.GetFileName(_outputFile)}");
                }
            }
        }
        catch (Exception ex)
        {
            if (showToast)
            {
                ModernToast.ShowError($"保存录屏文件失败: {ex.Message}");
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_isStopping)
        {
            _ = StopAndFinalizeAsync(showToast: false);
        }
    }
}
