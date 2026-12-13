using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.System.Power;

namespace MiniBrowser;

/// <summary>
/// 0.0.2 性能优化：标签休眠（含白名单与分钟数）、节能模式、游戏加速、启动预热、性能建议。
/// 所有判断都放在一个 20 秒的节拍里跑，避免多套定时器互相踩。
/// </summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<int, DateTime> _tabActiveAt = new();
    private readonly HashSet<int> _sleepingTabIds = new();
    private DispatcherQueueTimer? _perfTimer;
    private bool _gameBoostApplied;
    private DateTime _lastPerfHintAt = DateTime.MinValue;

    /// <summary>启动时调一次。</summary>
    internal void StartPerformanceServices()
    {
        if (_perfTimer is not null) return;
        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null) return;

        _perfTimer = queue.CreateTimer();
        _perfTimer.Interval = TimeSpan.FromSeconds(20);
        _perfTimer.Tick += (_, _) => PerformanceTick();
        _perfTimer.Start();

        if (BrowserStore.Settings.PreloadPages) _ = WarmUpRuntimeAsync();
    }

    /// <summary>切换标签时调：记录活跃时间并唤醒（休眠过的标签要 Resume）。</summary>
    internal void NoteTabActivated(BrowserTab tab)
    {
        _tabActiveAt[tab.Id] = DateTime.Now;
        if (!_sleepingTabIds.Remove(tab.Id)) return;
        try { tab.Core?.Resume(); } catch { /* 已经醒着就算了 */ }
    }

    /// <summary>标签关闭时调。</summary>
    internal void ForgetTabPerfState(BrowserTab tab)
    {
        _tabActiveAt.Remove(tab.Id);
        _sleepingTabIds.Remove(tab.Id);
    }

    internal bool IsTabSleeping(BrowserTab tab) => _sleepingTabIds.Contains(tab.Id);

    // ── 节拍 ──
    private void PerformanceTick()
    {
        var now = DateTime.Now;
        var active = _tabs.FirstOrDefault(t => ReferenceEquals(t.Item, Tabs.SelectedItem));

        // 1) 标签休眠
        var minutes = BrowserStore.Settings.TabSleepMinutes;
        if (BrowserStore.Settings.EnergySaver && IsSystemEnergySaverOn())
            minutes = minutes <= 0 ? 2 : Math.Min(minutes, 2);

        if (minutes > 0)
        {
            foreach (var tab in _tabs.ToList())
            {
                if (ReferenceEquals(tab, active)) continue;
                if (_sleepingTabIds.Contains(tab.Id)) continue;
                if (IsSleepWhitelisted(tab)) continue;
                if (!_tabActiveAt.TryGetValue(tab.Id, out var at)) { _tabActiveAt[tab.Id] = now; continue; }
                if ((now - at).TotalMinutes < minutes) continue;
                _ = SleepTabAsync(tab);
            }
        }

        // 3) 游戏加速
        ApplyGameBoost(DetectGameRunning());

        // 5) 性能建议
        if (BrowserStore.Settings.PerfDetector) _ = PerfScanAsync(active);
    }

    // ── 1) 休眠 ──
    private async Task SleepTabAsync(BrowserTab tab)
    {
        var core = tab.Core;
        if (core is null || _sleepingTabIds.Contains(tab.Id)) return;
        _sleepingTabIds.Add(tab.Id);
        try
        {
            await core.TrySuspendAsync();
        }
        catch
        {
            // 正在播视频/放音乐时内核会拒绝，醒了就醒了
            _sleepingTabIds.Remove(tab.Id);
        }
    }

    private bool IsSleepWhitelisted(BrowserTab tab)
    {
        var list = BrowserStore.Settings.TabSleepWhitelist;
        if (list is null || list.Count == 0) return false;
        var address = (tab.Address ?? "").ToLowerInvariant();
        if (address.Length == 0) return false;
        foreach (var raw in list)
        {
            var d = (raw ?? "").Trim().ToLowerInvariant();
            if (d.Length > 0 && address.Contains(d)) return true;
        }
        return false;
    }

    // ── 2) 节能 ──
    private static bool IsSystemEnergySaverOn()
    {
        try { return PowerManager.EnergySaverStatus == EnergySaverStatus.On; }
        catch { return false; }
    }

    // ── 3) 游戏加速 ──
    private static readonly string[] GameProcessNames =
    {
        "gta5", "gtav", "rdr2", "cs2", "csgo", "valorant", "league of legends",
        "leagueclient", "tslgame", "pubg", "apex_legends", "dota2", "overwatch",
        "genshinimpact", "yuanshen", "starrail", "minecraft", "eldenring",
        "nfs", "forza", "deathstranding", "cyberpunk2077", "wuthering"
    };

    private static bool DetectGameRunning()
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                string name;
                try { name = p.ProcessName.ToLowerInvariant(); } catch { continue; }
                foreach (var g in GameProcessNames)
                {
                    if (name == g || name.StartsWith(g, StringComparison.Ordinal)) return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void ApplyGameBoost(bool running)
    {
        if (!BrowserStore.Settings.GameBoost) running = false;
        if (running == _gameBoostApplied) return;
        _gameBoostApplied = running;

        try
        {
            foreach (var p in Process.GetProcessesByName("msedgewebview2"))
            {
                try
                {
                    p.PriorityClass = running ? ProcessPriorityClass.Idle : ProcessPriorityClass.Normal;
                }
                catch { /* 权限不足就跳过 */ }
            }
        }
        catch { }

        if (!running) return;

        // 进游戏立刻把非活动标签收起来
        var active = _tabs.FirstOrDefault(t => ReferenceEquals(t.Item, Tabs.SelectedItem));
        foreach (var tab in _tabs.ToList())
        {
            if (ReferenceEquals(tab, active)) continue;
            if (IsSleepWhitelisted(tab)) continue;
            _ = SleepTabAsync(tab);
        }
        _tabActiveAt.Clear();
        _tabActiveAt[active?.Id ?? -1] = DateTime.Now;
    }

    // ── 4) 启动预热 ──
    private static async Task WarmUpRuntimeAsync()
    {
        try { await CoreWebView2Environment.CreateAsync(); } catch { }
    }

    // ── 5) 性能建议 ──
    private async Task PerfScanAsync(BrowserTab? active)
    {
        if (active?.Core is null) return;
        if (_sleepingTabIds.Contains(active.Id)) return;
        if ((DateTime.Now - _lastPerfHintAt).TotalMinutes < 3) return;

        int mb;
        try
        {
            var raw = await active.Core.ExecuteScriptAsync(
                "(function(){try{var m=performance.memory;return m?Math.round(m.usedJSHeapSize/1048576):0}catch(e){return 0}})()");
            if (!int.TryParse((raw ?? "").Trim('"'), out mb)) return;
        }
        catch { return; }

        if (mb < BrowserStore.Settings.PerfHintMb) return;
        _lastPerfHintAt = DateTime.Now;
        IslandShowPerfHint(active, mb);
    }

    private void IslandShowPerfHint(BrowserTab tab, int mb)
    {
        var host = (tab.Address ?? "").Replace("https://", "").Replace("http://", "");
        var slash = host.IndexOf('/');
        if (slash > 0) host = host[..slash];
        if (host.Length == 0) host = "这个标签";

        _islandKind = IslandKind.Info;
        SetIslandText("这个标签有点重", $"{host} · {mb} MB，要不要让它歇会", true);
        BuildIslandActions(
            ("置于睡眠", () => { _ = SleepTabAsync(tab); HideIsland(); }),
            ("关闭标签页", () => { CloseTab(tab); HideIsland(); }));
        IslandActions.Visibility = Visibility.Visible;
        ShowIsland();
    }
}
