using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// Edge 式下载中心：工具栏图标 + 进度环 + 单个弹出面板。
/// WebView2 的下载全部接管（Handled = true），才能拿到进度去驱动进度环。
/// </summary>
public sealed partial class MainWindow
{
    private const int MaxDownloadHistory = 200;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _flashTimer;

    private static readonly string[] RiskyExtensions =
    {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".scr", ".vbs", ".js", ".jar", ".com",
    };

    private readonly ObservableCollection<DownloadItem> _downloads = new();
    private readonly Dictionary<DownloadItem, CoreWebView2DownloadOperation> _operations = new();
    private readonly HashSet<string> _reservedPaths = new(StringComparer.OrdinalIgnoreCase);
    private int _unseenCompleted;

    /// <summary>下载目录：设置里指定过且目录存在就用它，否则用系统"下载"文件夹。</summary>
    private static string DownloadFolder
    {
        get
        {
            var custom = BrowserStore.Settings.DownloadFolder;
            if (!string.IsNullOrWhiteSpace(custom) && Directory.Exists(custom))
                return custom;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    /// <summary>设置页里改了目录后刷新一下提示文字。</summary>
    private void UpdateDownloadFolderHint()
    {
        try
        {
            if (DownloadEmpty is not null && _downloads.Count == 0)
                DownloadEmpty.Text = "还没有下载 · " + DownloadFolder;
        }
        catch
        {
            // 面板还没建起来时忽略
        }
    }

    private static string DownloadHistoryFile => AppPaths.File("downloads.json");

    private static string DownloadLogFile => AppPaths.File("downloads.log");

    private static void Log(string message)
    {
        try
        {
            var file = DownloadLogFile;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.AppendAllText(file, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响功能
        }
    }

    private void InitDownloads()
    {
        DownloadList.ItemsSource = _downloads;
        LoadDownloadHistory();
        DownloadFlyout.Opened += (_, _) =>
        {
            _unseenCompleted = 0;
            UpdateDownloadUi();
        };
        UpdateDownloadUi();
    }

    // ───────────────────── WebView2 事件 ─────────────────────

    private async void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs e)
    {
        Log($"DownloadStarting 进入: ResultFilePath='{e.ResultFilePath}'");
        // 拿 deferral：确认弹窗要等用户点，期间下载先挂住。
        var deferral = e.GetDeferral();
        try
        {
            var op = e.DownloadOperation;

            // 记住"这个 URL 在下载"，错误页那边据此判断 ABORTED 是下载引起的
            NoteRecentDownload(op?.Uri);
            // 同一标签：下载引起的导航中断（ABORTED/RESET）在几秒内都不该弹错误页。
            // GitHub Release 的附件是 302 到 release-assets.githubusercontent.com，
            // 失败时 tab.Address 还是旧页面地址，单靠 URL 比对会漏，这里直接按下载事件打时间窗。
            // sender 是 WinRT 事件给的 CoreWebView2 包装，和 tab.Core 的包装引用不一定 ReferenceEquals
            // （日志里实测 dlTab=False），所以对所有标签打时间窗；8 秒足够覆盖这次导航中断。
            var dlUntil = DateTime.UtcNow.AddSeconds(8);
            foreach (var tt in _tabs)
            {
                tt.SuppressNetworkErrorUntil = dlUntil;
            }
            Log($"  DownloadOperation: {(op is null ? "null" : "ok")} uri={op?.Uri}");

            var suggested = string.IsNullOrWhiteSpace(e.ResultFilePath)
                ? "download"
                : Path.GetFileName(e.ResultFilePath);
            suggested = SanitizeFileName(suggested);

            var host = "网页下载";
            try
            {
                if (!string.IsNullOrEmpty(op?.Uri) && Uri.TryCreate(op.Uri, UriKind.Absolute, out var uri))
                    host = uri.Host;
            }
            catch
            {
                // 拿不到主机名就用兜底文案
            }

            Directory.CreateDirectory(DownloadFolder);
            var target = ReserveUniquePath(Path.Combine(DownloadFolder, suggested));

            e.Handled = true;
            e.ResultFilePath = target;

            if (RiskyExtensions.Contains(Path.GetExtension(suggested).ToLowerInvariant()))
            {
                // 不再弹 ContentDialog，改在灵动岛里问「仍然下载 / 取消」
                var go = await IslandAskRiskyDownloadAsync(suggested);
                if (!go)
                {
                    e.Cancel = true;
                    _reservedPaths.Remove(target);
                    return;
                }
            }

            var item = new DownloadItem(Path.GetFileName(target), host, target);
            HookOperation(item, op);
            _downloads.Insert(0, item);
            TrimDownloadHistory();
            UpdateDownloadUi();
            PopElement(DownloadBtn);
            Log($"  已加入列表: {item.FileName} -> {target}");
        }
        catch (Exception ex)
        {
            Log($"  启动失败: {ex}");
            Debug.WriteLine($"[下载] 启动失败: {ex}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void HookOperation(DownloadItem item, CoreWebView2DownloadOperation? op)
    {
        if (op is null)
        {
            item.SetStatus(DownloadStatus.Interrupted, "无法获取任务");
            return;
        }

        _operations[item] = op;

        op.BytesReceivedChanged += (_, _) =>
        {
            try
            {
                item.UpdateProgress(op.BytesReceived, op.TotalBytesToReceive);
                UpdateDownloadUi();
                IslandRefreshDownloads();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[下载] 进度事件: {ex.Message}");
            }
        };

        op.StateChanged += (_, _) =>
        {
            try
            {
                Log($"  StateChanged -> {op.State} canResume={op.CanResume} bytes={op.BytesReceived}/{op.TotalBytesToReceive}");
                switch (op.State)
                {
                    case CoreWebView2DownloadState.InProgress:
                        item.SetResumable(op.CanResume);
                        break;

                    case CoreWebView2DownloadState.Completed:
                        item.UpdateProgress(
                            op.TotalBytesToReceive > 0 ? op.TotalBytesToReceive : op.BytesReceived,
                            op.TotalBytesToReceive);
                        item.SetStatus(DownloadStatus.Completed);
                        _operations.Remove(item);
                        SaveDownloadHistory();
                        FlashCompletedGlyph();
                        IslandDownloadCompleted(item);
                        if (DownloadFlyout.IsOpen != true)
                        {
                            _unseenCompleted++;
                            // 灵动岛会播报"下载完成"，这里不再弹按钮，避免两个地方同时抢注意力
                            if (!IslandEnabled)
                            {
                                PopElement(DownloadBtn);
                            }
                        }
                        break;

                    default:
                        var reasonText = op.InterruptReason.ToString();
                        var pausedByUser = item.IsPaused
                            || reasonText.Contains("UserPaused", StringComparison.OrdinalIgnoreCase);
                        Log($"    分支判断: reason='{reasonText}' IsPaused={item.IsPaused} pausedByUser={pausedByUser} canResume={op.CanResume}");

                        // 取消要最先判断：被取消时 IsPaused 可能还是 true，不能落到"已暂停"分支。
                        if (reasonText.Contains("UserCanceled", StringComparison.OrdinalIgnoreCase))
                        {
                            item.SetStatus(DownloadStatus.Cancelled, null, false);
                            _operations.Remove(item);
                            _reservedPaths.Remove(item.FilePath);
                            DeletePartialFile(item.FilePath);
                            SaveDownloadHistory();
                            IslandDownloadStopped(item, "下载已取消");
                            break;
                        }

                        if (pausedByUser && op.CanResume)
                        {
                            // WebView2 把"暂停"报成 Interrupted + UserPaused。
                            // 用户自己按的暂停，界面上就该显示"已暂停"，不是"已中断"。
                            item.SetStatus(DownloadStatus.InProgress);
                            item.SetPaused(true);
                            IslandRefreshDownloads();
                            break;
                        }

                        item.SetStatus(
                            op.CanResume ? DownloadStatus.Interrupted : DownloadStatus.Cancelled,
                            op.InterruptReason == CoreWebView2DownloadInterruptReason.None
                                ? null
                                : op.InterruptReason.ToString(),
                            op.CanResume);
                        _operations.Remove(item);
                        if (item.Status == DownloadStatus.Cancelled) DeletePartialFile(item.FilePath);
                        SaveDownloadHistory();
                        IslandDownloadStopped(item, item.Status == DownloadStatus.Cancelled ? "下载失败" : "下载已中断");
                        break;
                }
                UpdateDownloadUi();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[下载] 状态事件: {ex.Message}");
            }
        };
    }

    // ───────────────────── 面板交互 ─────────────────────

    /// <summary>
    /// 下载完成时在下载图标上闪一下对勾：淡入 + 轻弹放大再回落。
    /// 用 DispatcherQueueTimer 手搓，不依赖 Storyboard（局部变量的 Storyboard
    /// 会被回收，动画只走第一帧就停住——实测踩过）。
    /// </summary>
    private void FlashCompletedGlyph()
    {
        try
        {
            var total = 1600.0;
            var start = DateTime.UtcNow;
            DownloadDoneGlyph.Opacity = 0;
            Log($"  FlashCompletedGlyph: 开始 (size={DownloadDoneGlyph.ActualWidth}x{DownloadDoneGlyph.ActualHeight})");

            _flashTimer?.Stop();
            var timer = DispatcherQueue.CreateTimer();
            _flashTimer = timer;
            timer.Interval = TimeSpan.FromMilliseconds(15);
            var ticked = 0;
            timer.Tick += (_, _) =>
            {
                if (ticked++ == 0) Log($"  FlashCompletedGlyph: 第一帧 opacity={DownloadDoneGlyph.Opacity}");
                var t = (DateTime.UtcNow - start).TotalMilliseconds;
                if (t >= total)
                {
                    Log($"  FlashCompletedGlyph: 结束 (共 {ticked} 帧)");
                    DownloadDoneGlyph.Opacity = 0;
                    DownloadIcon.Opacity = 1;
                    DownloadDoneScale.ScaleX = 1;
                    DownloadDoneScale.ScaleY = 1;
                    timer.Stop();
                    return;
                }

                DownloadDoneGlyph.Opacity = t < 180
                    ? t / 180.0
                    : t > 1100
                        ? Math.Max(0, 1 - (t - 1100) / 500.0)
                        : 1;

                // 对勾和箭头叠在一起看着脏，所以对勾一出来就把箭头淡掉：
                // 效果是"下载图标整体变成绿色对勾"。
                DownloadIcon.Opacity = DownloadDoneGlyph.Opacity > 0.15 ? 0.0 : 1.0;

                double scale;
                if (t < 260)
                {
                    scale = 0.6 + (1.18 - 0.6) * EaseOutCubic(t / 260.0);
                }
                else if (t < 460)
                {
                    scale = 1.18 - 0.18 * EaseOutCubic((t - 260) / 200.0);
                }
                else
                {
                    scale = 1.0;
                }

                DownloadDoneScale.ScaleX = scale;
                DownloadDoneScale.ScaleY = scale;
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 完成动画失败: {ex.Message}");
        }
    }

    private static double EaseOutCubic(double x)
    {
        x = Math.Clamp(x, 0, 1);
        var p = 1 - x;
        return 1 - (p * p * p);
    }

    private void DownloadAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DownloadItem item) return;

        switch (item.Status)
        {
            case DownloadStatus.InProgress:
                // 这个按钮只管"取消"，暂停/继续交给左边的按钮。
                if (_operations.TryGetValue(item, out var running)) running.Cancel();
                break;

            case DownloadStatus.Interrupted:
                if (_operations.TryGetValue(item, out var broken)) broken.Cancel();
                ForgetDownload(item);
                break;

            case DownloadStatus.Completed:
                RevealInFolder(item.FilePath);
                break;

            case DownloadStatus.Cancelled:
                ForgetDownload(item);
                break;
        }
        UpdateDownloadUi();
    }

    // 暂停/继续：单独一个按钮，跟"取消"分开
    private void DownloadPause_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DownloadItem item) return;
        if (!_operations.TryGetValue(item, out var op)) return;

        // 注意：暂停时 op.State 也是 Interrupted，所以判断"要不要恢复"
        // 只能靠 item.IsPaused / item.CanResume，不能看 op.State。
        var shouldResume = item.IsPaused || item.Status == DownloadStatus.Interrupted;
        if (shouldResume)
        {
            if (!op.CanResume) return;
            op.Resume();
            item.SetPaused(false);
            item.SetStatus(DownloadStatus.InProgress);
        }
        else
        {
            op.Pause();
            item.SetPaused(true);
        }

        UpdateDownloadUi();
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        var running = _downloads.Where(d => d.Status == DownloadStatus.InProgress).ToList();
        if (running.Count == 0) return;

        var shouldPause = running.Any(d => !d.IsPaused);
        foreach (var item in running)
        {
            if (!_operations.TryGetValue(item, out var op)) continue;
            if (shouldPause && !item.IsPaused)
            {
                op.Pause();
                item.SetPaused(true);
            }
            else if (!shouldPause && item.IsPaused)
            {
                op.Resume();
                item.SetPaused(false);
            }
        }
        UpdateDownloadUi();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        ClearCompletedDownloads();
    }

    /// <summary>清掉已结束（完成/取消/失败）的下载记录，进行中的保留。</summary>
    private void ClearCompletedDownloads()
    {
        foreach (var item in _downloads.Where(d => d.Status != DownloadStatus.InProgress).ToList())
            _downloads.Remove(item);
        SaveDownloadHistory();
        UpdateDownloadUi();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DownloadFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DownloadFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 打开目录失败: {ex.Message}");
        }
    }

    private void DownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowDownloadPanel();
    }

