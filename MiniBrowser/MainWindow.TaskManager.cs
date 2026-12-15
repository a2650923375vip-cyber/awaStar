using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace MiniBrowser;

/// <summary>
/// Edge 风格的浏览器任务管理器：把 WebView2 的进程/帧快照按标签页、子帧、浏览器进程列成表，
/// 每秒刷新一次内存和 CPU 占用；选中标签页或子帧后可以结束任务。
/// </summary>
public sealed partial class MainWindow
{
    private sealed class TaskManagerRow
    {
        public string Key { get; init; } = "";
        public string Badge { get; init; } = "?";
        public Windows.UI.Color BadgeColor { get; init; } = Microsoft.UI.Colors.Gray;
        public string Name { get; set; } = "";
        public string Detail { get; set; } = "";
        public string MemoryText { get; set; } = "—";
        public string CpuText { get; set; } = "—";
        public string NetworkText { get; set; } = "—";
        public string PidText { get; set; } = "—";
        public int Pid { get; set; }
        public BrowserTab? Tab { get; init; }
        public bool CanEnd => Tab is not null;
    }

    private sealed class TaskManagerRowVisuals
    {
        public ListViewItem Item { get; init; } = null!;
        public SolidColorBrush BadgeBrush { get; init; } = null!;
        public TextBlock BadgeText { get; init; } = null!;
        public TextBlock NameText { get; init; } = null!;
        public TextBlock DetailText { get; init; } = null!;
        public TextBlock MemoryText { get; init; } = null!;
        public TextBlock CpuText { get; init; } = null!;
        public TextBlock NetworkText { get; init; } = null!;
        public TextBlock PidText { get; init; } = null!;
    }

    private Grid? _taskManagerLayer;
    private Border? _taskManagerCard;
    private TextBlock? _taskManagerTitle;
    private TextBlock? _taskManagerSubtitle;
    private TextBlock? _taskManagerStatus;
    private TextBox? _taskManagerSearch;
    private ListView? _taskManagerList;
    private Button? _taskManagerRefreshBtn;
    private Button? _taskManagerEndBtn;
    private Button? _taskManagerCloseBtn;
    private TextBlock? _taskManagerColTask;
    private TextBlock? _taskManagerColMemory;
    private TextBlock? _taskManagerColCpu;
    private TextBlock? _taskManagerColNetwork;
    private TextBlock? _taskManagerColPid;
    private DispatcherQueueTimer? _taskManagerTimer;
    private bool _taskManagerRefreshing;
    private bool _taskManagerRebuilding;
    private string? _taskManagerSelectedKey;
    private List<TaskManagerRow> _taskManagerRows = new();
    private readonly Dictionary<string, TaskManagerRowVisuals> _taskManagerVisuals = new();
    private readonly List<string> _taskManagerShownKeys = new();
    private ListViewItem? _taskManagerEmptyItem;
    private Dictionary<int, TimeSpan> _taskManagerCpuSamples = new();
    private DateTime _taskManagerLastSampleUtc = DateTime.UtcNow;

    private static Windows.UI.Color TaskManagerColor(byte r, byte g, byte b)
        => Microsoft.UI.ColorHelper.FromArgb(255, r, g, b);

    private void BuildTaskManagerUi()
    {
        _taskManagerTitle = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
        };
        _taskManagerSubtitle = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.62,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var titleStack = new StackPanel { Spacing = 0 };
        titleStack.Children.Add(_taskManagerTitle);
        titleStack.Children.Add(_taskManagerSubtitle);

