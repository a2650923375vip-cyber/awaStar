using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace MiniBrowser;

/// <summary>
/// 0.0.2 工具箱：恢复关闭标签、标签搜索、网页截图、书签栏。
/// 浮层与提示条全部用代码创建，避免 XAML 编译期解析问题。
/// </summary>
public sealed partial class MainWindow
{
    // ───────────────────── 最近关闭的标签 ─────────────────────

    private readonly List<(string Url, string Title)> _closedTabs = new();
    private const int MaxClosedTabs = 25;

    private void RecordClosedTab(BrowserTab? tab)
    {
        if (tab is null) return;

        var url = tab.Address;
        if (string.IsNullOrWhiteSpace(url)) return;
        if (url.StartsWith("https://minibrowser.local/", StringComparison.OrdinalIgnoreCase)) return;
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;

        _closedTabs.RemoveAll(t => string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase));
        _closedTabs.Insert(0, (url, string.IsNullOrWhiteSpace(tab.Title) ? url : tab.Title!));

        while (_closedTabs.Count > MaxClosedTabs)
            _closedTabs.RemoveAt(_closedTabs.Count - 1);
    }

    private void ReopenClosedTab()
    {
        if (_closedTabs.Count == 0)
        {
            CreateTab(NewTabPage, select: true);
            return;
        }

        var (url, _) = _closedTabs[0];
        _closedTabs.RemoveAt(0);
        CreateTab(url, select: true);
    }

    // ───────────────────── 标签搜索（Ctrl+Shift+A） ─────────────────────

    private Grid? _tabSearchLayer;
    private TextBox? _tabSearchBox;
    private ListView? _tabSearchList;

    private void BuildToolsUi()
    {
        // ── 标签搜索浮层 ──
        _tabSearchBox = new TextBox
        {
            PlaceholderText = "搜索标签页（标题 / 网址），↑↓ 选择，Enter 切换，Esc 关闭",
        };
        _tabSearchBox.TextChanged += TabSearchBox_TextChanged;
        _tabSearchBox.KeyDown += TabSearchBox_KeyDown;

        _tabSearchList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            Margin = new Thickness(0, 8, 0, 0),
        };
        _tabSearchList.ItemClick += TabSearchList_ItemClick;

        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.Children.Add(_tabSearchBox);
        Grid.SetRow(_tabSearchList, 1);
        panel.Children.Add(_tabSearchList);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 70, 0, 0),
            Width = 580,
            MaxHeight = 440,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Child = panel,
        };

        _tabSearchLayer = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x7F, 0, 0, 0)),
            Padding = new Thickness(0),
        };
        Grid.SetRowSpan(_tabSearchLayer, 4);
        _tabSearchLayer.Children.Add(card);
        _tabSearchLayer.Tapped += (_, _) => HideTabSearch();

        // ── 截图提示条 ──
        _captureToastText = new TextBlock { FontSize = 12.5 };
        _captureToast = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 28),
            Padding = new Thickness(16, 8, 16, 8),
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _captureToastText,
        };
        Grid.SetRowSpan(_captureToast, 4);

        RootGrid.Children.Add(_tabSearchLayer);
        RootGrid.Children.Add(_captureToast);

        BuildBookmarksPanel();
        BuildTaskManagerUi();
    }

    private Border? _captureToast;
    private TextBlock? _captureToastText;
    private DispatcherQueueTimer? _captureToastTimer;
    private Grid? _bmPanel;
    private TextBox? _bmSearch;
    private ListView? _bmList;

    private void ShowTabSearch()
    {
        if (_tabSearchLayer is null) return;

        HideTaskManager();
        HideBookmarksPanel();   // 两个浮层互斥，否则会上下叠着
        _tabSearchBox!.Text = "";
        FillTabSearch("");
        _tabSearchLayer.Visibility = Visibility.Visible;
        _tabSearchBox.Focus(FocusState.Programmatic);
    }

    private void HideTabSearch()
    {
        if (_tabSearchLayer is null) return;
        _tabSearchLayer.Visibility = Visibility.Collapsed;
        ReturnFocusToPage();
    }

    /// <summary>
    /// 浮层/面板关闭后把焦点还给当前网页。
    /// 这些浮层打开时会 Focus 自己的输入框，焦点留在 XAML 上会让
    /// 「快捷键没反应 / 打字进不了页面」这类问题反复出现。
    /// </summary>
    private void ReturnFocusToPage()
    {
        try
        {
            if (_active?.View is { } view) view.Focus(FocusState.Programmatic);
        }
        catch
        {
        }
    }

    private static int TabSearchScore(BrowserTab tab, string q)
    {
        if (string.IsNullOrWhiteSpace(q)) return 1;

        var title = tab.Title ?? "";
        var url = tab.Address ?? "";

        if (title.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 100;
        if (url.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 90;
        if (title.Contains(q, StringComparison.OrdinalIgnoreCase)) return 60;
        if (url.Contains(q, StringComparison.OrdinalIgnoreCase)) return 50;
        return 0;
    }

    private void FillTabSearch(string query)
    {
        if (_tabSearchList is null) return;

        var q = (query ?? "").Trim();
        _tabSearchList.Items.Clear();

        var matches = _tabs
            .Select(t => new { Tab = t, Score = TabSearchScore(t, q) })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(40)
            .ToList();

        foreach (var m in matches)
        {
            var stack = new StackPanel { Padding = new Thickness(2, 5, 2, 5), Spacing = 1 };
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(m.Tab.Title) ? "(无标题)" : m.Tab.Title,
                FontSize = 13,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = m.Tab.Address ?? "",
                FontSize = 11,
                Opacity = 0.6,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            _tabSearchList.Items.Add(new ListViewItem
            {
                Content = stack,
                Tag = m.Tab,
                Padding = new Thickness(8, 2, 8, 2),
            });
        }

        if (_tabSearchList.Items.Count > 0)
            _tabSearchList.SelectedIndex = 0;
    }

    private void TabSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        => FillTabSearch(_tabSearchBox?.Text ?? "");

    private void TabSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                HideTabSearch();
                e.Handled = true;
                break;

            case VirtualKey.Down:
                MoveTabSelection(+1);
                e.Handled = true;
                break;

            case VirtualKey.Up:
                MoveTabSelection(-1);
                e.Handled = true;
                break;

            case VirtualKey.Enter:
                ActivateSelectedTabSearchItem();
                e.Handled = true;
                break;
        }
    }

    private void MoveTabSelection(int delta)
    {
        if (_tabSearchList is null) return;

        var count = _tabSearchList.Items.Count;
        if (count == 0) return;

        var next = _tabSearchList.SelectedIndex + delta;
        if (next < 0) next = count - 1;
        if (next >= count) next = 0;

        _tabSearchList.SelectedIndex = next;
        _tabSearchList.ScrollIntoView(_tabSearchList.Items[next]);
    }

    private void ActivateSelectedTabSearchItem()
    {
        if (_tabSearchList?.SelectedItem is not ListViewItem item) return;
        if (item.Tag is not BrowserTab tab) return;

        HideTabSearch();
        if (tab.Item is not null)
        {
            Tabs.SelectedItem = tab.Item;
            _active = tab;
            SyncActiveUi();
        }
    }

    private void TabSearchList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListViewItem item) return;
        if (item.Tag is not BrowserTab tab) return;

        HideTabSearch();
        if (tab.Item is not null)
        {
            Tabs.SelectedItem = tab.Item;
            _active = tab;
            SyncActiveUi();
        }
    }

    // ───────────────────── 网页截图 → 剪贴板 ─────────────────────

    private async void CaptureVisible_Click(object sender, RoutedEventArgs e) => await CaptureAsync(fullPage: false);

    private async void CaptureFullPage_Click(object sender, RoutedEventArgs e) => await CaptureAsync(fullPage: true);

    private static string UnwrapScriptString(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? raw
                : raw;
        }
        catch
        {
            return raw;
        }
    }

    private async Task CaptureAsync(bool fullPage)
    {
        var core = _active?.Core;
        if (core is null) return;

        try
        {
            string json;
            if (fullPage)
            {
                var sizeRaw = await core.ExecuteScriptAsync(
                    "JSON.stringify({w:Math.max(document.documentElement.scrollWidth,innerWidth)," +
                    "h:Math.max(document.documentElement.scrollHeight,innerHeight)})");

                var sizeJson = UnwrapScriptString(sizeRaw);
                using var sizeDoc = JsonDocument.Parse(sizeJson);
                var w = Math.Min(12000, Math.Max(320, sizeDoc.RootElement.GetProperty("w").GetInt32()));
                var h = Math.Min(24000, Math.Max(240, sizeDoc.RootElement.GetProperty("h").GetInt32()));

                json = await core.CallDevToolsProtocolMethodAsync(
                    "Page.captureScreenshot",
                    "{\"format\":\"png\",\"captureBeyondViewport\":true," +
                    $"\"clip\":{{\"x\":0,\"y\":0,\"width\":{w},\"height\":{h},\"scale\":1}}}}");
            }
            else
            {
                json = await core.CallDevToolsProtocolMethodAsync(
                    "Page.captureScreenshot", "{\"format\":\"png\"}");
            }

            using var doc = JsonDocument.Parse(json);
            var b64 = doc.RootElement.GetProperty("data").GetString();
            if (string.IsNullOrEmpty(b64)) return;

            var bytes = Convert.FromBase64String(b64);

            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();

            ShowCaptureToast(fullPage ? "整页截图已复制到剪贴板" : "可视区截图已复制到剪贴板");
        }
        catch (Exception ex)
        {
            ShowCaptureToast("截图失败：" + ex.Message);
        }
    }

    private void ShowCaptureToast(string text)
    {
        if (_captureToast is null || _captureToastText is null) return;

        try
        {
            _captureToastText.Text = text;
            _captureToast.Visibility = Visibility.Visible;

            _captureToastTimer ??= DispatcherQueue.CreateTimer();
            _captureToastTimer.Stop();
            _captureToastTimer.Interval = TimeSpan.FromSeconds(2.4);
            _captureToastTimer.IsRepeating = false;
            _captureToastTimer.Tick -= CaptureToastTick;
            _captureToastTimer.Tick += CaptureToastTick;
            _captureToastTimer.Start();
        }
        catch
        {
            // 提示失败不影响截图本身
        }
    }

    private void CaptureToastTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_captureToast is not null)
            _captureToast.Visibility = Visibility.Collapsed;
    }

    // ───────────────────── 书签栏 ─────────────────────

    // ─────────────── 收藏夹抽屉（右侧滑出，Edge 收藏夹面板样式） ───────────────

    private static readonly string[] BmColors =
    {
        "#5B8DEF", "#E8734A", "#3FAE7A", "#B46BD8", "#E0A43C", "#4FB6C8", "#D9648A", "#7A8CA6",
    };

    private void BuildBookmarksPanel()
    {
        _bmSearch = new TextBox { PlaceholderText = "搜索收藏", Margin = new Thickness(12, 6, 12, 8) };
        _bmSearch.TextChanged += (_, _) => FillBookmarksPanel(_bmSearch.Text);

        _bmList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            Padding = new Thickness(4, 0, 4, 4),
        };
        _bmList.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is ListViewItem { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            {
                if (_active?.Core is not null) _active.Core.Navigate(url);
                else CreateTab(url, select: true);
            }

            HideBookmarksPanel();
        };

        var head = new Grid { Padding = new Thickness(12, 10, 6, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock
        {
            Text = "收藏夹",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var close = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7),
        };
        ToolTipService.SetToolTip(close, "关闭（Esc）");
        close.Click += (_, _) => HideBookmarksPanel();
        Grid.SetColumn(close, 1);
        head.Children.Add(close);

        var foot = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Padding = new Thickness(12, 6, 12, 12),
        };
        var manage = new Button { Content = "管理收藏夹", FontSize = 12 };
        manage.Click += (_, _) =>
        {
            HideBookmarksPanel();
            OpenInternalPage(BookmarksPage, "收藏夹");
        };
        var add = new Button { Content = "收藏当前页", FontSize = 12 };
        add.Click += (_, _) =>
        {
            ToggleBookmarkForActiveTab();
            FillBookmarksPanel(_bmSearch?.Text ?? "");
        };
        foot.Children.Add(manage);
        foot.Children.Add(add);

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(head);
        Grid.SetRow(_bmSearch, 1);
        body.Children.Add(_bmSearch);
        Grid.SetRow(_bmList, 2);
        body.Children.Add(_bmList);
        Grid.SetRow(foot, 3);
        body.Children.Add(foot);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Width = 320,
            BorderThickness = new Thickness(1, 0, 0, 0),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"],
            Child = body,
        };
        card.Tapped += (_, e) => e.Handled = true;

        _bmPanel = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x40, 0, 0, 0)),
        };
        Grid.SetRowSpan(_bmPanel, 4);
        _bmPanel.Tapped += (_, _) => HideBookmarksPanel();
        _bmPanel.Children.Add(card);
        RootGrid.Children.Add(_bmPanel);
    }

    private void ShowBookmarksPanel()
    {
        if (_bmPanel is null) return;
        HideTaskManager();
        HideTabSearch();   // 两个浮层互斥，否则会上下叠着
        FillBookmarksPanel(_bmSearch?.Text ?? "");
        _bmPanel.Visibility = Visibility.Visible;
        _bmSearch?.Focus(FocusState.Programmatic);
    }

    private void BookmarksPanel_Click(object sender, RoutedEventArgs e) => ShowBookmarksPanel();

    private void HideBookmarksPanel()
    {
        if (_bmPanel is null) return;
        _bmPanel.Visibility = Visibility.Collapsed;
        // 面板自己会把焦点抢到搜索框，关掉后必须还给网页，
        // 否则紧接着按快捷键/打字都没反应（0.0.2 修过的那个"关了就再也打不开"）
        ReturnFocusToPage();
    }

    private void RefreshBookmarksPanel()
    {
        if (_bmPanel is null || _bmPanel.Visibility == Visibility.Visible)
            FillBookmarksPanel(_bmSearch?.Text ?? "");
    }

    private void FillBookmarksPanel(string filter)
    {
        if (_bmList is null) return;

        _bmList.Items.Clear();
        var needle = (filter ?? "").Trim();

        foreach (var mark in BrowserStore.Data.Bookmarks)
        {
            if (mark is null || string.IsNullOrWhiteSpace(mark.Url)) continue;

            var title = string.IsNullOrWhiteSpace(mark.Title) ? mark.Url : mark.Title;
            if (needle.Length > 0
                && title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0
                && mark.Url.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            var host = mark.Url;
            try { host = new Uri(mark.Url).Host.Replace("www.", ""); } catch { }

            var badge = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(ParseHex(BmColors[Math.Abs(mark.Url.GetHashCode()) % BmColors.Length])),
                Child = new TextBlock
                {
                    Text = host.Length > 0 ? host[..1].ToUpperInvariant() : "?",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var stack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = host,
                FontSize = 10.5,
                Opacity = 0.55,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 9,
                Padding = new Thickness(2, 4, 2, 4),
            };
            row.Children.Add(badge);
            row.Children.Add(stack);

            var item = new ListViewItem
            {
                Content = row,
                Tag = mark.Url,
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(6),
            };
            ToolTipService.SetToolTip(item, mark.Url);
            _bmList.Items.Add(item);
        }
    }

    private static Windows.UI.Color ParseHex(string hex)
    {
        try
        {
            var h = hex.TrimStart('#');
            return Microsoft.UI.ColorHelper.FromArgb(
                255,
                Convert.ToByte(h[..2], 16),
                Convert.ToByte(h.Substring(2, 2), 16),
                Convert.ToByte(h.Substring(4, 2), 16));
        }
        catch
        {
            return Microsoft.UI.Colors.Gray;
        }
    }
}
