using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Microsoft.UI.Windowing;

namespace MiniBrowser;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HwndNotTopmost = new(-2);
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>标题栏上一次落地时的状态（深浅 + 是否有材质），用于幂等判断，避免无意义重绘。</summary>
    private bool? _titleBarDark;
    private bool? _titleBarHasBackdrop;

    /// <summary>把窗口从"总在最前"里摘出来，防止上一次（尤其是自动化）留下的置顶状态。</summary>
    private void EnsureNotTopmost()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            SetWindowPos(hwnd, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch
        {
            // 拿不到 HWND 就算了，最多是恢复上一次的层级状态
        }
    }

    /// <summary>标题栏上的置顶按钮：在总在最前 / 普通层级之间切换。</summary>
    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var on = TopmostBtn.IsChecked == true;
            SetWindowPos(hwnd, on ? HwndTopmost : HwndNotTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);
            ToolTipService.SetToolTip(TopmostBtn, on ? "取消置顶" : "窗口置顶");
        }
        catch
        {
            // 拿不到 HWND 时保持原状态，不影响其它功能
        }
    }

    /// <summary>标题栏配色跟随主题，让最小化/最大化/关闭按钮和深色界面一致。</summary>
    private void ApplyTitleBarTheme()
    {
        try
        {
            // 幂等：同一套（深浅 + 有无材质）重复调用没有意义，
            // 但每次都重设 AppTitleBar.Background 会让标题栏重绘一帧，表现出来就是"闪"。
            var bar = AppWindow.TitleBar;

            // 先把「到底是不是深色」这件事定死：ActualTheme 为 Default 表示还没结算，
            // 这时退回应用请求的主题，再退回系统主题。
            var theme = ShellGrid.ActualTheme;
            if (theme == ElementTheme.Default)
            {
                theme = Application.Current.RequestedTheme == ApplicationTheme.Dark
                    ? ElementTheme.Dark
                    : ElementTheme.Light;
            }

            var dark = theme == ElementTheme.Dark;

            if (_titleBarDark == dark && _titleBarHasBackdrop == (SystemBackdrop is not null))
            {
                return;
            }

            _titleBarDark = dark;
            _titleBarHasBackdrop = SystemBackdrop is not null;

            // 标题栏底色自己画，不依赖主题资源解析顺序 —— 它跟按钮字形必须成对出现，
            // 否则就会出现"浅色字形 + 浅色底"这种看不清的组合（系统深色 + 应用浅色时必现）。
            //
            // 但有个例外：开了系统背景材质（云母/亚克力）时标题栏必须让位成透明，
            // 否则材质被这层纯色盖住 —— 这正是"重启后标题栏又变纯色"的原因：
            // 启动末尾又跑了一次本方法，把 ApplyBackdrop 设好的 Transparent 覆盖掉了。
            AppTitleBar.Background = SystemBackdrop is not null
                ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
                : new Microsoft.UI.Xaml.Media.SolidColorBrush(dark
                    ? Windows.UI.Color.FromArgb(255, 0x1B, 0x1E, 0x25)
                    : Windows.UI.Color.FromArgb(255, 0xF3, 0xF4, 0xF6));

            var glyph = dark ? Windows.UI.Color.FromArgb(255, 0xE7, 0xE9, 0xEE)
                             : Windows.UI.Color.FromArgb(255, 0x1B, 0x1E, 0x25);

            bar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            bar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            bar.ButtonForegroundColor = glyph;
            bar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 0x9A, 0xA3, 0xB2);
            bar.ButtonHoverBackgroundColor = dark
                ? Windows.UI.Color.FromArgb(255, 0x2B, 0x30, 0x3A)
                : Windows.UI.Color.FromArgb(255, 0xE5, 0xE7, 0xEB);
            bar.ButtonPressedBackgroundColor = dark
                ? Windows.UI.Color.FromArgb(255, 0x35, 0x3B, 0x47)
                : Windows.UI.Color.FromArgb(255, 0xD5, 0xD8, 0xDE);
        }
        catch
        {
            // 拿不到 TitleBar 就保持默认配色
        }
    }

    /// <summary>显示名（窗口标题、任务栏、设置页里的称呼都用它）。</summary>
    internal const string AppDisplayName = "awaStar";

    private const string HomePage = "https://www.bing.com";
    private const string NewTabTitle = "新标签页";

    // 本地新标签页：WebView2 的虚拟域名映射，指向 Assets\newtab.html
    private const string NewTabHost = "minibrowser.local";
    private const string NewTabPage = "https://" + NewTabHost + "/newtab.html";

    /// <summary>Edge 加载项商店首页（拼图面板"获取扩展"用）。</summary>
    private const string EdgeStoreHome = "https://microsoftedge.microsoft.com/addons/Microsoft-Edge-Extensions-Home";

    /// <summary>扩展只加载一次，避免每个标签页重复注册。</summary>
    private bool _extensionsLoaded;

    /// <summary>
    /// 网页里的键盘焦点属于 WebView2 的子进程，XAML 的 KeyboardAccelerator 收不到。
    /// 所以在每份文档创建时注入监听器，把浏览器级快捷键 postMessage 回来。
    /// </summary>
    private const string ShortcutBridgeScript = """
        (function () {
            if (window.__miniBrowserBridge) { return; }
            window.__miniBrowserBridge = true;
            document.addEventListener('keydown', function (e) {
                var k = (e.key || '').toLowerCase();
                var ctrl = e.ctrlKey || e.metaKey;
                var msg = null;
                if (ctrl && !e.altKey && (k === '=' || k === '+' || e.code === 'NumpadAdd')) {
                    msg = 'zoom-in';
                } else if (ctrl && !e.altKey && (k === '-' || k === '_' || e.code === 'NumpadSubtract')) {
                    msg = 'zoom-out';
                } else if (ctrl && e.shiftKey && k === 'tab') {
                    msg = 'prev-tab';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'n') {
                    msg = 'new-inprivate';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 't') {
                    msg = 'reopen-tab';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'a') {
                    msg = 'tab-search';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'b') {
                    msg = 'bm-panel';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'h') {
                    msg = 'history';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'o') {
                    msg = 'bookmarks';
                } else if (ctrl && !e.altKey && !e.shiftKey) {
                    if (k === 't') { msg = 'new-tab'; }
                    else if (k === 'w') { msg = 'close-tab'; }
                    else if (k === 'l') { msg = 'focus-address'; }
                    else if (k === 'r') { msg = 'reload'; }
                    else if (k === 'tab') { msg = 'next-tab'; }
                    else if (k === 'f') { msg = 'find'; }
                    else if (k === 'm') { msg = 'mute'; }
                    else if (k === 'd') { msg = 'bookmark'; }
                    else if (k === 'h') { msg = 'history'; }
                    else if (k === 'j') { msg = 'downloads'; }
                    else if (k === ',') { msg = 'settings'; }
                } else if (e.altKey && !ctrl && !e.shiftKey && !e.altGraph) {
                    if (k === 'arrowleft') { msg = 'back'; }
                    else if (k === 'arrowright') { msg = 'forward'; }
                } else if (!ctrl && !e.altKey && !e.shiftKey && k === 'f5') {
                    msg = 'reload';
                } else if (!ctrl && !e.altKey && !e.shiftKey && k === 'f12') {
                    msg = 'devtools';
                } else if (ctrl && e.shiftKey && !e.altKey && k === 'i') {
                    msg = 'devtools';
                }
                if (msg) {
                    e.preventDefault();
                    e.stopPropagation();
                    window.chrome.webview.postMessage(msg);
                }
            }, true);

            // 页内查找：调用浏览器传来的文本，找下一处/上一处
            window.__mbFind = function (text, back) {
                try {
                    if (!text) { return JSON.stringify({ found: false, total: 0 }); }
                    var sel = window.getSelection();
                    if (sel && sel.removeAllRanges) { sel.removeAllRanges(); }
                    var found = window.find(text, false, !!back, true, false, false, false);
                    var total = 0;
                    try {
                        var hay = (document.body ? document.body.innerText : '').toLowerCase();
                        var needle = String(text).toLowerCase();
                        var i = 0;
                        while (needle.length > 0 && (i = hay.indexOf(needle, i)) !== -1) {
                            total++;
                            i += needle.length;
                        }
                    } catch (e2) { }
                    return JSON.stringify({ found: !!found, total: total });
                } catch (e3) {
                    return JSON.stringify({ found: false, total: 0 });
                }
            };
        })();
        """;

    /// <summary>
    /// 密码采集与自动填充。两个方向：
    /// ① 表单提交时把「站点 + 用户名 + 密码」送回宿主，交给 PasswordVault 加密存盘；
    /// ② 页面出现密码框时向宿主要这门站点的记录，宿主再回调 __mbPwFill 填进去。
    /// 只在用户自己开的开关（passwordAutofill）生效时才动作，宿主会二次判断。

    private const string PasswordBridgeScript = """
        (function () {
            if (window.__miniBrowserPw) { return; }
            window.__miniBrowserPw = true;

            function post(obj) {
                try { window.chrome.webview.postMessage(obj); } catch (e) { }
            }

            function visible(el) {
                if (!el) { return false; }
                if (el.disabled || el.readOnly) { return false; }
                var box = el.getBoundingClientRect();
                return box.width > 0 && box.height > 0;
            }

            function passwordBoxes() {
                var list = document.querySelectorAll('input[type="password"]');
                var out = [];
                for (var i = 0; i < list.length; i++) {
                    if (visible(list[i])) { out.push(list[i]); }
                }
                return out;
            }

            // 在同一个表单（或整页）里猜用户名输入框
            function findUserBox(pw) {
                var scope = pw.form || pw.closest('form') || document;
                var inputs = scope.querySelectorAll('input');
                var loose = null;
                for (var i = 0; i < inputs.length; i++) {
                    var el = inputs[i];
                    if (!visible(el) || el.type === 'password' || el.type === 'hidden') { continue; }
                    if (!loose) { loose = el; }
                    var hint = ((el.name || '') + ' ' + (el.id || '') + ' ' + (el.autocomplete || '')
                        + ' ' + (el.placeholder || '') + ' ' + (el.type || '')).toLowerCase();
                    if (/user|email|login|account|phone|mobi|id$/.test(hint)) { return el; }
                }
                return loose;
            }

            function setValue(el, value) {
                if (!el || value === null || value === undefined) { return; }
                var proto = Object.getPrototypeOf(el);
                var desc = Object.getOwnPropertyDescriptor(proto, 'value');
                if (desc && desc.set) { desc.set.call(el, value); } else { el.value = value; }
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
            }

            var askedOrigin = null;

            function askForFill() {
                var boxes = passwordBoxes();
                if (!boxes.length) { return; }
                var target = null;
                for (var i = 0; i < boxes.length; i++) {
                    if (!boxes[i].dataset.mbFilled) { target = boxes[i]; break; }
                }
                if (!target) { return; }
                var origin = location.origin;
                if (askedOrigin === origin) { return; }
                askedOrigin = origin;
                post({ cmd: 'pwForOrigin', origin: origin });
            }

            // 宿主回填
            window.__mbPwFill = function (items) {
                if (!items || !items.length) { return; }
                var boxes = passwordBoxes();
                if (!boxes.length) { return; }

                var pw = null;
                for (var i = 0; i < boxes.length; i++) {
                    if (!boxes[i].dataset.mbFilled) { pw = boxes[i]; break; }
                }
                if (!pw) { return; }

                var item = items[0];
                var user = findUserBox(pw);
                if (user) {
                    setValue(user, item.username);
                    user.dataset.mbFilled = '1';
                }
                setValue(pw, item.password);
                pw.dataset.mbFilled = '1';
            };

            // 提交时采集：只在用户真的敲了密码的情况下才发
            document.addEventListener('submit', function (e) {
                try {
                    var form = e.target;
                    if (!form || !form.querySelector) { return; }
                    var boxes = form.querySelectorAll('input[type="password"]');
                    for (var i = 0; i < boxes.length; i++) {
                        var pw = boxes[i];
                        if (!pw.value) { continue; }
                        var user = findUserBox(pw);
                        post({
                            cmd: 'pwCapture',
                            origin: location.origin,
                            username: user ? user.value : '',
                            password: pw.value
                        });
                        break;
                    }
                } catch (e2) { }
            }, true);

            // 有些站点用 JS 直接跳转而不触发 submit，退一步：点击含“登录/登陆/提交”的按钮时兜一下
            document.addEventListener('click', function (e) {
                try {
                    var btn = e.target;
                    if (!btn || !btn.closest) { return; }
                    var clickable = btn.closest('button, input[type="submit"], [role="button"]');
                    if (!clickable) { return; }
                    var label = (clickable.innerText || clickable.value || '').trim();
                    if (label.length > 12 || !/登录|登陆|登入|提交|继续|sign\s*in|log\s*in|submit|continue/i.test(label)) { return; }
                    var boxes = passwordBoxes();
                    for (var i = 0; i < boxes.length; i++) {
                        if (!boxes[i].value) { continue; }
                        var user = findUserBox(boxes[i]);
                        post({
                            cmd: 'pwCapture',
                            origin: location.origin,
                            username: user ? user.value : '',
                            password: boxes[i].value
                        });
                        break;
                    }
                } catch (e3) { }
            }, true);

            function start() {
                // 等站点自己的脚本铺完表单再问，太早问会白跑一趟
                setTimeout(askForFill, 700);
                setTimeout(askForFill, 2500);
            }

            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', start);
            } else {
                start();
            }

            // 单页应用切换路由后密码框可能是后出现的
            try {
                var mo = new MutationObserver(function () {
                    if (passwordBoxes().length) { setTimeout(askForFill, 400); }
                });
                mo.observe(document.documentElement, { childList: true, subtree: true });
            } catch (e4) { }
        })();
        """;

    /// <summary>
    /// Edge 加载项商店是 SPA，"获取"按钮走的是浏览器的扩展安装通道，WebView2 里没有这条路。
    /// 这里在商店详情页右下角挂一个自己的按钮，点一下把扩展 ID 交给宿主去下载安装。
    /// 只在 detail 页出现；装过/已装的会显示状态，不会重复装。
    /// </summary>
    private const string StoreInstallScript = """
        (function () {
            if (window.__awaStarStore) { return; }
            window.__awaStarStore = true;

            var BTN_ID = '__awaStarInstallBtn';
            var PANEL_ID = '__awaStarProgPanel';
            var lastId = '';
            var busy = false;
            var creepTimer = null;
            var shownAt = 0;

            // 装扩展时在按钮上方挂一条真的进度条：真实百分比优先，
            // 拿不到总大小时用缓动爬升（最高 92%），至少显示 620ms 才收起。
            function ensurePanel() {
                var p = document.getElementById(PANEL_ID);
                if (p) return p;
                p = document.createElement('div');
                p.id = PANEL_ID;
                p.style.cssText = [
                    'position:fixed', 'right:24px', 'bottom:76px', 'z-index:2147483647',
                    'width:236px', 'padding:12px 14px', 'border-radius:14px',
                    'background:rgba(24,26,32,.96)', 'color:#E7E9EE',
                    'font:500 12.5px/1.5 "Segoe UI","Microsoft YaHei",sans-serif',
                    'box-shadow:0 10px 28px rgba(0,0,0,.45)',
                    'border:1px solid rgba(255,255,255,.08)', 'display:none'
                ].join(';');
                p.innerHTML =
                    '<div id="__awaStarProgTitle" style="margin-bottom:8px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap"></div>' +
                    '<div style="height:6px;border-radius:999px;background:rgba(255,255,255,.14);overflow:hidden">' +
                    '<div id="__awaStarProgBar" style="height:100%;width:0%;border-radius:999px;' +
                    'background:linear-gradient(90deg,#4C8BF5,#8B5CF6);transition:width .18s ease"></div></div>' +
                    '<div id="__awaStarProgText" style="margin-top:7px;color:#9AA3B2;font-size:11.5px"></div>';
                document.body.appendChild(p);
                return p;
            }

            function setProg(width, text) {
                var bar = document.getElementById('__awaStarProgBar');
                var t = document.getElementById('__awaStarProgText');
                if (bar) bar.style.width = Math.max(0, Math.min(100, width)) + '%';
                if (t && text != null) t.textContent = text;
            }

            function beginProg(name) {
                var p = ensurePanel();
                var title = document.getElementById('__awaStarProgTitle');
                if (title) title.textContent = '正在安装 ' + (name || '扩展');
                p.style.display = 'block';
                setProg(4, '准备下载…');
                shownAt = Date.now();
                if (creepTimer) clearInterval(creepTimer);
                creepTimer = setInterval(function () {
                    var bar = document.getElementById('__awaStarProgBar');
                    if (!bar) return;
                    var w = parseFloat(bar.style.width) || 0;
                    if (w < 92) bar.style.width = (w + Math.max(0.6, (92 - w) * 0.08)) + '%';
                }, 110);
            }

            function endProg(ok, text) {
                if (creepTimer) { clearInterval(creepTimer); creepTimer = null; }
                setProg(ok ? 100 : (parseFloat((document.getElementById('__awaStarProgBar') || {}).style?.width) || 0), text || '');
                var bar = document.getElementById('__awaStarProgBar');
                if (bar && !ok) bar.style.background = 'linear-gradient(90deg,#EF4444,#B91C1C)';
                var wait = Math.max(0, 620 - (Date.now() - shownAt));
                setTimeout(function () {
                    var p = document.getElementById(PANEL_ID);
                    if (p) p.style.display = 'none';
                    if (bar) { bar.style.width = '0%'; bar.style.background = 'linear-gradient(90deg,#4C8BF5,#8B5CF6)'; }
                }, wait);
            }

            function currentId() {
                var m = location.pathname.match(/\/addons\/detail\/(?:[^\/]+\/)?([a-p]{32})/i);
                return m ? m[1].toLowerCase() : '';
            }

            function pageName() {
                var h1 = document.querySelector('h1');
                if (h1 && h1.textContent) return h1.textContent.trim();
                var t = document.title || '';
                return t.split('-')[0].trim();
            }

            function makeBtn() {
                var b = document.getElementById(BTN_ID);
                if (b) return b;
                b = document.createElement('button');
                b.id = BTN_ID;
                b.textContent = '用 awaStar 安装';
                b.style.cssText = [
                    'position:fixed', 'right:24px', 'bottom:24px', 'z-index:2147483647',
                    'padding:10px 18px', 'border:0', 'border-radius:999px',
                    'background:linear-gradient(135deg,#4C8BF5,#8B5CF6)',
                    'color:#fff', 'font:600 14px/1.2 "Segoe UI","Microsoft YaHei",sans-serif',
                    'cursor:pointer', 'box-shadow:0 8px 24px rgba(76,139,245,.45)',
                    'transition:transform .12s ease,opacity .12s ease'
                ].join(';');
                b.addEventListener('mouseenter', function () { b.style.transform = 'translateY(-1px)'; });
                b.addEventListener('mouseleave', function () { b.style.transform = 'none'; });
                b.addEventListener('click', function () {
                    if (busy) return;
                    var id = currentId();
                    if (!id) return;
                    busy = true;
                    b.textContent = '正在安装…';
                    b.style.opacity = '0.75';
                    beginProg(pageName());
                    // 必须直接发对象：发字符串时宿主收到的 WebMessageAsJson 是转义后的
                    // JSON 文本（以引号开头），会被当成快捷键消息，命令就丢了。
                    window.chrome.webview.postMessage({
                        cmd: 'extInstall', id: id, name: pageName()
                    });
                    setTimeout(function () { busy = false; }, 3000);
                });
                document.body.appendChild(b);
                return b;
            }

            function sync() {
                var id = currentId();
                if (!id) {
                    var old = document.getElementById(BTN_ID);
                    if (old) old.remove();
                    lastId = '';
                    return;
                }
                var b = makeBtn();
                if (id !== lastId) {
                    lastId = id;
                    b.textContent = '用 awaStar 安装';
                    b.style.opacity = '1';
                }
            }

            // 宿主安装完成后会回调这里
            window.__awaStarInstalled = function (name) {
                endProg(true, '安装完成');
                var b = document.getElementById(BTN_ID);
                if (!b) return;
                b.textContent = '已安装：' + (name || '扩展');
                b.style.background = 'linear-gradient(135deg,#10B981,#059669)';
                setTimeout(function () {
                    b.textContent = '用 awaStar 安装';
                    b.style.background = 'linear-gradient(135deg,#4C8BF5,#8B5CF6)';
                    b.style.opacity = '1';
                }, 4000);
            };

            // 下载中：显示百分比（total 未知时 percent 为 -1，就显示"正在下载…"）
            window.__awaStarInstallProgress = function (percent) {
                if (percent >= 0) {
                    // 有真实百分比就用它，同时停掉缓动，避免两边抢着改宽度
                    if (creepTimer) { clearInterval(creepTimer); creepTimer = null; }
                    setProg(percent, Math.round(percent) + '%');
                } else {
                    setProg(parseFloat((document.getElementById('__awaStarProgBar') || {}).style?.width) || 6, '正在下载…');
                }
                var b = document.getElementById(BTN_ID);
                if (!b) return;
                b.textContent = percent >= 0 ? ('正在下载 ' + percent + '%') : '正在下载…';
                b.style.opacity = '0.9';
            };

            // 失败：把按钮还原，并把原因显示出来
            window.__awaStarInstallFailed = function (reason) {
                endProg(false, '安装失败');
                var b = document.getElementById(BTN_ID);
                if (!b) return;
                b.textContent = '安装失败，重试';
                b.style.background = 'linear-gradient(135deg,#EF4444,#B91C1C)';
                b.title = reason || '';
                setTimeout(function () {
                    b.textContent = '用 awaStar 安装';
                    b.style.background = 'linear-gradient(135deg,#4C8BF5,#8B5CF6)';
                    b.style.opacity = '1';
                }, 4000);
            };

            var timer = setInterval(sync, 700);
            window.addEventListener('popstate', sync);
            document.addEventListener('DOMContentLoaded', sync);
            setTimeout(sync, 600);
            window.addEventListener('beforeunload', function () { clearInterval(timer); });
        })();
        """;

    /// <summary>所有标签，顺序与 TabItems 一致。</summary>
    private readonly List<BrowserTab> _tabs = new();

    /// <summary>会话恢复期间不要回写，否则会把半成品状态存进文件。</summary>
    private bool _restoringSession;

    /// <summary>合并短时间内的多次状态变化，避免每敲一个字符就写盘。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sessionTimer;

    /// <summary>当前活动标签（SelectionChanged 维护，关闭标签时也会同步）。</summary>
    private BrowserTab? _active;

    private bool _bootstrapped;

    /// <summary>无痕标签共用的 WebView2 环境（里面每个控件挂 OTR profile）。</summary>
    private CoreWebView2Environment? _inPrivateEnv;

    /// <summary>常规标签共用的环境（带扩展开关）。</summary>
    private CoreWebView2Environment? _sharedEnv;

    /// <summary>扩展只在本进程加载一次。</summary>

    /// <summary>本次启动实际传给内核的代理参数（给设置页显示，用来确认“重启后真的生效了”）。</summary>
    private static string _bootProxyArgs = "（未记录）";

    public MainWindow()
    {
        InitializeComponent();

        // 0.0.2 工具箱：标签搜索浮层 / 截图提示条 / 收藏夹抽屉（全部代码创建，不进 XAML）
        BuildToolsUi();

        // 系统媒体会话（SMTC）：页面里没有播放器时（QQ音乐等）靠它拿歌名/进度/播放状态
        SmtcBridge.Start();

        Title = AppDisplayName;

        // 拼图面板每次打开前重算一遍列表（扩展可能刚装/刚停用）
        if (ExtBtn.Flyout is Microsoft.UI.Xaml.Controls.Flyout extFlyout)
            extFlyout.Opening += (_, _) => BuildExtPanel();

        // 任务栏 / 标题栏 / Alt+Tab 里的图标：用 awaStar.ico
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "awaStar.ico");
            if (File.Exists(ico))
                AppWindow.SetIcon(ico);
        }
        catch
        {
            // 换图标失败不影响启动
        }

        // 按当前显示器 DPI 折算成物理像素，否则 150% 缩放下 1440x920 只有 960x613 DIP，
        // 工具条和下载面板会被窗口右边裁掉
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi <= 0 ? 1.0 : dpi / 96.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(1280 * scale), workArea.Width - 80);
        var height = Math.Min((int)(860 * scale), workArea.Height - 80);
        AppWindow.Resize(new SizeInt32(width, height));

        // 自愈：曾经有自动化脚本为了让按键落到本窗口，临时把它设成了“总在最前”，
        // 结果那个标志留在窗口上，用户会觉得它永远盖着别的程序。每次启动清一次。
        EnsureNotTopmost();

        // 自绘标题栏：内容延伸到标题栏区域，配色跟主题走，不再是系统那条白条
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            // 不能只在这里算一次配色：构造时界面主题还没结算（ActualTheme 仍是 Default，
            // 而设置里的主题要等 OnRootLoaded 才应用），会把"系统深色 + 应用浅色"判成深色，
            // 于是浅色字形画在浅色标题栏上——最小化/最大化/关闭按钮就看不见了。
            // 改成跟随实际主题结算后重算。
            ShellGrid.ActualThemeChanged += (_, _) => ApplyTitleBarTheme();
        }
        catch
        {
            // 老版本 WindowsAppSDK 没这套 API 时，退回系统标题栏，功能不受影响
        }

        RootGrid.Loaded += OnRootLoaded;

        // 浏览器级快捷键统一在 RootGrid 上用 KeyDown 处理（不用 KeyboardAccelerator，
        // 免得它每次触发都弹一个「Ctrl+L」提示气泡）。
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RootGrid_KeyDown), true);

        // Tab 会被 XAML 的焦点导航先吃掉，普通 KeyDown 订阅根本等不到事件，
        // 必须用 handledEventsToo: true 才能截获 Ctrl(+Shift)+Tab。
        AddressBar.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(AddressBar_KeyDown), true);

        // 下载中心：历史列表 + 工具栏进度环 + 弹出面板
        InitDownloads();

        // 历史 / 书签 / 设置 / 地址栏补全 / 页内查找
        InitLibrary();

        // 界面文案按当前语言铺一遍（设置加载完才准，所以放在 InitLibrary 之后）
        ApplyUiLanguage();

        // 关闭窗口是最后一次可靠落盘的机会：这里同步写，并标记"这次是正常退出"，
        // 下次启动就不会拿这份快照来问用户要不要恢复。
        Closed += (_, _) =>
        {
            PersistSession(cleanExit: true);
            BrowserStore.Save();
        };
    }

    // ───────────────────────── 启动 ─────────────────────────

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnRootLoaded;
        if (_bootstrapped) return;
        _bootstrapped = true;

        // 所有标签共用同一份 user data folder，绝不碰 Edge 的目录。
        // WinAppSDK 2.x 的 WebView2 走 CsWinRT 投影，托管侧没有
        // CoreWebView2Environment.CreateAsync(folder, folder, options) 那组重载
        // 因此用官方支持的环境变量覆盖，再让控件自建默认环境。
        var userData = AppPaths.WebView2Data;
        Directory.CreateDirectory(userData);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userData);

        // 侧边内嵌 DevTools 需要 CDP 端点：让 WebView2 自己分配一个调试端口，
        // 端口号稍后从 DevToolsActivePort 文件里读（写死端口容易和别的调试实例撞车）。
        // --remote-allow-origins 是必须的：Chromium 111+ 会拒绝来源不在白名单里的
        // ws 连接，内嵌的 devtools:// 前端正好就是这种“外部来源”。
        var browserArgs = "--remote-debugging-port=0 --remote-allow-origins=*";

        // 硬件加速开关：只能在进程启动参数里关，所以设置改完要重启才生效
        if (!BrowserStore.Settings.HardwareAcceleration)
            browserArgs += " --disable-gpu";

        // 网页语言偏好：让内核自带 UI（右键菜单等）和 navigator.language 跟着变
        if (!string.IsNullOrWhiteSpace(BrowserStore.Settings.Language))
            browserArgs += " --lang=" + BrowserStore.Settings.Language;

        // 代理：只能通过内核启动参数指定，改完要重启浏览器才生效。
        // system = 不传参数（= 跟随系统代理，这也是 WebView2 的默认行为）
        // direct = --no-proxy-server
        // manual = --proxy-server=http://host:port ，本机地址自动直连
        var proxyMode = (BrowserStore.Settings.ProxyMode ?? "system").ToLowerInvariant();
        var proxyServer = (BrowserStore.Settings.ProxyServer ?? "").Trim();
        _bootProxyArgs = proxyMode switch
        {
            "direct" => "--no-proxy-server",
            "manual" when proxyServer.Length > 0 => "--proxy-server=" + proxyServer + " --proxy-bypass-list=<-loopback>",
            "manual" => "（手动了但地址为空，本次按跟随系统处理）",
            _ => "（跟随系统，未传代理参数）",
        };
        if (proxyMode == "direct")
        {
            browserArgs += " --no-proxy-server";
        }
        else if (proxyMode == "manual" && proxyServer.Length > 0)
        {
            browserArgs += " --proxy-server=" + proxyServer;
            browserArgs += " --proxy-bypass-list=<-loopback>";
        }

        Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", browserArgs);

        // 落一行日志，方便确认“重启后到底有没有生效”
        try
        {
            File.AppendAllText(
                AppPaths.File("webview2.log"),
                DateTime.Now.ToString("HH:mm:ss") + " proxy=" + proxyMode +
                " server=" + (proxyServer.Length > 0 ? proxyServer : "-") +
                " args=" + browserArgs + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响启动
        }


        StartCleanSession();
        ApplyPreferences();

        // 主题到这里才真正结算完（ActualTheme 已确定），补算一次标题栏按钮配色。
        // ApplyPreferences 里那次调用可能赶在布局结算之前，所以这里再兜一次。
        ApplyTitleBarTheme();

        // 材质要赶在窗口句柄就绪之后再挂一次：启动早期设置 SystemBackdrop 时窗口还没完全建好，
        // DWM 可能不认，表现就是"当场切能生效、重启后没有"。
        ApplyBackdrop();

        // 灵动岛位置/开关也要等布局结算完再摆一次
        ApplyIslandSettings();
        IslandShowStartupGreeting();
    }

    /// <summary>
    /// 默认语义：每次启动都是干净开始，只开一个新标签页。
    /// 唯一的例外是上次进程没有正常退出（快照里 CleanExit == false），
    /// 这时才弹窗问用户要不要把上次那批标签找回来。
    /// </summary>
    private void StartCleanSession()
    {
        var snapshot = SessionStore.Load();

        // 命令行给地址就直接开它：MiniBrowser.exe https://example.com
        // 这样启动行为可复现，也方便自动化测试
        var startup = StartupUrl();

        // 设置里要求"启动时恢复上次的标签"：有快照就静默恢复，不再问
        if (startup is null && BrowserStore.Settings.RestoreLastSession
            && snapshot is not null && snapshot.Tabs.Count > 0)
        {
            CreateTab(NewTabPage, select: true);
            ApplySnapshot(snapshot);
            QueueSessionSave();
            return;
        }

        CreateTab(startup ?? NewTabPage, select: true);
        QueueSessionSave();

        // 崩溃恢复也归"启动时恢复上次的标签页"这个开关管：
        // 关掉就是彻底干净启动，不再弹窗追问。
        if (startup is null && BrowserStore.Settings.RestoreLastSession
            && snapshot is not null && snapshot.Tabs.Count > 0 && !snapshot.CleanExit)
            _ = AskRestoreCrashedSessionAsync(snapshot);
    }

    private static string? StartupUrl()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Length < 2) return null;

            var candidate = args[1]?.Trim();
            if (string.IsNullOrWhiteSpace(candidate) || candidate.StartsWith("-")) return null;
            var looksLocal = candidate.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(@"\\", StringComparison.Ordinal)
                || (candidate.Length >= 3 && char.IsLetter(candidate[0]) && candidate[1] == ':'
                    && (candidate[2] == '\\' || candidate[2] == '/'));
            if (!looksLocal && !candidate.Contains('.') && !candidate.Contains("://") && !candidate.Contains("localhost"))
                return null;

            return NormalizeInput(candidate);
        }
        catch
        {
            return null;
        }
    }

    private async Task AskRestoreCrashedSessionAsync(SessionState snapshot)
    {
        ContentDialogResult result;

        try
        {
            var dialog = new ContentDialog
            {
                Title = "上次没有正常退出",
                Content = $"检测到浏览器上次是异常崩溃退出的，是否恢复上一次打开的 {snapshot.Tabs.Count} 个标签页？",
                PrimaryButtonText = "恢复",
                CloseButtonText = "不用了",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
            };

            result = await dialog.ShowAsync();
        }
        catch
        {
            // 弹窗失败就按"不恢复"处理，绝不阻塞浏览
            return;
        }

        if (result != ContentDialogResult.Primary)
            return;

        ApplySnapshot(snapshot);
    }

    /// <summary>把快照里的标签重建出来，替换掉当前这一个空白首页标签。</summary>
    private void ApplySnapshot(SessionState snapshot)
    {
        _restoringSession = true;
        try
        {
            foreach (var tab in _tabs.ToList())
                RemoveTabCore(tab);

            _active = null;

            foreach (var saved in snapshot.Tabs)
                CreateTab(saved.Url, select: false, title: saved.Title);

            if (_tabs.Count == 0)
            {
                CreateTab(NewTabPage, select: true);
                return;
            }

            var index = Math.Clamp(snapshot.ActiveIndex, 0, _tabs.Count - 1);
            Tabs.SelectedItem = _tabs[index].Item;
            _active = _tabs[index];
            SyncActiveUi(forceAddress: true);
        }
        catch
        {
            // 快照坏掉就退回干净启动
            foreach (var tab in _tabs.ToList())
                RemoveTabCore(tab);

            _active = null;
            CreateTab(NewTabPage, select: true);
        }
        finally
        {
            _restoringSession = false;
            QueueSessionSave();
        }
    }

    // ───────────────────────── 会话持久化 ─────────────────────────

    /// <summary>状态变了就排一次延迟写盘，最后一次状态覆盖前面的。</summary>
    private void QueueSessionSave()
    {
        if (_restoringSession) return;

        if (_sessionTimer is null)
        {
            _sessionTimer = DispatcherQueue.CreateTimer();
            _sessionTimer.IsRepeating = false;
            _sessionTimer.Interval = TimeSpan.FromMilliseconds(450);
            _sessionTimer.Tick += (timer, _) =>
            {
                timer.Stop();
                PersistSession();
            };
        }

        _sessionTimer.Stop();
        _sessionTimer.Start();
    }

    /// <summary>立即把当前标签列表写盘。</summary>
    private void PersistSession(bool cleanExit = false)
    {
        try
        {
            var snapshot = _tabs
                .Where(t => !t.IsInPrivate)
                .Select(t => new SessionTab
                {
                    Url = string.IsNullOrWhiteSpace(t.Address) ? NewTabPage : t.Address,
                    Title = t.Title,
                })
                .ToList();

            var activeIndex = _active is null ? 0 : Math.Max(0, _tabs.IndexOf(_active));
            SessionStore.Save(snapshot, activeIndex, cleanExit);
        }
        catch
        {
            // 落盘失败不影响使
        }
    }

    // ───────────────────────── 标签生命周期 ─────────────────────────

    /// <summary>
    /// 环境选项：扩展必须在这里打开，一旦环境建好就改不了了。
    /// </summary>
    private static CoreWebView2EnvironmentOptions CreateEnvironmentOptions() =>
        new() { AreBrowserExtensionsEnabled = true };

    /// <summary>常规标签共用的环境（显式创建，才能带上扩展开关）。</summary>
    private async Task<CoreWebView2Environment> SharedEnvironmentAsync()
    {
        if (_sharedEnv is not null)
            return _sharedEnv;

        _sharedEnv = await CoreWebView2Environment.CreateWithOptionsAsync(
            null, AppPaths.WebView2Data, CreateEnvironmentOptions());
        return _sharedEnv;
    }

    /// <summary>
    /// 无痕标签共用的环境。同一个 user data folder（磁盘缓存/浏览器进程共享），
    /// 但每个 WebView2 用 OTR profile —— 这正是 Edge InPrivate 的做法。
    /// </summary>
    private async Task<CoreWebView2Environment> InPrivateEnvironmentAsync()
    {
        if (_inPrivateEnv is not null)
            return _inPrivateEnv;

        _inPrivateEnv = await CoreWebView2Environment.CreateWithOptionsAsync(
            null, AppPaths.WebView2Data, CreateEnvironmentOptions());
        return _inPrivateEnv;
    }

    /// <summary>新建一个无痕标签（Ctrl+Shift+N 或 ⋯ 菜单）。</summary>
    private void NewInPrivateTab()
    {
        CreateTab(NewTabPage, select: true, inPrivate: true);
    }

    private void OpenInPrivate_Click(object sender, RoutedEventArgs e) => NewInPrivateTab();

    private BrowserTab CreateTab(string? url = null, bool select = true, string? title = null, bool inPrivate = false)
    {
        var tab = new BrowserTab();
        tab.IsInPrivate = inPrivate;

        // 恢复会话时先把上次的标题贴上，避免页面还没加载完标签条显示"新标签页"
        if (!string.IsNullOrWhiteSpace(title))
            tab.SetTitle(title);

        var item = new TabViewItem
        {
            Header = tab.HeaderText,
            IsClosable = true,
        };
        tab.Item = item;
        tab.ResetFavicon();
        if (inPrivate)
            tab.ApplyPrivateLook();
        AttachTabContextMenu(tab);

        _tabs.Add(tab);
        Tabs.TabItems.Add(item);

        // 网页层与标签条分离：WebView2 常驻 WebHost，切换标签只切 Visibility，
        // 既不重建控件，也不触发页面重新加载。
        tab.Host.Visibility = Visibility.Collapsed;
        WebHost.Children.Add(tab.Host);

        if (select)
            Tabs.SelectedItem = item;

        if (!string.IsNullOrWhiteSpace(url))
            tab.Address = url;

        _ = InitTabAsync(tab, url);

        if (select)
            SyncActiveUi();

        QueueSessionSave();
        return tab;
    }

    private async Task InitTabAsync(BrowserTab tab, string? url)
    {
        try
        {
            if (tab.IsInPrivate)
            {
                // 走 Chromium 的 OTR profile：和 Edge 的 InPrivate 同一套机制，
                // cookie/缓存/本地存储只活在内存或临时目录，profile 销毁即清空。
                var env = await InPrivateEnvironmentAsync();
                var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                controllerOptions.ProfileName = "InPrivate";
                controllerOptions.IsInPrivateModeEnabled = true;
                await tab.View.EnsureCoreWebView2Async(env, controllerOptions);
            }
            else
            {
                // 显式传环境，扩展开关才能生效（默认环境的选项改不了）
                await tab.View.EnsureCoreWebView2Async(await SharedEnvironmentAsync());
            }

            var core = tab.View.CoreWebView2;
            tab.Core = core;
            WireUpCoreEvents(tab, core);
            WireContextMenu(tab, core);

            // 网络层音频探测：兜住"页面里没有 media 元素"的播放器（QQ音乐 ryqq_v2/player 这类）
            HookNetworkAudio(tab, core);
            ApplyCorePreferences(core);

            // 扩展只加载一次；无痕标签不加载（和 Edge 行为一致）
            if (!tab.IsInPrivate && !_extensionsLoaded)
            {
                _extensionsLoaded = true;
                _ = LoadEnabledExtensionsAsync(core);
            }

            // 把 Assets 目录挂到虚拟域名下，新标签页就能用普通 https 页面加载，
            // 相对资源、localStorage、Intl 都和线上页面表现一致。
            try
            {
                var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
                core.SetVirtualHostNameToFolderMapping(
                    NewTabHost, assets, CoreWebView2HostResourceAccessKind.Allow);

                // 壁纸目录同样挂一个虚拟域名，新标签页才能把本地图片/视频当普通资源加载
                EnsureWallpaperMapping(core);
            }
            catch
            {
                // 映射失败时退化成 about:blank，不影响其它功能
            }

            try
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(ShortcutBridgeScript);
                // 无痕标签不注入密码脚本：既不抓登录表单，也不自动填充
                if (!tab.IsInPrivate)
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(PasswordBridgeScript);

                // 商店详情页右下角的「用 awaStar 安装」浮层
                await core.AddScriptToExecuteOnDocumentCreatedAsync(StoreInstallScript);

                // 音乐探针：有没有在放音乐 / 歌名 / 频谱 → 灵动岛
                await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaWatch.Script);
            }
            catch
            {
                // 注入失败只影响网页内快捷键，不影响浏
            }

            var target = NormalizeInput(tab.PendingUrl ?? url) ?? NewTabPage;
            tab.PendingUrl = null;
            core.Navigate(target);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("标签页初始化失败", ex.ToString());
        }
    }

    private void WireUpCoreEvents(BrowserTab tab, CoreWebView2 core)
    {
        core.SourceChanged += (_, _) =>
        {
            var src = core.Source ?? string.Empty;

            // 正在显示错误页时，地址栏继续留在"用户真正想去的地址"上
            if (IsErrorPageUrl(src) && tab.ErrorUrl is not null)
            {
                if (ReferenceEquals(_active, tab) && AddressBar.FocusState == FocusState.Unfocused)
                    AddressBar.Text = DisplayAddress(tab.ErrorUrl);
                return;
            }

            // 一旦离开了错误页，错误态就清掉
            if (!IsErrorPageUrl(src))
                tab.ErrorUrl = null;

            tab.Address = string.IsNullOrEmpty(src) ? tab.Address : src;
            if (ReferenceEquals(_active, tab) && AddressBar.FocusState == FocusState.Unfocused)
                AddressBar.Text = DisplayAddress(tab.Address);
        };

        core.DocumentTitleChanged += (_, _) =>
        {
            tab.SetTitle(core.DocumentTitle);
            if (ReferenceEquals(_active, tab))
                UpdateWindowTitle();
        };

        core.FaviconChanged += (_, _) => _ = RefreshFaviconAsync(tab, core);

        // 下载完全交给下载中心接管：不接管（Handled=false）就拿不到进度事件，
        // 工具栏那个进度环也就没法动。
        core.DownloadStarting += OnDownloadStarting;
        core.NotificationReceived += OnNotificationReceived;

        core.HistoryChanged += (_, _) =>
        {
            if (ReferenceEquals(_active, tab))
                UpdateNavState();
        };

        core.NavigationStarting += (_, _) =>
        {
            tab.IsLoading = true;
            if (ReferenceEquals(_active, tab))
                LoadingRing.IsActive = true;
        };

        core.NavigationCompleted += (navSender, args) =>
        {
            tab.IsLoading = false;
            QueueSessionSave();

            // 导航失败 → 换成我们自己的错误页（内部页/用户主动取消的情况已在里面排除）
            if (!args.IsSuccess)
                ShowNetworkError(tab, core, args);

            // 只有成功落地的主框架导航才进历史，失败页/内部页在 AddVisit 里也会被过滤；
            // 无痕标签一律不写历史
            if (args.IsSuccess && !tab.IsInPrivate)
                BrowserStore.AddVisit(core.Source, core.DocumentTitle);

            // 「强制网页字体」：每次落地后再兜一次（新文档注册有可能早于/晚于首次导航，这里最稳）
            if (args.IsSuccess)
                _ = ApplyForceFontToDocumentAsync(core);

            if (args.IsSuccess && (tab.ZoomPercent != 100 || tab.ZoomUsesFallback))
                ApplyTabZoom(tab);

            if (!ReferenceEquals(_active, tab)) return;

            LoadingRing.IsActive = false;
            UpdateNavState();
            UpdateBookmarkButton();
            if (!args.IsSuccess || AddressBar.FocusState == FocusState.Unfocused)
            {
                var shown = tab.ErrorUrl ?? core.Source;
                AddressBar.Text = DisplayAddress(shown);
            }

            // 页面落地后把焦点交给网页本身：
            // 否则 XAML 侧焦点会留在地址栏上，"打开新网页后直接打字"就全打进地址栏了。
            try
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (ReferenceEquals(_active, tab))
                        tab.View.Focus(FocusState.Programmatic);
                });
            }
            catch
            {
                // 老运行时上拿不到 DispatcherQueue 也不影响主流程
            }
        };

        // target="_blank" / window.open → 开新标签，而不是劫持当前页
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (!string.IsNullOrWhiteSpace(args.Uri))
                CreateTab(args.Uri, select: true, inPrivate: tab.IsInPrivate);
        };

        core.ProcessFailed += (s, args) =>
        {
            _ = ShowErrorAsync("网页进程异常退出", args.ProcessFailedKind.ToString());
        };

        // 网页想唤起外部应用（weixin:// qq:// mailto: 之类）：拦下来，交给灵动岛询问
        core.LaunchingExternalUriScheme += (_, args) =>
        {
            try
            {
                Log($"[灵动岛] 外部协议: {args.Uri} userInitiated={args.IsUserInitiated}");
                args.Cancel = true;

                // 取消这次跳转会触发一次 NavigationCompleted(ABORTED)，
                // 打个标记让错误页别把"我们自己的取消"当成网络故障
                var owner = _tabs.FirstOrDefault(t2 => ReferenceEquals(t2.Core, core));
                if (owner is not null)
                {
                    owner.SuppressNavError = true;
                }

                // 权限按"发起请求的站点"记（Edge 也是按站点授权，而不是按协议）
                var pageHost = string.Empty;
                try
                {
                    if (Uri.TryCreate(core.Source, UriKind.Absolute, out var src))
                    {
                        pageHost = src.Host;
                    }
                }
                catch
                {
                }

                IslandShowExternal(args.Uri, args.IsUserInitiated, pageHost);
            }
            catch (Exception ex)
            {
                Log("[灵动岛] 外部协议处理失败: " + ex.Message);
            }
        };

        // 网页里按下的浏览器级快捷键（由注入脚本转发过来）
        core.WebMessageReceived += (_, args) =>
        {
            // 内置页面发的是 JSON 对象命令；注入脚本发的是普通字符串快捷键
            try
            {
                var rawJson = args.WebMessageAsJson;
                if (!string.IsNullOrEmpty(rawJson) && rawJson.TrimStart().StartsWith("{"))
                {
                    HandlePageCommand(tab, core, rawJson);
                    return;
                }
            }
            catch
            {
                // WebMessageAsJson 在某些消息形态下取不到，退回字符串解
            }

            string? message;
            try
            {
                message = args.TryGetWebMessageAsString();
            }
            catch
            {
                return;
            }

            // 有的内置页用 postMessage(JSON.stringify({...})) 发字符串形式的命令，
            // 这里也识别成 JSON 命令；普通字符串（快捷键）仍旧走 DispatchShortcut。
            if (!string.IsNullOrEmpty(message) && message.TrimStart().StartsWith("{"))
            {
                HandlePageCommand(tab, core, message);
                return;
            }

            DispatchShortcut(message);
        };

        // 「强制网页字体」开着时，新文档一加载就带上注入样式
        RegisterForceWebFontOnNewDocument(core);

        // 内置字体要能被"其它源"的网页 @font-face 加载，需要 CORS 头
        EnableFontInterception(core);
    }

    private void DispatchShortcut(string? message)
    {
        switch (message)
        {
            case "new-tab":
                CreateTab(NewTabPage, select: true);
                break;

            case "close-tab":
                if (_active is not null) CloseTab(_active);
                break;

            case "new-inprivate":
                NewInPrivateTab();
                break;

            case "reopen-tab":
                ReopenClosedTab();
                break;

            case "tab-search":
                ShowTabSearch();
                break;

            case "bm-panel":
                ShowBookmarksPanel();
                break;

            case "mute":
                ToggleMute(_active);
                break;

            case "zoom-in":
                AdjustZoom(+10);
                break;

            case "zoom-out":
                AdjustZoom(-10);
                break;

            case "island-hide":
                HideIsland();
                break;

            case "focus-address":
                AddressBar.Focus(FocusState.Programmatic);
                try { SelectAllAddress(); } catch { }
                break;

            case "reload":
                _active?.Core?.Reload();
                break;

            case "back":
                if (_active?.Core?.CanGoBack == true) _active.Core.GoBack();
                break;

            case "forward":
                if (_active?.Core?.CanGoForward == true) _active.Core.GoForward();
                break;

            case "next-tab":
                CycleTab(+1);
                break;

            case "prev-tab":
                CycleTab(-1);
                break;

            case "find":
                ShowFindBar();
                break;

            case "devtools":
                OpenDevTools();
                break;

            case "bookmark":
                ToggleBookmarkForActiveTab();
                break;

            case "history":
                OpenInternalPage(HistoryPage, "历史记录");
                break;

            case "bookmarks":
                OpenInternalPage(BookmarksPage, "收藏夹");
                break;

            case "settings":
                OpenInternalPage(SettingsPage, "设置");
                break;

            case "downloads":
                ShowDownloadPanel();
                break;
        }
    }

    private async Task RefreshFaviconAsync(BrowserTab tab, CoreWebView2 core)
    {
        try
        {
            var source = core.Source;
            if (string.Equals(tab.FaviconUrl, source, StringComparison.Ordinal))
                return;

            // 无痕标签保持锁形图标，不被网站 favicon 覆盖
            if (tab.IsInPrivate)
                return;

            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || stream.Size == 0)
            {
                tab.ResetFavicon();
                return;
            }

            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            tab.FaviconUrl = source;
            tab.SetFavicon(image);
        }
        catch
        {
            // favicon 拿不到不影响浏览
        }
    }

    private void CloseTab(BrowserTab tab, bool saveSession = true)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;

        // 关掉正在放音乐的那个标签：音乐岛立即收起
        if (ReferenceEquals(_musicTab, tab))
        {
            StopMusicIsland();
            _musicTab = null;
            _musicKey = "";
        }

        ForgetNetworkAudio(tab);

        RemoveTabCore(tab);

        if (_tabs.Count == 0)
        {
            // 最后一个标签关掉 → 关窗口（与主流浏览器一致）
            _active = null;

            // 先落一份"空会话"，Closed 里会再覆盖成 CleanExit = true
            if (saveSession)
                PersistSession();

            Close();
            return;
        }

        if (ReferenceEquals(_active, tab))
        {
            var nextIndex = Math.Min(index, _tabs.Count - 1);
            Tabs.SelectedItem = _tabs[nextIndex].Item;
            _active = _tabs[nextIndex];
        }

        SyncActiveUi();

        if (saveSession)
            QueueSessionSave();
    }

    /// <summary>
    /// 只做拆离，不碰选中项、不碰会话、不关窗口。
    /// 恢复会话/回滚场景需要它，否则删掉最后一张标签会把窗口直接关掉。
    /// </summary>
    private void RemoveTabCore(BrowserTab tab)
    {
        _tabs.Remove(tab);

        try { Tabs.TabItems.Remove(tab.Item); } catch { }

        try
        {
            tab.View.Close();
        }
        catch
        {
            // 已经释放就忽
        }

        try
        {
            tab.Host.Children.Remove(tab.View);
        }
        catch
        {
            // 蹇界暐
        }

        try
        {
            WebHost.Children.Remove(tab.Host);
        }
        catch
        {
            // 蹇界暐
        }
    }

    // ───────────────────────── TabView 事件 ─────────────────────────

    /// <summary>标签右键菜单：直接挂在 TabViewItem 上，右键即弹。</summary>
    private void AttachTabContextMenu(BrowserTab tab)
    {
        var reload = new MenuFlyoutItem { Text = "重新加载" };
        reload.Click += (_, _) => ReloadTab(tab);

        var duplicate = new MenuFlyoutItem { Text = "复制标签页" };
        duplicate.Click += (_, _) => DuplicateTab(tab);

        var copyUrl = new MenuFlyoutItem { Text = "复制页面地址" };
        copyUrl.Click += (_, _) => CopyTabUrl(tab);

        var close = new MenuFlyoutItem { Text = "关闭标签页" };
        close.Click += (_, _) => CloseTab(tab);

        var closeOthers = new MenuFlyoutItem { Text = "关闭其他标签页" };
        closeOthers.Click += (_, _) => CloseOtherTabs(tab);

        var closeRight = new MenuFlyoutItem { Text = "关闭右侧标签页" };
        closeRight.Click += (_, _) => CloseTabsToRight(tab);

        var mute = new MenuFlyoutItem { Text = "静音此标签" };
        mute.Click += (_, _) => ToggleMute(tab);

        var muteAll = new MenuFlyoutItem { Text = "全部静音" };
        muteAll.Click += (_, _) => MuteAllTabs();

        var flyout = new MenuFlyout();
        flyout.Items.Add(reload);
        flyout.Items.Add(duplicate);
        flyout.Items.Add(copyUrl);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(mute);
        flyout.Items.Add(muteAll);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(close);
        flyout.Items.Add(closeOthers);
        flyout.Items.Add(closeRight);

        // 弹出时按当前标签数量/位置动态禁用不合理
        flyout.Opening += (_, _) =>
        {
            closeOthers.IsEnabled = _tabs.Count > 1;
            closeRight.IsEnabled = _tabs.IndexOf(tab) < _tabs.Count - 1;
            copyUrl.IsEnabled = !string.IsNullOrWhiteSpace(tab.Address);
            mute.Text = tab.Muted ? "取消静音此标签" : "静音此标签";
            muteAll.Text = _tabs.Any(t => !t.Muted) ? "全部静音" : "全部取消静音";
        };

        tab.Item.ContextFlyout = flyout;
    }

    // ───────────────────────── 标签静音 ─────────────────────────

    /// <summary>切换单个标签的静音（Ctrl+M 或标签右键菜单）。</summary>
    private void ToggleMute(BrowserTab? tab)
    {
        if (tab?.Core is null)
            return;

        var next = !tab.Core.IsMuted;
        try
        {
            tab.Core.IsMuted = next;
            tab.Muted = next;
            tab.ApplyMuteLook();
            IslandSyncMuted(userAction: true);
        }
        catch
        {
            // 早期内核不支持 IsMuted 时静默失败，不影响浏览
        }
    }

    /// <summary>全部静音 / 全部取消静音：有任何一个没静音就全静音。</summary>
    private void MuteAllTabs()
    {
        var anyUnmuted = _tabs.Any(t => !t.Muted);
        foreach (var t in _tabs.ToList())
        {
            if (t.Core is null)
                continue;

            try
            {
                t.Core.IsMuted = anyUnmuted;
                t.Muted = anyUnmuted;
                t.ApplyMuteLook();
            }
            catch
            {
                // 忽略不支持的内核
            }
        }
    }

    private void ReloadTab(BrowserTab tab)
    {
        if (tab.Core is not null)
        {
            tab.Core.Reload();
            return;
        }

        // 还没初始化完，退回重新下一
        if (!string.IsNullOrWhiteSpace(tab.Address))
            tab.PendingUrl = tab.Address;
    }

    private void DuplicateTab(BrowserTab tab)
    {
        CreateTab(string.IsNullOrWhiteSpace(tab.Address) ? HomePage : tab.Address,
            select: true,
            title: tab.Title);
    }

    private void CopyTabUrl(BrowserTab tab)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(tab.Address);
            Clipboard.SetContent(package);
        }
        catch
        {
            // 剪贴板被别的程序占用就忽
        }
    }

    private void CloseOtherTabs(BrowserTab keep)
    {
        foreach (var tab in _tabs.ToList())
        {
            if (!ReferenceEquals(tab, keep))
                CloseTab(tab, saveSession: false);
        }

        if (!ReferenceEquals(_active, keep))
        {
            Tabs.SelectedItem = keep.Item;
            _active = keep;
            SyncActiveUi(forceAddress: true);
        }

        QueueSessionSave();
    }

    private void CloseTabsToRight(BrowserTab anchor)
    {
        var index = _tabs.IndexOf(anchor);
        if (index < 0) return;

        foreach (var tab in _tabs.Skip(index + 1).ToList())
            CloseTab(tab, saveSession: false);

        if (!ReferenceEquals(_active, anchor) && !_tabs.Contains(_active!))
        {
            Tabs.SelectedItem = anchor.Item;
            _active = anchor;
            SyncActiveUi(forceAddress: true);
        }

        QueueSessionSave();
    }

    private void Tabs_AddTabButtonClick(TabView sender, object args)
    {
        CreateTab(NewTabPage, select: true);
    }

    private void Tabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        var tab = _tabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Tab));
        if (tab is not null)
            CloseTab(tab);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _active = Tabs.SelectedItem is TabViewItem item
            ? _tabs.FirstOrDefault(t => ReferenceEquals(t.Item, item))
            : null;

        // 切标签时地址栏必须无条件跟着换，否则会残留上一个标签的地址
        SyncActiveUi(forceAddress: true);
        QueueSessionSave();

        // 扩展 popup 是"当前页面"的浮层，切标签就收起（和 Edge 一致）
        if (ExtPopupLayer.Visibility == Visibility.Visible)
        {
            HideExtensionPopup();
        }

        // 内嵌 DevTools 开着的话，跟着切到新标签的调试目标
        if (DevToolsPanel.Visibility == Visibility.Visible && _active?.Core is not null)
        {
            _ = ShowDevToolsAsync();
        }

        // 灵动岛只反映"当前标签"的状态
        IslandSyncMuted();
    }

    private void SyncActiveUi(bool forceAddress = false)
    {
        var tab = _active;

        foreach (var t in _tabs)
            t.Host.Visibility = ReferenceEquals(t, tab) ? Visibility.Visible : Visibility.Collapsed;

        if (tab is null)
        {
            AddressBar.Text = string.Empty;
            BackBtn.IsEnabled = false;
            ForwardBtn.IsEnabled = false;
            LoadingRing.IsActive = false;
            UpdateWindowTitle();
            return;
        }

        if (forceAddress || AddressBar.FocusState == FocusState.Unfocused)
            AddressBar.Text = DisplayAddress(tab.Address);

        var core = tab.Core;
        BackBtn.IsEnabled = core?.CanGoBack == true;
        ForwardBtn.IsEnabled = core?.CanGoForward == true;
        LoadingRing.IsActive = tab.IsLoading;
        UpdateWindowTitle();

        // 音乐岛只在"正在放音乐的那个标签"上显示
        RefreshIslandForActiveTab();
    }

    private void UpdateWindowTitle()
    {
        var title = _active?.Title;
        Title = string.IsNullOrWhiteSpace(title) || title == NewTabTitle
            ? AppDisplayName
            : $"{title} — {AppDisplayName}";
    }

    private void UpdateNavState()
    {
        var core = _active?.Core;
        BackBtn.IsEnabled = core?.CanGoBack == true;
        ForwardBtn.IsEnabled = core?.CanGoForward == true;
    }

    /// <summary>
    /// 地址栏显示用：本地新标签页不显示地址（和 Edge 一样留空），其它照原样显示。
    /// </summary>
    private static string DisplayAddress(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;
        return url.StartsWith("https://" + NewTabHost + "/", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : url;
    }

    // ───────────────────────── 导航 ─────────────────────────

    private void Navigate(string? rawInput)
    {
        var url = NormalizeInput(rawInput);
        if (url is null) return;

        var tab = _active;
        if (tab is null)
        {
            CreateTab(url, select: true);
            return;
        }

        if (tab.Core is null)
        {
            tab.PendingUrl = url;
            tab.Address = url;
            return;
        }

        tab.Core.Navigate(url);
    }

    private static string? NormalizeInput(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return null;

        // file: URI 和本地路径（地址栏直接粘贴 C:\a.html / C:/a.pdf / \\server\share\a.pdf）
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(text, UriKind.Absolute, out var fileUri))
        {
            return fileUri.AbsoluteUri;
        }

        var localPath = text.Trim('"');
        var isLocalPath = localPath.StartsWith(@"\\", StringComparison.Ordinal)
            || (localPath.Length >= 3 && char.IsLetter(localPath[0]) && localPath[1] == ':'
                && (localPath[2] == '\\' || localPath[2] == '/'));
        if (isLocalPath)
        {
            try
            {
                var full = Path.GetFullPath(localPath);
                if (File.Exists(full) || Directory.Exists(full))
                    return new Uri(full).AbsoluteUri;
            }
            catch
            {
                // 非法路径继续按普通输入处理
            }
        }

        // 已经是完整 URL
        if (text.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(text, UriKind.Absolute, out var absolute))
        {
            return absolute.ToString();
        }

        // 裸 scheme：about:blank / edge://...
        if (text.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("edge:", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        // host:port（如 localhost:3000、192.168.1.10:8080）
        if (!text.Contains(' ') && text.Contains(':') &&
            Uri.TryCreate("http://" + text, UriKind.Absolute, out var hostPort) &&
            hostPort.Port > 0)
        {
            return hostPort.ToString();
        }

        // 像域名（含点、无空格）→ 补 https
        if (!text.Contains(' ') && text.Contains('.') &&
            Uri.TryCreate("https://" + text, UriKind.Absolute, out var withScheme) &&
            withScheme.Host.Contains('.'))
        {
            return withScheme.ToString();
        }

        // 其余当搜索词（模板跟随设置里的默认搜索引擎）
        return string.Format(_searchTemplate, Uri.EscapeDataString(text));
    }

    // ───────────────────────── 按钮 ─────────────────────────

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_active?.Core?.CanGoBack == true) _active.Core.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_active?.Core?.CanGoForward == true) _active.Core.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        // 停在错误页时，"重新加载"应该回到用户原本想去的地址
        if (_active?.ErrorUrl is not null)
        {
            RetryFromErrorPage(_active);
            return;
        }

        _active?.Core?.Reload();
    }

    private void Home_Click(object sender, RoutedEventArgs e) => Navigate(NewTabPage);

    private void AddressBar_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            // 回车交给 AutoSuggestBox 的 QuerySubmitted：用户选中候选时要跳候选
            // Tab 会被文本框当成焦点导航吃掉，Ctrl(+Shift)+Tab 必须自己截
            case VirtualKey.Tab:
                if (IsKeyDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    CycleTab(IsKeyDown(VirtualKey.Shift) ? -1 : +1);
                }
                break;

            case VirtualKey.T:
                if (IsKeyDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    CreateTab(NewTabPage, select: true);
                }
                break;

            case VirtualKey.W:
                if (IsKeyDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    if (_active is not null) CloseTab(_active);
                }
                break;

            case VirtualKey.Escape:
                e.Handled = true;
                if (_bmPanel is { Visibility: Visibility.Visible })
                {
                    HideBookmarksPanel();
                    break;
                }
        AddressBar.Text = DisplayAddress(_active?.Address);
                break;
        }
    }

    private static bool IsKeyDown(VirtualKey key)
    {
        try
        {
            var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        }
        catch
        {
            return false;
        }
    }

    // ───────────────────────── 快捷键 ─────────────────────────

    /// <summary>
    /// 全局快捷键（焦点在浏览器自己的界面里时生效；焦点在网页里时由注入脚本转发）。
    /// 这里用 KeyDown 自己判断修饰键，而不用 XAML 的 KeyboardAccelerator：
    /// 后者在触发时会自动弹一个「Ctrl+L」这样的提示气泡，这些键太常用，气泡反而干扰阅读。
    /// </summary>
    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {

        var ctrl = IsModifierDown(VirtualKey.Control);
        var shift = IsModifierDown(VirtualKey.Shift);
        var alt = IsModifierDown(VirtualKey.Menu);

        // Esc：先关扩展 popup，再交给后面的查找条逻辑
        if (e.Key == VirtualKey.Escape && !ctrl && !alt && !shift
            && _taskManagerLayer?.Visibility == Visibility.Visible)
        {
            HideTaskManager();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape && !ctrl && !alt && !shift
            && ExtPopupLayer.Visibility == Visibility.Visible)
        {
            HideExtensionPopup();
            e.Handled = true;
            return;
        }

        if (ctrl && !alt)
        {
            switch (e.Key)
            {
                case (VirtualKey)0xBB: // 主键盘 = / +
                case VirtualKey.Add:   // 小键盘 +
                    AdjustZoom(+10);
                    e.Handled = true;
                    return;
                case (VirtualKey)0xBD: // 主键盘 - / _
                case VirtualKey.Subtract: // 小键盘 -
                    AdjustZoom(-10);
                    e.Handled = true;
                    return;
                case VirtualKey.L:
                    FocusAddressBar();
                    e.Handled = true;
                    return;
                case VirtualKey.T when !shift:
                    CreateTab(NewTabPage, select: true);
                    e.Handled = true;
                    return;
                case VirtualKey.N when shift:
                    NewInPrivateTab();
                    e.Handled = true;
                    return;
                case VirtualKey.A when shift:
                    ShowTabSearch();
                    e.Handled = true;
                    return;
                case VirtualKey.B when shift:
                    ShowBookmarksPanel();
                    e.Handled = true;
                    return;
                case VirtualKey.T when shift:
                    ReopenClosedTab();
                    e.Handled = true;
                    return;
                case VirtualKey.W when !shift:
                    if (_active is not null) CloseTab(_active);
                    e.Handled = true;
                    return;
                case VirtualKey.Tab:
                    CycleTab(shift ? -1 : +1);
                    e.Handled = true;
                    return;
                case VirtualKey.R when !shift:
                    _active?.Core?.Reload();
                    e.Handled = true;
                    return;
                case VirtualKey.J when !shift:
                    ShowDownloadPanel();
                    e.Handled = true;
                    return;
                case VirtualKey.F when !shift:
                    ShowFindBar();
                    e.Handled = true;
                    return;
                case VirtualKey.M when !shift:
                    ToggleMute(_active);
                    e.Handled = true;
                    return;
                case VirtualKey.D when !shift:
                    ToggleBookmarkForActiveTab();
                    e.Handled = true;
                    return;
                case VirtualKey.H when !shift:
                    OpenInternalPage(HistoryPage, "历史记录");
                    e.Handled = true;
                    return;
                case VirtualKey.O when shift:
                    OpenInternalPage(BookmarksPage, "收藏夹");
                    e.Handled = true;
                    return;
                case VirtualKey.I when shift:
                    OpenDevTools();
                    e.Handled = true;
                    return;
                case VirtualKey.H when shift:
                    OpenInternalPage(HistoryPage, "历史记录");
                    e.Handled = true;
                    return;
                case (VirtualKey)0xBC: // 逗号：Ctrl+,
                    if (!shift) OpenInternalPage(SettingsPage, "设置");
                    e.Handled = true;
                    return;
            }

            return;
        }

        if (alt && !ctrl)
        {
            if (e.Key == VirtualKey.Left)
            {
                if (_active?.Core?.CanGoBack == true) _active.Core.GoBack();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Right)
            {
                if (_active?.Core?.CanGoForward == true) _active.Core.GoForward();
                e.Handled = true;
            }
            return;
        }

        if (ctrl || alt) return;

        switch (e.Key)
        {
            case VirtualKey.F5:
                if (_active?.ErrorUrl is not null)
                    RetryFromErrorPage(_active);
                else
                    _active?.Core?.Reload();
                e.Handled = true;
                break;
            case VirtualKey.F12:
                OpenDevTools();
                e.Handled = true;
                break;
        }
    }

    private void FocusAddressBar()
    {
        AddressBar.Focus(FocusState.Programmatic);
        // 立刻全选一次（此时模板已生成，能选上），再补一次“下一帧”重试：
        // 有时首帧的焦点设置会把选区抹掉，双保险。
        try { SelectAllAddress(); } catch { }
        DispatcherQueue.TryEnqueue(() =>
        {
            try { SelectAllAddress(); } catch { }
        });
    }

    /// <summary>读当前线程的修饰键状态（不依赖 CoreWindow，WinUI 3 里只能这么拿）。</summary>
    private static bool IsModifierDown(VirtualKey key)
    {
        try
        {
            var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }
        catch
        {
            return false;
        }
    }

    private void CycleTab(int delta)
    {
        if (_tabs.Count < 2 || _active is null) return;

        var index = _tabs.IndexOf(_active);
        if (index < 0) return;

        var next = ((index + delta) % _tabs.Count + _tabs.Count) % _tabs.Count;
        Tabs.SelectedItem = _tabs[next].Item;
    }

    // ───────────────────────── 错误提示 ─────────────────────────

    private async Task ShowErrorAsync(string title, string detail)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new ScrollViewer
                {
                    Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap },
                    MaxHeight = 360
                },
                CloseButtonText = "不用了",
                XamlRoot = RootGrid.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // 瀵硅瘽妗嗘湰韬け璐ユ椂涓嶉€掑綊
        }
    }
}
