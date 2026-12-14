using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace MiniBrowser;

/// <summary>
/// 鏍囩椤电粍锛圗dge 閭ｅ锛夛細涓€缁勬爣绛惧叡浜竴涓悕瀛楀拰棰滆壊锛屽彲浠ユ姌鍙犳垚涓€鏉°€?///
/// 鍜?Edge 鐨勫樊寮傦紙鍙?WinUI 3 TabView 闄愬埗锛夛細
/// - TabView 娌℃湁"缁?杩欎釜鍘熺敓姒傚康锛屾姌鍙犳槸闈犳妸缁勫唴 TabViewItem 鐨?Visibility 璁?Collapsed锛?///   鍐嶅線鏍囩鏉￠噷鎻掍竴涓?缁勬爣绛?锛坰tub锛夊疄鐜扮殑锛涚綉椤靛眰鏄嫭绔嬬殑 WebHost锛屼笉鍙楀奖鍝嶃€?/// - 缁勮壊鐢诲湪鏍囩搴曡壊涓婏紝涓嶆槸 Edge 閭ｇ搴曢儴缁嗚壊鏉★紙TabViewItem 妯℃澘涓嶆毚闇查偅涓綅缃級銆?/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Edge 鐢ㄧ殑閭?8 涓粍鑹诧紙椤哄簭鍥哄畾锛岀储寮曞瓨杩?session锛夈€?/summary>
    private static readonly (string Name, Color Color)[] GroupPalette =
    {
        ("Blue", Color.FromArgb(0xFF, 0x00, 0x78, 0xD4)),
        ("Green", Color.FromArgb(0xFF, 0x10, 0x7C, 0x10)),
        ("Gold", Color.FromArgb(0xFF, 0xC1, 0x9C, 0x00)),
        ("Red", Color.FromArgb(0xFF, 0xD1, 0x34, 0x38)),
        ("Purple", Color.FromArgb(0xFF, 0x87, 0x64, 0xB8)),
        ("Teal", Color.FromArgb(0xFF, 0x00, 0xB7, 0xC3)),
        ("Orange", Color.FromArgb(0xFF, 0xCA, 0x50, 0x10)),
        ("Magenta", Color.FromArgb(0xFF, 0xB4, 0x00, 0x9E)),
    };

    private readonly List<TabGroup> _groups = new();
    private readonly Dictionary<string, TabViewItem> _groupStubs = new();
    private int _nextGroupNumber = 1;

    /// <summary>姝ｅ湪琚嫋鍔ㄧ殑鏍囩锛堟嫋鎷藉叆缁勬椂鐢級銆?/summary>
    private BrowserTab? _dragSourceTab;
    private bool _tabDragInited;

    /// <summary>鎷栨嫿杞借嵎鏍煎紡锛堝彧鍦ㄨ繘绋嬪唴鐢紝涓嶈法搴旂敤锛夈€?/summary>
    private const string TabDragFormat = "awaStar.tab";

    /// <summary>
    /// 璁╂爣绛惧彲浠ユ嫋鍔ㄥ苟"鏀捐繘"鍒殑鏍囩锛氭嫋鍒版煇涓爣绛句笂 = 鍔犲叆瀹冩墍鍦ㄧ殑缁勶紱
    /// 鎷栧埌鏍囩鏉＄┖鐧藉 = 绉诲嚭缁勩€傛病鏈夌粍鐨勬爣绛句綔涓鸿惤鐐?= 鎶婃嫋鍔ㄨ€呯Щ鍑虹粍銆?    /// </summary>
    private void AttachTabDrag(BrowserTab tab)
    {
        // 鍏虫帀杩欎釜鍔熻兘鏃跺畬鍏ㄤ氦缁?TabView 鑷繁鐨?鎷栧姩閲嶆帓"锛屼袱鑰呮槸鍚屼竴涓墜鍔匡紝涓嶈兘鍚屾椂鐢熸晥
        if (!BrowserStore.Settings.DragToGroup) return;

        var item = tab.Item;
        item.CanDrag = true;
        item.AllowDrop = true;

        item.DragStarting += (_, e) =>
        {
            _dragSourceTab = tab;
            e.Data.SetData(TabDragFormat, tab.Id.ToString());
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };

        item.DragOver += (_, e) =>
        {
            if (_dragSourceTab is null || ReferenceEquals(_dragSourceTab, tab)) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            item.Opacity = 0.65;   // 钀界偣楂樹寒锛氳兘鏉炬墜鐨勬剰鎬?        };
        };

        item.DragLeave += (_, _) => item.Opacity = 1;

        item.Drop += (_, e) =>
        {
            item.Opacity = 1;
            var src = _dragSourceTab;
            _dragSourceTab = null;
            if (src is null || ReferenceEquals(src, tab)) return;

            var targetGroup = GroupOf(tab);
            if (targetGroup is not null)
                JoinGroup(src, targetGroup);
            else if (GroupOf(src) is not null)
                LeaveGroup(src);       // 鎷栧埌"娌＄粍"鐨勬爣绛句笂 = 浠庤繖涓粍閲屽嚭鏉?
            e.Handled = true;
        };

        // 鏍囩鏉＄┖鐧藉锛氭嫋杩囧幓鏉炬墜 = 绉诲嚭缁勶紙鍙寕涓€娆★級
        if (_tabDragInited) return;
        _tabDragInited = true;
        Tabs.CanReorderTabs = false;   // 鎷栨嫿璁╀綅缁?鍔犲叆缁?绉诲嚭缁?
        Tabs.AllowDrop = true;
        Tabs.DragOver += (_, e) =>
        {
            if (_dragSourceTab is not null) e.AcceptedOperation = DataPackageOperation.Move;
        };
        Tabs.Drop += (_, e) =>
        {
            var src = _dragSourceTab;
            _dragSourceTab = null;
            if (src is null) return;
            if (GroupOf(src) is not null) LeaveGroup(src);
            e.Handled = true;
        };
    }

    /// <summary>鎶樺彔鎬佷笅鍨湪鏍囩鏉￠噷鐨?缁勬爣绛?銆?/summary>
    private sealed class GroupStubTag
    {
        public string GroupId = "";
    }

    /// <summary>缁欐爣绛惧彸閿彍鍗曠敤锛氬綋鍓嶆爣绛炬墍灞炵殑缁勶紙娌℃湁灏?null锛夈€?/summary>
    private TabGroup? GroupOf(BrowserTab tab)
        => tab.GroupId is null ? null : _groups.FirstOrDefault(g => g.Id == tab.GroupId);

    /// <summary>鎶婃爣绛惧姞杩涗竴涓柊缁勶紙Edge 鐨?娣诲姞鍒版柊缁?锛夈€?/summary>
    private TabGroup CreateGroupWith(BrowserTab tab)
    {
        var group = new TabGroup
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = "缁?" + _nextGroupNumber++,
            ColorIndex = _groups.Count % GroupPalette.Length,
        };
        _groups.Add(group);
        tab.GroupId = group.Id;
        ApplyGroupVisual(tab);
        SyncGroupStub(group);
        return group;
    }

    /// <summary>鎶婃爣绛炬尓杩涘凡鏈夌粍銆?/summary>
    private void JoinGroup(BrowserTab tab, TabGroup group)
    {
        tab.GroupId = group.Id;
        ApplyGroupVisual(tab);
        SyncGroupStub(group);
        QueueSessionSave();
    }

    /// <summary>鎶婃爣绛剧Щ鍑虹粍锛涚粍绌轰簡灏辨妸缁勫垹鎺夈€?/summary>
    private void LeaveGroup(BrowserTab tab)
    {
        var group = GroupOf(tab);
        tab.GroupId = null;
        ApplyGroupVisual(tab);
        if (group is not null) SyncGroupStub(group);
        QueueSessionSave();
    }

    /// <summary>缁勮壊鐢诲埌鏍囩搴曡壊涓婏紱涓嶅湪缁勯噷灏辨仮澶嶉粯璁ゃ€?/summary>
    private void ApplyGroupVisual(BrowserTab tab)
    {
        var group = GroupOf(tab);
        if (group is null)
        {
            tab.Item.ClearValue(Control.BackgroundProperty);
            return;
        }

        var c = GroupPalette[Math.Clamp(group.ColorIndex, 0, GroupPalette.Length - 1)].Color;
        tab.Item.Background = new SolidColorBrush(Color.FromArgb(0x38, c.R, c.G, c.B));
    }

    private void RefreshGroupsVisual()
    {
        foreach (var tab in _tabs) ApplyGroupVisual(tab);
        foreach (var g in _groups.ToList()) SyncGroupStub(g);
    }

    /// <summary>缁勬垚鍛樺彉鍖栧悗锛氭姌鍙犱腑瑕佹洿鏂?stub 鏂囨锛涚粍绌轰簡瑕佸垹缁?+ 鎷?stub銆?/summary>
    private void SyncGroupStub(TabGroup group)
    {
        var members = _tabs.Where(t => t.GroupId == group.Id).ToList();
        if (members.Count == 0)
        {
            RemoveStub(group.Id);
            _groups.Remove(group);
            return;
        }

        if (group.Collapsed)
        {
            foreach (var m in members) m.Item.Visibility = Visibility.Collapsed;
            EnsureStub(group, members);
        }
        else
        {
            foreach (var m in members) m.Item.Visibility = Visibility.Visible;
            RemoveStub(group.Id);
        }
    }

    private void EnsureStub(TabGroup group, List<BrowserTab> members)
    {
        var text = "鈼?" + group.Name + " (" + members.Count + ")";
        var color = GroupPalette[Math.Clamp(group.ColorIndex, 0, GroupPalette.Length - 1)].Color;

        if (_groupStubs.TryGetValue(group.Id, out var stub))
        {
            stub.Header = text;
            stub.Background = new SolidColorBrush(Color.FromArgb(0x55, color.R, color.G, color.B));
            return;
        }

        var item = new TabViewItem
        {
            Header = text,
            IsClosable = false,
            Background = new SolidColorBrush(Color.FromArgb(0x55, color.R, color.G, color.B)),
            Tag = new GroupStubTag { GroupId = group.Id },
        };
        // 灞曞紑鐢?Tabs_SelectionChanged 璐熻矗锛歍abViewItem 鐨?Tapped 鍦?鐐逛腑灏遍€変腑"鏃朵細琚悆鎺夛紝
        // 鍗曢潬 Tapped 浼氬嚭鐜?鐐逛簡涓€涓嬪彧鏄彉钃濄€佹病灞曞紑"銆?
        // 鎻掑埌缁勫唴绗竴涓垚鍛樺師鏉ョ殑浣嶇疆锛岃瑙変笂涓嶈烦
        var first = members[0];
        var index = Tabs.TabItems.IndexOf(first.Item);
        if (index < 0) index = Tabs.TabItems.Count;
        Tabs.TabItems.Insert(index, item);
        _groupStubs[group.Id] = item;
    }

    private void RemoveStub(string groupId)
    {
        if (_groupStubs.TryGetValue(groupId, out var stub))
        {
            try { Tabs.TabItems.Remove(stub); } catch { }
            _groupStubs.Remove(groupId);
        }
    }

    /// <summary>鎶樺彔 / 灞曞紑涓€涓粍锛堢偣缁勬爣绛俱€佹垨鍙抽敭鑿滃崟锛夈€?/summary>
    private void ToggleGroupCollapse(TabGroup group)
    {
        var members = _tabs.Where(t => t.GroupId == group.Id).ToList();
        if (members.Count == 0) return;

        if (!group.Collapsed)
        {
            // 鎶樺彔鍓嶏細濡傛灉褰撳墠閫変腑鐨勫氨鍦ㄨ繖涓粍閲岋紝鍏堟妸閫変腑鎸埌缁勫锛屽厤寰楁暣涓〉闈㈠尯绌虹潃
            var active = _tabs.FirstOrDefault(t => t.Item == Tabs.SelectedItem);
            if (active is not null && active.GroupId == group.Id)
            {
                var outside = _tabs.FirstOrDefault(t => t.GroupId != group.Id);
                if (outside is not null) Tabs.SelectedItem = outside.Item;
            }
        }

        group.Collapsed = !group.Collapsed;
        SyncGroupStub(group);

        if (!group.Collapsed)
            Tabs.SelectedItem = members[0].Item;
    }

    /// <summary>鏀归鑹层€?/summary>
    private void SetGroupColor(TabGroup group, int colorIndex)
    {
        group.ColorIndex = Math.Clamp(colorIndex, 0, GroupPalette.Length - 1);
        RefreshGroupsVisual();
        QueueSessionSave();
    }

    /// <summary>鏀瑰悕锛圕ontentDialog 杈撳叆妗嗭級銆?/summary>
    private async void RenameGroup(TabGroup group)
    {
        var box = new TextBox { Text = group.Name, SelectionStart = group.Name.Length };
        var dialog = new ContentDialog
        {
            Title = "组名称",
            Content = box,
            PrimaryButtonText = "淇濆瓨",
            CloseButtonText = "鍙栨秷",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = (box.Text ?? "").Trim();
        if (name.Length == 0) return;
        group.Name = name;
        RefreshGroupsVisual();
        QueueSessionSave();
    }

    /// <summary>鍏虫帀鏁寸粍鏍囩銆?/summary>
    private void CloseGroup(TabGroup group)
    {
        foreach (var tab in _tabs.Where(t => t.GroupId == group.Id).ToList())
            CloseTab(tab);
        RemoveStub(group.Id);
        _groups.Remove(group);
    }

    /// <summary>鏍囩鍙抽敭鑿滃崟閲岀殑"鏍囩椤电粍"瀛愯彍鍗曪紙姣忔鎵撳紑鏃堕噸寤猴紝淇濊瘉鍙嶆槧鏈€鏂扮姸鎬侊級銆?/summary>
    private MenuFlyoutSubItem BuildGroupMenu(BrowserTab tab)
    {
        var sub = new MenuFlyoutSubItem { Text = "鏍囩椤电粍" };
        FillGroupMenu(sub, tab);
        return sub;
    }

    /// <summary>
    /// 閲嶅缓瀛愯彍鍗曞唴瀹广€侻enuFlyoutSubItem 娌℃湁 Opening 浜嬩欢锛?    /// 鎵€浠ョ敱澶栧眰 MenuFlyout 鐨?Opening 缁熶竴璋冪敤銆?    /// </summary>
    private void FillGroupMenu(MenuFlyoutSubItem sub, BrowserTab tab)
    {
        sub.Items.Clear();
        var current = GroupOf(tab);

        if (current is null)
        {
            var addNew = new MenuFlyoutItem { Text = "添加到新组" };
            addNew.Click += (_, _) => CreateGroupWith(tab);
            sub.Items.Add(addNew);
        }
        else
        {
            var collapse = new MenuFlyoutItem
            {
                Text = current.Collapsed ? "灞曞紑姝ょ粍" : "鎶樺彔姝ょ粍",
            };
            collapse.Click += (_, _) => ToggleGroupCollapse(current);
            sub.Items.Add(collapse);

            var rename = new MenuFlyoutItem { Text = "重命名组…" };
            rename.Click += (_, _) => RenameGroup(current);
            sub.Items.Add(rename);

            var colors = new MenuFlyoutSubItem { Text = "组颜色" };
            for (var i = 0; i < GroupPalette.Length; i++)
            {
                var idx = i;
                var entry = new MenuFlyoutItem
                {
                    Text = GroupPalette[i].Name + (i == current.ColorIndex ? "  ✓" : ""),
                };
                entry.Click += (_, _) => SetGroupColor(current, idx);
                colors.Items.Add(entry);
            }
            sub.Items.Add(colors);

            var leave = new MenuFlyoutItem { Text = "从组中移除" };
            leave.Click += (_, _) => LeaveGroup(tab);
            sub.Items.Add(leave);

            var closeAll = new MenuFlyoutItem { Text = "鍏抽棴鏁寸粍" };
            closeAll.Click += (_, _) => CloseGroup(current);
            sub.Items.Add(closeAll);
        }

        var others = _groups.Where(g => g.Id != tab.GroupId).ToList();
        if (others.Count > 0)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            var moveTo = new MenuFlyoutSubItem { Text = "娣诲姞鍒扮粍" };
            foreach (var g in others)
            {
                var target = g;
                var entry = new MenuFlyoutItem { Text = "鈼?" + target.Name };
                entry.Click += (_, _) => JoinGroup(tab, target);
                moveTo.Items.Add(entry);
            }
            sub.Items.Add(moveTo);
        }
    }

    // ---- 新标签页编辑模式拖拽：WebView2 按下后不派发 mousemove，改由宿主轮询光标喂给页面 ----
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _gridDragTimer;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private void StartGridDragPoll(BrowserTab tab)
    {
        StopGridDragPoll();
        Log("[grid] poll start, core=" + (tab.Core is null ? "null" : "ok"));
        if (tab.Core is null) return;

        var core = tab.Core;
        var view = tab.View;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        var timer = this.DispatcherQueue.CreateTimer();
        Log("[grid] timer created");
        timer.Interval = TimeSpan.FromMilliseconds(30);
        timer.Tick += async (_, _) =>
        {
            try
            {
                if (!GetCursorPos(out var pt)) return;
                if (!ScreenToClient(hwnd, ref pt)) return;

                double scale = view.XamlRoot?.RasterizationScale ?? 1.0;
                var origin = view.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                double x = pt.X / scale - origin.X;
                double y = pt.Y / scale - origin.Y;
                bool pressed = (GetAsyncKeyState(0x01) & 0x8000) != 0;

                await core.ExecuteScriptAsync("window.__awaGridPointer&&window.__awaGridPointer(" + x.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "," + y.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "," + (pressed ? 1 : 0) + ")");
            }
            catch (Exception ex)
            {
                Log("[grid] tick error: " + ex.GetType().Name + " " + ex.Message);
                StopGridDragPoll();
            }
        };
        _gridDragTimer = timer;
        timer.Start();
    }

    private void StopGridDragPoll()
    {
        _gridDragTimer?.Stop();
        _gridDragTimer = null;
    }

    // 新标签页进入编辑模式时自动开始喂光标：不依赖页面 postMessage（那条链路在
    // WebView2 里不稳），改为宿主定期读一次编辑状态，需要时启动 30ms 轮询。
    private bool _gridWatchStarted;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _gridWatchTimer;

    internal void StartGridWatch()
    {
        if (_gridWatchStarted) return;
        _gridWatchStarted = true;

        var watch = this.DispatcherQueue.CreateTimer();
        watch.Interval = TimeSpan.FromMilliseconds(1500);
        watch.Tick += async (_, _) =>
        {
            try
            {
                var tab = _active;
                var core = tab?.Core;
                if (core is null)
                {
                    if (_gridDragTimer is not null) StopGridDragPoll();
                    return;
                }

                var res = await core.ExecuteScriptAsync(
                    "document.body&&document.body.classList.contains('grid-editing')?1:0");
                bool editing = (res ?? string.Empty).Trim('"') == "1";

                if (editing && _gridDragTimer is null) StartGridDragPoll(tab!);
                else if (!editing && _gridDragTimer is not null) StopGridDragPoll();
            }
            catch
            {
                StopGridDragPoll();
            }
        };
        _gridWatchTimer = watch;
        watch.Start();
    }
}

/// <summary>一个标签页组。</summary>
public sealed class TabGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int ColorIndex { get; set; }
    public bool Collapsed { get; set; }
}
