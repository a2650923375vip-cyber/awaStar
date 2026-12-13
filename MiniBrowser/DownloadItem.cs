using System;
using System.ComponentModel;
using System.IO;
using Microsoft.UI.Xaml;

namespace MiniBrowser;

public enum DownloadStatus
{
    InProgress,
    Completed,
    Interrupted,
    Cancelled,
}

/// <summary>
/// 一条下载任务的视图模型。所有 <c>{Binding}</c> 用到的都是这里的属性，
/// 每次变化只推一次 PropertyChanged，界面（进度环 / 文字 / 按钮）跟着走。
/// </summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    private static readonly string[] StaticNames =
    {
        nameof(IconGlyph), nameof(FileName), nameof(MetaText), nameof(Progress),
        nameof(IsRunning), nameof(RingIndeterminate), nameof(RingVisibility),
        nameof(DoneVisibility), nameof(ErrorVisibility), nameof(ActionVisibility),
        nameof(ActionGlyph), nameof(ActionTooltip),
        nameof(PauseVisibility), nameof(PauseGlyph), nameof(PauseTooltip),
    };

    private double _speedBps;
    private long _lastBytes;
    private DateTime _lastTickUtc;
    private DateTime _lastUiUtc;

    public DownloadItem(string fileName, string host, string filePath)
    {
        FileName = fileName;
        _host = host;
        FilePath = filePath;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string FileName { get; }
    public string FilePath { get; }

    private string _host;
    public string Host => _host;

    public DownloadStatus Status { get; private set; } = DownloadStatus.InProgress;
    public bool IsPaused { get; private set; }
    public bool CanResume { get; private set; }
    public long TotalBytes { get; private set; }
    public long ReceivedBytes { get; private set; }
    public DateTime FinishedAt { get; private set; }
    public string? FailReason { get; private set; }

    // ── 绑定属性 ──────────────────────────────────────────────

    public string IconGlyph => ExtensionGlyph(FileName);

    public double Progress => TotalBytes > 0
        ? Math.Clamp(ReceivedBytes * 100.0 / TotalBytes, 0, 100)
        : 0;

    public bool IsRunning => Status == DownloadStatus.InProgress;
    public bool RingIndeterminate => TotalBytes <= 0;

    public Visibility RingVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DoneVisibility => Status == DownloadStatus.Completed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorVisibility => Status == DownloadStatus.Interrupted ? Visibility.Visible : Visibility.Collapsed;

    // 已取消的那条也要留一个按钮，用来把它从列表里移掉。
    public Visibility ActionVisibility => Visibility.Visible;

    public string ActionGlyph => Status switch
    {
        DownloadStatus.Completed => "\uE8B7",
        _ => "\uE711",
    };

    public string ActionTooltip => Status switch
    {
        DownloadStatus.Completed => "在文件夹中显示",
        DownloadStatus.Cancelled => "从列表移除",
        _ => "取消下载",
    };

    // 暂停/继续是单独一个按钮，跟"取消"分开——Edge 也是这样，不然一个按钮
    // 又要暂停又要取消，图标和动作必然对不上。
    public Visibility PauseVisibility =>
        Status == DownloadStatus.InProgress || (Status == DownloadStatus.Interrupted && CanResume)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string PauseGlyph => IsPaused ? "\uE768" : "\uE769";
    public string PauseTooltip => IsPaused ? "继续" : "暂停";

    public string MetaText
    {
        get
        {
            switch (Status)
            {
                case DownloadStatus.InProgress:
                {
                    var text = IsPaused ? "已暂停  " + FormatBytes(ReceivedBytes) : FormatBytes(ReceivedBytes);
                    if (TotalBytes > 0)
                    {
                        text += " / " + FormatBytes(TotalBytes);
                        text += "  ·  " + (int)Progress + "%";
                    }
                    if (!IsPaused && _speedBps > 1024)
                    {
                        text += "  ·  " + FormatBytes((long)_speedBps) + "/s";
                        if (TotalBytes > ReceivedBytes)
                        {
                            var seconds = (TotalBytes - ReceivedBytes) / _speedBps;
                            text += "  ·  " + FormatEta(seconds);
                        }
                    }
                    return text;
                }
                case DownloadStatus.Completed:
                    return FormatBytes(TotalBytes > 0 ? TotalBytes : ReceivedBytes)
                        + "  ·  " + Host
                        + (FinishedAt == default ? "" : "  ·  " + FinishedAt.ToLocalTime().ToString("HH:mm"));
                case DownloadStatus.Interrupted:
                    return "已中断" + (string.IsNullOrWhiteSpace(FailReason) ? "" : "  ·  " + FailReason) + "  ·  " + Host;
                default:
                    return "已取消  ·  " + Host;
            }
        }
    }

    // ── 状态更新 ──────────────────────────────────────────────

    public void SetHost(string host)
    {
        _host = host;
        RaiseAll();
    }

    public void UpdateProgress(long received, long total)
    {
        var now = DateTime.UtcNow;
        ReceivedBytes = Math.Max(received, 0);
        if (total > 0) TotalBytes = total;

        if (_lastTickUtc == default)
        {
            _lastTickUtc = now;
            _lastBytes = ReceivedBytes;
        }
        else
        {
            var dt = (now - _lastTickUtc).TotalSeconds;
            if (dt >= 0.4)
            {
                var instant = (ReceivedBytes - _lastBytes) / dt;
                _speedBps = _speedBps <= 0 ? instant : (_speedBps * 0.6) + (instant * 0.4);
                _lastBytes = ReceivedBytes;
                _lastTickUtc = now;
            }
        }

        // 界面刷新压到 ~11fps：数字不乱跳，进度环看起来是平滑推进的。
        if ((now - _lastUiUtc).TotalMilliseconds >= 90)
        {
            _lastUiUtc = now;
            RaiseAll();
        }
    }

    public void SetStatus(DownloadStatus status, string? reason = null, bool canResume = false)
    {
        Status = status;
        CanResume = canResume;
        FailReason = reason;
        if (status != DownloadStatus.InProgress)
        {
            IsPaused = false;
            _speedBps = 0;
            FinishedAt = DateTime.UtcNow;
            if (status == DownloadStatus.Completed)
            {
                // 服务器没给 Content-Length 时，用实际收到的字节数当最终大小。
                if (TotalBytes <= 0) TotalBytes = ReceivedBytes;
                else ReceivedBytes = TotalBytes;
            }
        }
        RaiseAll();
    }

    public void SetPaused(bool paused)
    {
        if (IsPaused == paused) return;
        IsPaused = paused;
        if (paused) _speedBps = 0;
        RaiseAll();
    }

    public void SetResumable(bool canResume)
    {
        if (CanResume == canResume) return;
        CanResume = canResume;
        RaiseAll();
    }

    public void RestoreCompleted(long totalBytes, DateTime finishedAtUtc)
    {
        TotalBytes = totalBytes;
        ReceivedBytes = totalBytes;
        FinishedAt = finishedAtUtc;
        Status = DownloadStatus.Completed;
        RaiseAll();
    }

    private void RaiseAll()
    {
        var handler = PropertyChanged;
        if (handler is null) return;
        foreach (var name in StaticNames) handler(this, new PropertyChangedEventArgs(name));
    }

    // ── 小工具 ────────────────────────────────────────────────

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    private static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "剩 0 秒";
        if (seconds < 60) return $"剩 {Math.Max(1, (int)seconds)} 秒";
        if (seconds < 3600) return $"剩 {(int)(seconds / 60)} 分";
        return $"剩 {(int)(seconds / 3600)} 小时{(int)((seconds % 3600) / 60)} 分";
    }

    private static string ExtensionGlyph(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".flv" => "\uE714",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" => "\uEB9F",
            ".mp3" or ".flac" or ".wav" or ".m4a" or ".aac" or ".ogg" => "\uE8D6",
            _ => "\uE8A5",
        };
    }
}