    /// <summary>
    /// 窗口窄的时候面板不能按 420 硬撑，否则会被窗口右边裁掉。
    /// 每次弹出前按当前窗口宽度算一次。
    /// </summary>
    private void ShowDownloadPanel()
    {
        var available = RootGrid.ActualWidth - 32;
        DownloadPanel.Width = Math.Max(260, Math.Min(420, available));
        DownloadBtn.Flyout?.ShowAt(DownloadBtn);
    }

    private void ForgetDownload(DownloadItem item)
    {
        _operations.Remove(item);
        _downloads.Remove(item);
        _reservedPaths.Remove(item.FilePath);
        SaveDownloadHistory();
    }

    // ───────────────────── 界面状态 ─────────────────────

    private void UpdateDownloadUi()
    {
        var running = _downloads.Where(d => d.Status == DownloadStatus.InProgress).ToList();

        if (DownloadEmpty is not null)
            DownloadEmpty.Visibility = _downloads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (DownloadRing is not null)
        {
            var active = running.Count > 0;
            DownloadRing.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            DownloadRing.IsActive = active;
            if (active)
            {
                double total = 0, done = 0;
                foreach (var item in running)
                {
                    total += Math.Max(item.TotalBytes, item.ReceivedBytes);
                    done += item.ReceivedBytes;
                }
                // 总体进度：多个任务按字节加权，看起来就是一个环在稳步走。
                DownloadRing.IsIndeterminate = total <= 0;
                DownloadRing.Value = total > 0 ? Math.Clamp(done * 100.0 / total, 0, 100) : 0;
            }
        }

        if (DownloadBadge is not null)
            DownloadBadge.Visibility = _unseenCompleted > 0 && running.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        if (PauseAllBtn is not null) PauseAllBtn.IsEnabled = running.Count > 0;
        if (ClearAllBtn is not null)
            ClearAllBtn.IsEnabled = _downloads.Any(d => d.Status != DownloadStatus.InProgress);
    }