        _taskManagerCloseBtn = new Button
        {
            Padding = new Thickness(8, 4, 8, 4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
        };
        _taskManagerCloseBtn.Click += (_, _) => HideTaskManager();

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(titleStack);
        Grid.SetColumn(_taskManagerCloseBtn, 1);
        header.Children.Add(_taskManagerCloseBtn);

        _taskManagerSearch = new TextBox
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        _taskManagerSearch.TextChanged += (_, _) => RebuildTaskManagerItems();
        _taskManagerSearch.KeyDown += TaskManagerSearch_KeyDown;

        _taskManagerRefreshBtn = new Button
        {
            Padding = new Thickness(12, 6, 12, 6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _taskManagerRefreshBtn.Click += async (_, _) => await RefreshTaskManagerAsync();

        var searchRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 14, 0, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(_taskManagerSearch);
        Grid.SetColumn(_taskManagerRefreshBtn, 1);
        searchRow.Children.Add(_taskManagerRefreshBtn);

        _taskManagerColTask = MakeTaskManagerHeader(false);
        _taskManagerColMemory = MakeTaskManagerHeader(true);
        _taskManagerColCpu = MakeTaskManagerHeader(true);
        _taskManagerColNetwork = MakeTaskManagerHeader(true);
        _taskManagerColPid = MakeTaskManagerHeader(true);

        var columns = new Grid
        {
            Padding = new Thickness(8, 0, 8, 5),
            Margin = new Thickness(0, 10, 0, 0),
        };
        ConfigureTaskManagerColumns(columns);
        AddTaskManagerHeader(columns, _taskManagerColTask, 0, HorizontalAlignment.Left);
        AddTaskManagerHeader(columns, _taskManagerColMemory, 1, HorizontalAlignment.Right);
        AddTaskManagerHeader(columns, _taskManagerColCpu, 2, HorizontalAlignment.Right);
        AddTaskManagerHeader(columns, _taskManagerColNetwork, 3, HorizontalAlignment.Right);
        AddTaskManagerHeader(columns, _taskManagerColPid, 4, HorizontalAlignment.Right);

        _taskManagerList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
            MinHeight = 220,
            MaxHeight = 380,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 4, 0, 0),
        };
        // 默认的列表项增删过渡会让结构性刷新（进程增减、搜索过滤）闪一帧；
        // 任务管理器是每秒刷新的工具面板，不要任何列表项动画。
        _taskManagerList.ItemContainerTransitions = new TransitionCollection();
        _taskManagerList.SelectionChanged += TaskManagerList_SelectionChanged;
        ScrollViewer.SetVerticalScrollBarVisibility(_taskManagerList, ScrollBarVisibility.Auto);

        _taskManagerStatus = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.62,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _taskManagerEndBtn = new Button
        {
            Padding = new Thickness(14, 7, 14, 7),
            IsEnabled = false,
        };
        _taskManagerEndBtn.Click += TaskManagerEnd_Click;

        var footer = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 8, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(_taskManagerStatus);
        Grid.SetColumn(_taskManagerEndBtn, 1);
        footer.Children.Add(_taskManagerEndBtn);

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(header);
        Grid.SetRow(searchRow, 1);
        body.Children.Add(searchRow);
        Grid.SetRow(columns, 2);
        body.Children.Add(columns);
        Grid.SetRow(_taskManagerList, 3);
        body.Children.Add(_taskManagerList);
        Grid.SetRow(footer, 4);
        body.Children.Add(footer);

        _taskManagerCard = new Border
        {
            Width = 860,
            Height = 520,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Child = body,
        };
        _taskManagerCard.Tapped += (_, e) => e.Handled = true;

        _taskManagerLayer = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x99, 0, 0, 0)),
            Padding = new Thickness(0),
        };
        Grid.SetRowSpan(_taskManagerLayer, 4);
        _taskManagerLayer.Tapped += (_, _) => HideTaskManager();
        _taskManagerLayer.Children.Add(_taskManagerCard);
        RootGrid.Children.Add(_taskManagerLayer);

        ApplyTaskManagerLanguage();
    }

    private static TextBlock MakeTaskManagerHeader(bool rightAligned) => new()
    {
        FontSize = 11.5,
        Opacity = 0.6,
        FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Bottom,
        HorizontalAlignment = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        TextAlignment = rightAligned ? TextAlignment.Right : TextAlignment.Left,
    };

    private static void AddTaskManagerHeader(Grid grid, TextBlock text, int column, HorizontalAlignment align)
    {
        text.HorizontalAlignment = align;
        Grid.SetColumn(text, column);
        grid.Children.Add(text);
    }

    private static void ConfigureTaskManagerColumns(Grid grid)
    {
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnSpacing = 8;
    }

    private void ApplyTaskManagerLanguage()
    {
        if (_taskManagerTitle is null) return;
        _taskManagerTitle.Text = Localization.T("taskManager");
        _taskManagerSubtitle!.Text = Localization.T("taskManagerSubtitle");
        if (_taskManagerSearch is not null)
            _taskManagerSearch.PlaceholderText = Localization.T("taskManagerSearch");
        if (_taskManagerRefreshBtn is not null)
            _taskManagerRefreshBtn.Content = Localization.T("taskManagerRefresh");
        if (_taskManagerEndBtn is not null)
        {
            _taskManagerEndBtn.Content = Localization.T("taskManagerEnd");
            ToolTipService.SetToolTip(_taskManagerEndBtn, Localization.T("taskManagerEndTip"));
        }
        if (_taskManagerCloseBtn is not null)
            ToolTipService.SetToolTip(_taskManagerCloseBtn, Localization.T("taskManagerClose"));
        _taskManagerColTask!.Text = Localization.T("taskManagerColTask");
        _taskManagerColMemory!.Text = Localization.T("taskManagerColMemory");
        _taskManagerColCpu!.Text = Localization.T("taskManagerColCpu");
        _taskManagerColNetwork!.Text = Localization.T("taskManagerColNetwork");
        _taskManagerColPid!.Text = Localization.T("taskManagerColPid");
        if (_taskManagerStatus is not null && _taskManagerRows.Count > 0)
            _taskManagerStatus.Text = Localization.F("taskManagerCount", _taskManagerRows.Count);
    }

    private void OpenTaskManager_Click(object sender, RoutedEventArgs e) => ShowTaskManager();

    private void ShowTaskManager()
    {
        if (_taskManagerLayer is null) return;

        HideTabSearch();
        HideBookmarksPanel();
        HideExtensionPopup();
        HideFindBar();
        HideAiPanel();

        ApplyTaskManagerLanguage();
        _taskManagerRows = new List<TaskManagerRow>();
        _taskManagerSelectedKey = null;
        _taskManagerVisuals.Clear();
        _taskManagerShownKeys.Clear();
        _taskManagerEmptyItem = null;
        _taskManagerList?.Items.Clear();
        _taskManagerCpuSamples = new Dictionary<int, TimeSpan>();
        _taskManagerLastSampleUtc = DateTime.UtcNow;
        if (_taskManagerSearch is not null)
            _taskManagerSearch.Text = "";
        RebuildTaskManagerItems();
        if (_taskManagerStatus is not null)
            _taskManagerStatus.Text = Localization.T("taskManagerRefreshing");
        _taskManagerLayer.Visibility = Visibility.Visible;
        StartTaskManagerTimer();
        _ = RefreshTaskManagerAsync();
        _taskManagerSearch?.Focus(FocusState.Programmatic);
    }

    private void HideTaskManager()
    {
        if (_taskManagerLayer is null) return;
        _taskManagerTimer?.Stop();
        _taskManagerLayer.Visibility = Visibility.Collapsed;
        ReturnFocusToPage();
    }

    private void StartTaskManagerTimer()
    {
        if (_taskManagerTimer is null)
        {
            _taskManagerTimer = DispatcherQueue.CreateTimer();
            _taskManagerTimer.Interval = TimeSpan.FromSeconds(1);
            _taskManagerTimer.Tick += TaskManagerTimer_Tick;
        }
        _taskManagerTimer.Start();
    }

    private async void TaskManagerTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_taskManagerLayer?.Visibility != Visibility.Visible || _taskManagerRefreshing)
            return;
        await RefreshTaskManagerAsync();
    }

    private void TaskManagerSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            HideTaskManager();
            e.Handled = true;
        }
    }

    private void TaskManagerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_taskManagerRebuilding) return;
        if (_taskManagerList?.SelectedItem is ListViewItem { Tag: TaskManagerRow row })
        {
            _taskManagerSelectedKey = row.Key;
        }
        UpdateTaskManagerEndState();
    }

    private void TaskManagerEnd_Click(object sender, RoutedEventArgs e)
    {
        if (_taskManagerList?.SelectedItem is not ListViewItem { Tag: TaskManagerRow row })
            return;

        if (row.Tab is { } tab && _tabs.Contains(tab))
        {
            _taskManagerSelectedKey = null;
            CloseTab(tab);
            if (_taskManagerLayer?.Visibility == Visibility.Visible)
                _ = RefreshTaskManagerAsync();
        }
    }

    private void UpdateTaskManagerEndState()
    {
        if (_taskManagerEndBtn is null) return;
        _taskManagerEndBtn.IsEnabled =
            _taskManagerList?.SelectedItem is ListViewItem { Tag: TaskManagerRow row }
            && row.CanEnd;
    }

    private async Task RefreshTaskManagerAsync()
    {
        if (_taskManagerRefreshing) return;
        _taskManagerRefreshing = true;
        try
        {
            var rows = await CollectTaskManagerRowsAsync();
            if (_taskManagerLayer?.Visibility != Visibility.Visible)
                return;
            _taskManagerRows = rows;
            RebuildTaskManagerItems();
            if (_taskManagerStatus is not null)
                _taskManagerStatus.Text = Localization.F("taskManagerCount", rows.Count);
        }
        catch
        {
            // 进程可能刚退出；下一轮定时刷新会重新取快照
        }
        finally
        {
            _taskManagerRefreshing = false;
        }
    }

    private async Task<List<TaskManagerRow>> CollectTaskManagerRowsAsync()
    {
        var envs = new List<CoreWebView2Environment>();
        foreach (var tab in _tabs.ToList())
        {
            try
            {
                var env = tab.Core?.Environment;
                if (env is not null && !envs.Any(x => ReferenceEquals(x, env)))
                    envs.Add(env);
            }
            catch
            {
            }
        }
        if (_sharedEnv is not null && !envs.Any(x => ReferenceEquals(x, _sharedEnv)))
            envs.Add(_sharedEnv);
        if (_inPrivateEnv is not null && !envs.Any(x => ReferenceEquals(x, _inPrivateEnv)))
            envs.Add(_inPrivateEnv);

        var processes = new Dictionary<int, (CoreWebView2ProcessInfo Info, IReadOnlyList<CoreWebView2FrameInfo> Frames)>();
        foreach (var env in envs)
        {
            try
            {
                var infos = await env.GetProcessExtendedInfosAsync();
                if (infos is null) continue;
                foreach (var extended in infos)
                {
                    var info = extended?.ProcessInfo;
                    if (info is null || processes.ContainsKey(info.ProcessId)) continue;
                    processes[info.ProcessId] = (info, extended!.AssociatedFrameInfos ?? Array.Empty<CoreWebView2FrameInfo>());
                }
            }
            catch
            {
            }
        }

        var frameById = new Dictionary<ulong, CoreWebView2FrameInfo>();
        var pidByFrame = new Dictionary<ulong, int>();
        var allFrames = new List<(CoreWebView2FrameInfo Frame, int Pid)>();
        foreach (var kv in processes)
        {
            foreach (var frame in kv.Value.Frames)
            {
                if (frame is null) continue;
                try
                {
                    if (frame.FrameId != 0)
                    {
                        frameById[frame.FrameId] = frame;
                        pidByFrame[frame.FrameId] = kv.Key;
                    }
                }
                catch
                {
                }
                allFrames.Add((frame, kv.Key));
            }
        }

        var tabByFrame = new Dictionary<ulong, BrowserTab>();
        foreach (var tab in _tabs.ToList())
        {
            try
            {
                if (tab.Core is { } core)
                {
                    var frameId = core.FrameId;
                    if (frameId != 0)
                        tabByFrame[frameId] = tab;
                }
            }
            catch
            {
            }
        }

        BrowserTab? OwnerTabForFrame(CoreWebView2FrameInfo frame)
        {
            var seen = new HashSet<ulong>();
            CoreWebView2FrameInfo? current = frame;
            while (current is not null)
            {
                try
                {
                    var frameId = current.FrameId;
                    if (frameId != 0)
                    {
                        if (tabByFrame.TryGetValue(frameId, out var owner))
                            return owner;
                        if (!seen.Add(frameId))
                            break;
                    }
                    current = current.ParentFrameInfo;
                }
                catch
                {
                    break;
                }
            }
            return null;
        }

        var ordered = new List<TaskManagerRow>();
        var tabRows = new Dictionary<BrowserTab, TaskManagerRow>();
        var subRowsByTab = new Dictionary<BrowserTab, List<TaskManagerRow>>();
        foreach (var tab in _tabs.ToList())
        {
            var frameId = 0UL;
            try { if (tab.Core is { } core) frameId = core.FrameId; } catch { }
            var pid = 0;
            if (frameId != 0)
                pidByFrame.TryGetValue(frameId, out pid);
            var title = string.IsNullOrWhiteSpace(tab.Title) ? Localization.T("newTab") : tab.Title;
            var row = new TaskManagerRow
            {
                Key = "tab:" + tab.Id.ToString(CultureInfo.InvariantCulture),
                Badge = "T",
                BadgeColor = TaskManagerColor(59, 130, 246),
                Name = Localization.F("taskManagerTab", title),
                Detail = tab.Address ?? "",
                Pid = pid,
                Tab = tab,
            };
            tabRows[tab] = row;
            subRowsByTab[tab] = new List<TaskManagerRow>();
        }

        var otherFrames = new List<TaskManagerRow>();
        var frameIndex = 0;
        foreach (var (frame, pid) in allFrames)
        {
            var frameId = 0UL;
            try { frameId = frame.FrameId; } catch { }
            if (frameId != 0 && tabByFrame.ContainsKey(frameId))
                continue;

            var owner = OwnerTabForFrame(frame);
            var source = frame.Source ?? "";
            var row = new TaskManagerRow
            {
                Key = "frame:" + pid.ToString(CultureInfo.InvariantCulture) + ":" +
                      frameId.ToString(CultureInfo.InvariantCulture) + ":" + (frameIndex++).ToString(CultureInfo.InvariantCulture),
                Badge = "F",
                BadgeColor = TaskManagerColor(13, 148, 136),
                Name = Localization.F("taskManagerSubframe", CompactTaskFrameSource(source)),
                Detail = source,
                Pid = pid,
                Tab = owner,
            };
            if (owner is not null && subRowsByTab.TryGetValue(owner, out var list))
                list.Add(row);
            else
                otherFrames.Add(row);
        }

        foreach (var tab in _tabs.ToList())
        {
            if (tabRows.TryGetValue(tab, out var row))
                ordered.Add(row);
            if (subRowsByTab.TryGetValue(tab, out var subRows))
                ordered.AddRange(subRows);
        }
        ordered.AddRange(otherFrames);

        foreach (var kv in processes)
        {
            var pid = kv.Key;
            var kind = kv.Value.Info.Kind;
            if (kind == CoreWebView2ProcessKind.Renderer)
            {
                if (kv.Value.Frames.Count == 0)
                {
                    ordered.Add(new TaskManagerRow
                    {
                        Key = "preload:" + pid.ToString(CultureInfo.InvariantCulture),
                        Badge = "P",
                        BadgeColor = TaskManagerColor(139, 92, 246),
                        Name = Localization.T("taskManagerPreload"),
                        Detail = "Renderer",
                        Pid = pid,
                    });
                }
                continue;
            }

            string badge;
            Windows.UI.Color color;
            string nameKey;
            switch (kind)
            {
                case CoreWebView2ProcessKind.Browser:
                    badge = "B"; color = TaskManagerColor(91, 107, 140); nameKey = "taskManagerBrowser"; break;
                case CoreWebView2ProcessKind.Gpu:
                    badge = "G"; color = TaskManagerColor(217, 119, 6); nameKey = "taskManagerGpu"; break;
                case CoreWebView2ProcessKind.Utility:
                    badge = "U"; color = TaskManagerColor(16, 185, 129); nameKey = "taskManagerUtility"; break;
                case CoreWebView2ProcessKind.SandboxHelper:
                    badge = "S"; color = TaskManagerColor(107, 114, 128); nameKey = "taskManagerSandbox"; break;
                case CoreWebView2ProcessKind.PpapiPlugin:
                    badge = "X"; color = TaskManagerColor(218, 85, 85); nameKey = "taskManagerPlugin"; break;
                case CoreWebView2ProcessKind.PpapiBroker:
                    badge = "X"; color = TaskManagerColor(139, 92, 246); nameKey = "taskManagerPluginBroker"; break;
                default:
                    badge = "?"; color = TaskManagerColor(107, 114, 128); nameKey = "taskManagerOther"; break;
            }
            ordered.Add(new TaskManagerRow
            {
                Key = "process:" + pid.ToString(CultureInfo.InvariantCulture),
                Badge = badge,
                BadgeColor = color,
                Name = Localization.T(nameKey),
                Detail = kind.ToString(),
                Pid = pid,
            });
        }

        var now = DateTime.UtcNow;
        var elapsed = (now - _taskManagerLastSampleUtc).TotalSeconds;
        if (elapsed < 0.2 || elapsed > 30) elapsed = 1.0;
        var stats = new Dictionary<int, (long Memory, double Cpu)>();
        var newSamples = new Dictionary<int, TimeSpan>();
        foreach (var pid in ordered.Select(r => r.Pid).Where(p => p > 0).Distinct().ToList())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Refresh();
                var memory = process.WorkingSet64;
                var cpuNow = process.TotalProcessorTime;
                var cpu = 0.0;
                if (_taskManagerCpuSamples.TryGetValue(pid, out var previous))
                {
                    cpu = Math.Max(0, (cpuNow - previous).TotalSeconds / Math.Max(0.2, elapsed) * 100.0);
                    if (double.IsNaN(cpu) || double.IsInfinity(cpu)) cpu = 0;
                }
                newSamples[pid] = cpuNow;
                stats[pid] = (memory, cpu);
            }
            catch
            {
            }
        }
        _taskManagerCpuSamples = newSamples;
        _taskManagerLastSampleUtc = now;

        foreach (var row in ordered)
        {
            if (row.Pid > 0 && stats.TryGetValue(row.Pid, out var stat))
            {
                row.MemoryText = FormatTaskManagerMemory(stat.Memory);
                row.CpuText = stat.Cpu.ToString("0.0", CultureInfo.InvariantCulture);
                row.PidText = row.Pid.ToString(CultureInfo.InvariantCulture);
            }
            else if (row.Pid > 0)
            {
                row.PidText = row.Pid.ToString(CultureInfo.InvariantCulture);
            }
        }

        return ordered;
    }

    private static string CompactTaskFrameSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "(unknown)";
        try
        {
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return uri.Scheme + "://" + uri.Host + "/";
        }
        catch
        {
        }
        return source.Length > 80 ? source[..80] + "…" : source;
    }

    private static string FormatTaskManagerMemory(long bytes)
    {
        if (bytes <= 0) return "—";
        return (bytes / 1024).ToString("N0", CultureInfo.InvariantCulture) + "K";
    }

    private void RebuildTaskManagerItems()
    {
        if (_taskManagerList is null) return;

        var needle = (_taskManagerSearch?.Text ?? "").Trim();
        var filtered = _taskManagerRows.Where(r =>
            needle.Length == 0
            || r.Name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || r.Detail.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || r.PidText.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || r.Pid.ToString(CultureInfo.InvariantCulture).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || r.Key.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        var desiredKeys = filtered.Select(r => r.Key).ToList();
        if (desiredKeys.Count == _taskManagerShownKeys.Count
            && desiredKeys.SequenceEqual(_taskManagerShownKeys))
        {
            // 每秒刷新时只改已有行的文本，绝不能 Clear/重建列表：
            // 那样每一拍都会出现几帧空白，看起来就是任务管理器一直闪烁。
            _taskManagerRebuilding = true;
            try
            {
                foreach (var row in filtered)
                {
                    if (_taskManagerVisuals.TryGetValue(row.Key, out var visual))
                        UpdateTaskManagerRowVisual(visual, row);
                }
                if (filtered.Count == 0 && _taskManagerEmptyItem?.Content is TextBlock emptyText)
                    emptyText.Text = Localization.T("taskManagerNoMatches");
            }
            finally
            {
                _taskManagerRebuilding = false;
            }
            UpdateTaskManagerEndState();
            return;
        }

        _taskManagerRebuilding = true;
        try
        {
            _taskManagerList.Items.Clear();
            _taskManagerShownKeys.Clear();
            var validKeys = _taskManagerRows.Select(r => r.Key).ToHashSet();
            foreach (var staleKey in _taskManagerVisuals.Keys.Where(k => !validKeys.Contains(k)).ToList())
                _taskManagerVisuals.Remove(staleKey);

            ListViewItem? selected = null;
            foreach (var row in filtered)
            {
                if (!_taskManagerVisuals.TryGetValue(row.Key, out var visual))
                {
                    visual = BuildTaskManagerItem(row);
                    _taskManagerVisuals[row.Key] = visual;
                }
                else
                {
                    UpdateTaskManagerRowVisual(visual, row);
                }
                _taskManagerList.Items.Add(visual.Item);
                _taskManagerShownKeys.Add(row.Key);
                if (_taskManagerSelectedKey is not null && row.Key == _taskManagerSelectedKey)
                    selected = visual.Item;
            }

            if (filtered.Count == 0)
            {
                if (_taskManagerEmptyItem is null)
                {
                    _taskManagerEmptyItem = new ListViewItem
                    {
                        IsEnabled = false,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new TextBlock
                        {
                            Text = Localization.T("taskManagerNoMatches"),
                            FontSize = 12.5,
                            Opacity = 0.55,
                            Margin = new Thickness(8, 18, 0, 18),
                        },
                    };
                }
                if (_taskManagerEmptyItem.Content is TextBlock emptyText)
                    emptyText.Text = Localization.T("taskManagerNoMatches");
                _taskManagerList.Items.Add(_taskManagerEmptyItem);
            }
            _taskManagerList.SelectedItem = selected;
            if (selected is null
                && (_taskManagerSelectedKey is null
                    || !_taskManagerRows.Any(r => r.Key == _taskManagerSelectedKey)))
            {
                _taskManagerSelectedKey = null;
            }
        }
        finally
        {
            _taskManagerRebuilding = false;
        }
        UpdateTaskManagerEndState();
    }

    private static void UpdateTaskManagerRowVisual(TaskManagerRowVisuals visual, TaskManagerRow row)
    {
        visual.Item.Tag = row;
        if (visual.BadgeBrush.Color != row.BadgeColor)
            visual.BadgeBrush.Color = row.BadgeColor;
        if (visual.BadgeText.Text != row.Badge) visual.BadgeText.Text = row.Badge;
        if (visual.NameText.Text != row.Name) visual.NameText.Text = row.Name;
        if (visual.DetailText.Text != row.Detail) visual.DetailText.Text = row.Detail;
        var detailVisibility = string.IsNullOrWhiteSpace(row.Detail)
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (visual.DetailText.Visibility != detailVisibility)
            visual.DetailText.Visibility = detailVisibility;
        if (visual.MemoryText.Text != row.MemoryText) visual.MemoryText.Text = row.MemoryText;
        if (visual.CpuText.Text != row.CpuText) visual.CpuText.Text = row.CpuText;
        if (visual.NetworkText.Text != row.NetworkText) visual.NetworkText.Text = row.NetworkText;
        if (visual.PidText.Text != row.PidText) visual.PidText.Text = row.PidText;
    }

    private TaskManagerRowVisuals BuildTaskManagerItem(TaskManagerRow row)
    {
        var grid = new Grid
        {
            Padding = new Thickness(2, 6, 2, 6),
        };
        ConfigureTaskManagerColumns(grid);

        var badgeBrush = new SolidColorBrush(row.BadgeColor);
        var badgeText = new TextBlock
        {
            Text = row.Badge,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Background = badgeBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText,
        };
        var textStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        var nameText = new TextBlock
        {
            Text = row.Name,
            FontSize = 13,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        textStack.Children.Add(nameText);
        var detailText = new TextBlock
        {
            Text = row.Detail,
            FontSize = 11,
            Opacity = 0.55,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = string.IsNullOrWhiteSpace(row.Detail) ? Visibility.Collapsed : Visibility.Visible,
        };
        textStack.Children.Add(detailText);
        var nameStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameStack.Children.Add(badge);
        nameStack.Children.Add(textStack);
        Grid.SetColumn(nameStack, 0);
        grid.Children.Add(nameStack);

        var memoryText = AddTaskManagerCell(grid, row.MemoryText, 1);
        var cpuText = AddTaskManagerCell(grid, row.CpuText, 2);
        var networkText = AddTaskManagerCell(grid, row.NetworkText, 3);
        var pidText = AddTaskManagerCell(grid, row.PidText, 4);

        var item = new ListViewItem
        {
            Content = grid,
            Tag = row,
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        return new TaskManagerRowVisuals
        {
            Item = item,
            BadgeBrush = badgeBrush,
            BadgeText = badgeText,
            NameText = nameText,
            DetailText = detailText,
            MemoryText = memoryText,
            CpuText = cpuText,
            NetworkText = networkText,
            PidText = pidText,
        };
    }

    private static TextBlock AddTaskManagerCell(Grid grid, string text, int column)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextAlignment = TextAlignment.Right,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
        return block;
    }
}
