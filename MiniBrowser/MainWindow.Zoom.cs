using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MiniBrowser;

public sealed partial class MainWindow
{
    private const int ZoomStepPercent = 10;
    private const int ZoomMinPercent = 25;
    private const int ZoomMaxPercent = 500;
    private bool _zoomReflectionLogged;

    /// <summary>按当前标签调整缩放：每次 +/-10%，范围 25%–500%。</summary>
    private void AdjustZoom(int deltaPercent)
    {
        var tab = _active;
        if (tab?.Core is null)
        {
            return;
        }

        var next = Math.Clamp(tab.ZoomPercent + deltaPercent, ZoomMinPercent, ZoomMaxPercent);
        tab.ZoomPercent = next;
        ApplyTabZoom(tab, log: true);
        IslandShowZoom(next);
    }

    /// <summary>缩放重置回默认 100%。</summary>
    private void ResetZoomToDefault()
    {
        var tab = _active;
        if (tab?.Core is null)
        {
            return;
        }

        tab.ZoomPercent = 100;
        ApplyTabZoom(tab, log: true);
        IslandShowZoom(100);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => AdjustZoom(+ZoomStepPercent);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => AdjustZoom(-ZoomStepPercent);

    private void ZoomReset_Click(object sender, RoutedEventArgs e) => ResetZoomToDefault();

    private void MoreMenu_Opening(object sender, object e) => UpdateZoomMenuText();

    private void UpdateZoomMenuText()
    {
        var percent = _active?.ZoomPercent ?? 100;
        ZoomStatusMenuItem.Text = Localization.F("zoomCurrent", percent + "%");
    }

    /// <summary>把标签的 ZoomPercent 套到页面。</summary>
    private void ApplyTabZoom(BrowserTab tab, bool log = false)
    {
        var percent = Math.Clamp(tab.ZoomPercent, ZoomMinPercent, ZoomMaxPercent);
        var factor = percent / 100.0;

        if (TrySetNativeZoom(tab.View, factor))
        {
            tab.ZoomUsesFallback = false;
            if (log)
            {
                Log($"[zoom] native percent={percent}% factor={factor.ToString("0.###", CultureInfo.InvariantCulture)}");
            }
            return;
        }

        tab.ZoomUsesFallback = true;
        if (log)
        {
            Log($"[zoom] fallback css percent={percent}%");
        }
        _ = ApplyZoomFallbackAsync(tab, factor);
    }

    /// <summary>
    /// WinUI 3 的 WebView2 控件目前没有公开 ZoomFactor；
    /// 尝试从控件里的 CoreWebView2Controller 反射设置原生 ZoomFactor。
    /// 设置成功时浏览器缩放会重排页面，比页面级 pinch 缩放更接近 Edge/Chrome。
    /// </summary>
    private bool TrySetNativeZoom(WebView2 view, double factor)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var t = view.GetType();
            var direct = t.GetProperty("ZoomFactor", flags);
            if (direct is not null && direct.CanWrite && direct.GetIndexParameters().Length == 0
                && direct.PropertyType == typeof(double))
            {
                direct.SetValue(view, factor);
                return true;
            }

            foreach (var field in t.GetFields(flags))
            {
                if (field.IsStatic)
                {
                    continue;
                }

                object? value = null;
                try { value = field.GetValue(view); } catch { }
                if (value is not null && TrySetZoomFactorOnObject(value, factor, flags))
                {
                    return true;
                }
            }

            foreach (var property in t.GetProperties(flags))
            {
                if (property.GetIndexParameters().Length != 0 || !property.CanRead)
                {
                    continue;
                }

                var pn = property.Name;
                if (!pn.Contains("controller", StringComparison.OrdinalIgnoreCase)
                    && !pn.Contains("CoreWebView2", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                object? value = null;
                try { value = property.GetValue(view); } catch { }
                if (value is not null && TrySetZoomFactorOnObject(value, factor, flags))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_zoomReflectionLogged)
            {
                _zoomReflectionLogged = true;
                Log("[zoom] native reflection failed: " + ex.Message);
            }
        }

        if (!_zoomReflectionLogged)
        {
            _zoomReflectionLogged = true;
            try
            {
                var names = string.Join(", ", view.GetType().GetFields(flags)
                    .Select(f => f.Name + ":" + f.FieldType.Name));
                Log("[zoom] no native zoom property; fields=" + names);
            }
            catch
            {
            }
        }

        return false;
    }

    private static bool TrySetZoomFactorOnObject(object target, double factor, BindingFlags flags)
    {
        try
        {
            var prop = target.GetType().GetProperty("ZoomFactor", flags);
            if (prop is not null && prop.CanWrite && prop.PropertyType == typeof(double)
                && prop.GetIndexParameters().Length == 0)
            {
                prop.SetValue(target, factor);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private async Task ApplyZoomFallbackAsync(BrowserTab tab, double factor)
    {
        try
        {
            var core = tab.Core;
            if (core is null)
            {
                return;
            }

            var js = Math.Abs(factor - 1.0) < 0.001
                ? "try{document.documentElement.style.zoom='';}catch(e){}"
                : "try{document.documentElement.style.zoom='" +
                  factor.ToString("0.###", CultureInfo.InvariantCulture) + "';}catch(e){}";
            await core.ExecuteScriptAsync(js);
        }
        catch
        {
            // 页面 navigate 过程中可能拒绝脚本，NavigationCompleted 后会重试
        }
    }

    /// <summary>灵动岛显示当前缩放比例，并提供 - / + / 重置按钮。</summary>
    private void IslandShowZoom(int percent)
    {
        if (!IslandEnabled)
        {
            return;
        }

        var sameZoomIsland = _islandKind == IslandKind.Zoom
                             && IslandHost.Visibility == Visibility.Visible;

        _islandKind = IslandKind.Zoom;
        _islandStickyExternal = false;
        _islandDownloadActive = false;
        _islandExternalUri = null;
        StopSpecLoop();

        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE8A3";
        IslandIcon.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        IslandPct.Text = string.Empty;
        IslandAllowAlways.Visibility = Visibility.Collapsed;
        IslandMusicCtl.Visibility = Visibility.Collapsed;
        IslandSpectrum.Visibility = Visibility.Collapsed;

        SetIslandText($"缩放 {percent}%", "", false);
        if (!sameZoomIsland)
        {
            BuildIslandActions(
                ("−", () => AdjustZoom(-ZoomStepPercent)),
                ("＋", () => AdjustZoom(+ZoomStepPercent)),
                ("重置", ResetZoomToDefault));
        }

        _islandExpanded = true;
        _islandHover = true;
        IslandActions.Visibility = Visibility.Visible;

        ShowIsland();
        ScheduleIslandHide(4);
        // 缩放按钮需要一直可点，因此不能被“展开不自动收”的保护拖住
        _islandHideRespectExpanded = false;
    }
}