    // 图标按一下"弹"的反馈，纯装饰，但点起来有回应。
    private static void PopElement(FrameworkElement element)
    {
        try
        {
            if (element.RenderTransform is not ScaleTransform scale)
            {
                scale = new ScaleTransform();
                element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                element.RenderTransform = scale;
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var storyboard = new Storyboard();
            foreach (var property in new[] { "ScaleX", "ScaleY" })
            {
                var animation = new DoubleAnimationUsingKeyFrames();
                animation.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = 1.0,
                });
                animation.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)),
                    Value = 1.16,
                    EasingFunction = ease,
                });
                animation.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)),
                    Value = 1.0,
                    EasingFunction = ease,
                });
                Storyboard.SetTarget(animation, scale);
                Storyboard.SetTargetProperty(animation, property);
                storyboard.Children.Add(animation);
            }
            storyboard.Begin();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 动画: {ex.Message}");
        }
    }

    // ───────────────────── 文件 / 路径 ─────────────────────

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "download";
        return cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }

    private string ReserveUniquePath(string desired)
    {
        var directory = Path.GetDirectoryName(desired) ?? DownloadFolder;
        var name = Path.GetFileNameWithoutExtension(desired);
        var ext = Path.GetExtension(desired);
        var candidate = desired;
        var index = 1;
        while (File.Exists(candidate) || _reservedPaths.Contains(candidate))
            candidate = Path.Combine(directory, $"{name} ({index++}){ext}");
        _reservedPaths.Add(candidate);
        return candidate;
    }

    private static void RevealInFolder(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 定位文件失败: {ex.Message}");
        }
    }

    // 取消的下载会留下写了一半的文件，直接清掉，别让用户以为下好了。
    private static void DeletePartialFile(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                Log($"  已删除残缺文件: {path}");
                return;
            }
            catch (IOException)
            {
                // WebView2 可能还握着句柄，等一会儿再试
                System.Threading.Thread.Sleep(120);
            }
            catch (Exception ex)
            {
                Log($"  删除残缺文件失败: {ex.Message}");
                return;
            }
        }
    }

    // ───────────────────── 历史 ─────────────────────

    private sealed class DownloadHistoryEntry
    {
        public string FileName { get; set; } = "";
        public string Host { get; set; } = "";
        public string FilePath { get; set; } = "";
        public long TotalBytes { get; set; }
        public DateTime FinishedAtUtc { get; set; }
    }

    private void SaveDownloadHistory()
    {
        try
        {
            var entries = _downloads
                .Where(d => d.Status == DownloadStatus.Completed)
                .Take(MaxDownloadHistory)
                .Select(d => new DownloadHistoryEntry
                {
                    FileName = d.FileName,
                    Host = d.Host,
                    FilePath = d.FilePath,
                    TotalBytes = d.TotalBytes > 0 ? d.TotalBytes : d.ReceivedBytes,
                    FinishedAtUtc = d.FinishedAt == default ? DateTime.UtcNow : d.FinishedAt,
                })
                .ToList();

            var file = DownloadHistoryFile;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 存历史失败: {ex.Message}");
        }
    }

    private void LoadDownloadHistory()
    {
        try
        {
            var file = DownloadHistoryFile;
            if (!File.Exists(file)) return;

            var entries = JsonSerializer.Deserialize<List<DownloadHistoryEntry>>(File.ReadAllText(file));
            if (entries is null) return;

            foreach (var entry in entries.Take(MaxDownloadHistory))
            {
                var size = entry.TotalBytes;
                if (size <= 0)
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(entry.FilePath) && File.Exists(entry.FilePath))
                            size = new FileInfo(entry.FilePath).Length;
                    }
                    catch
                    {
                        // 拿不到大小就显示 0 B
                    }
                }

                var item = new DownloadItem(entry.FileName, string.IsNullOrWhiteSpace(entry.Host) ? "历史记录" : entry.Host, entry.FilePath);
                item.RestoreCompleted(size, entry.FinishedAtUtc);
                _downloads.Add(item);
                if (!string.IsNullOrWhiteSpace(entry.FilePath)) _reservedPaths.Add(entry.FilePath);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[下载] 读历史失败: {ex.Message}");
        }
    }

    private void TrimDownloadHistory()
    {
        var finished = _downloads.Where(d => d.Status != DownloadStatus.InProgress).ToList();
        if (finished.Count <= MaxDownloadHistory) return;
        foreach (var item in finished.Skip(MaxDownloadHistory).ToList())
            _downloads.Remove(item);
    }
}
