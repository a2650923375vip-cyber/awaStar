using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MiniBrowser;

/// <summary>
/// 字体清单与套用。
///
/// 分三个作用域，互不干扰：
///   1) XAML 界面（标题栏/标签/菜单/对话框）—— 靠覆盖两个主题资源，改完要重启；
///   2) 内置页（新标签页/设置/历史/收藏）—— 页面里用 CSS 变量 --ui-font，实时生效；
///   3) 第三方网页 —— 只有开了「强制网页字体」才注入，默认不动。
///
/// 图标字体（SymbolThemeFontFamily / Segoe Fluent Icons）永远不覆盖，
/// 否则所有 FontIcon 的 Glyph 都会变成方框。
/// </summary>
public static class Fonts
{
    public sealed record Entry(
        string Id,          // 存进 settings 的值
        string Label,       // 下拉里显示的文字
        string? XamlFamily, // null = 跟随系统（不覆盖主题资源）
        string CssStack,    // 内置页 / 强制网页字体用的 font-family 栈
        bool BuiltIn = false);

    /// <summary>内置字体在 HTML 里的 @font-face 家族名，避免和系统已装同名冲突。</summary>
    public static string HtmlFamily(string id) => id switch
    {
            "builtin:notosans" => "awaStarNotoSans",
            "builtin:harmony" => "awaStarHarmony",
            "builtin:notoserif" => "awaStarNotoSerif",
        "builtin:lxgw" => "awaStarLXGW",
        "builtin:zcool" => "awaStarZCOOL",
        "builtin:jetbrains" => "awaStarJetBrains",
        _ => "awaStarNotoSans",
    };

    public static readonly Entry[] All =
    [
        new("system", "跟随系统", null,
            "\"Segoe UI Variable Display\", \"Segoe UI\", \"Microsoft YaHei UI\", system-ui, sans-serif"),

        // ── 系统已装字体：不随包分发，缺字体时回退 ──
        new("sys:segoe", "Segoe UI（系统）", "Segoe UI",
            "\"Segoe UI\", \"Microsoft YaHei UI\", system-ui, sans-serif"),
        new("sys:yahei", "微软雅黑 UI（系统）", "Microsoft YaHei UI",
            "\"Microsoft YaHei UI\", \"Microsoft YaHei\", \"Segoe UI\", sans-serif"),
        new("sys:dengxian", "等线（系统）", "DengXian",
            "\"DengXian\", \"Microsoft YaHei UI\", sans-serif"),
        new("sys:simsun", "宋体（系统）", "SimSun",
            "\"SimSun\", \"Noto Serif SC\", serif"),
        new("sys:kaiti", "楷体（系统）", "KaiTi",
            "\"KaiTi\", \"LXGW WenKai\", serif"),
        new("sys:cascadia", "Cascadia Code（等宽）", "Cascadia Code",
            "\"Cascadia Code\", \"Consolas\", monospace"),

        // ── 内置开源字体（OFL，随包分发，子集化过）──
        new("builtin:notosans", "思源黑体 Noto Sans SC", "ms-appx:///Assets/Fonts/NotoSansSC.otf#Noto Sans SC",
            $"\"{HtmlFamily("builtin:notosans")}\", \"Microsoft YaHei UI\", sans-serif", true),
        // HarmonyOS Sans 的授权不允许修改/子集化，所以这里用的是未经改动的原始 TTF（7.88MB）
        new("builtin:harmony", "鸿蒙 HarmonyOS Sans SC", "ms-appx:///Assets/Fonts/HarmonyOSSansSC.ttf#HarmonyOS Sans SC",
            $"\"{HtmlFamily("builtin:harmony")}\", \"Microsoft YaHei UI\", sans-serif", true),
        new("builtin:lxgw", "霞鹜文楷 LXGW WenKai", "ms-appx:///Assets/Fonts/LXGWWenKai.ttf#LXGW WenKai",
            $"\"{HtmlFamily("builtin:lxgw")}\", \"KaiTi\", \"Microsoft YaHei UI\", serif", true),
        new("builtin:notoserif", "思源宋体 Noto Serif SC", "ms-appx:///Assets/Fonts/NotoSerifSC.otf#Noto Serif SC",
            $"\"{HtmlFamily("builtin:notoserif")}\", \"SimSun\", \"Microsoft YaHei UI\", serif", true),
        new("builtin:zcool", "站酷快乐体（趣味）", "ms-appx:///Assets/Fonts/ZCOOLKuaiLe.ttf#ZCOOL KuaiLe",
            $"\"{HtmlFamily("builtin:zcool")}\", \"Microsoft YaHei UI\", sans-serif", true),
        new("builtin:jetbrains", "JetBrains Mono（等宽）", "ms-appx:///Assets/Fonts/JetBrainsMono.ttf#JetBrains Mono",
            $"\"{HtmlFamily("builtin:jetbrains")}\", \"Consolas\", monospace", true),
    ];

    /// <summary>等宽字体清单（用于密码明文、键值、日志这类地方）。</summary>
    public static readonly Entry[] MonoAll =
    [
        new("mono:system", "跟随系统（Consolas）", null, "Consolas, \"Cascadia Mono\", monospace"),
        new("mono:cascadia", "Cascadia Mono（系统）", "Cascadia Code", "\"Cascadia Mono\", Consolas, monospace"),
        new("builtin:jetbrains", "JetBrains Mono", "ms-appx:///Assets/Fonts/JetBrainsMono.ttf#JetBrains Mono",
            $"\"{HtmlFamily("builtin:jetbrains")}\", Consolas, monospace", true),
    ];

    public static Entry Find(string? id, Entry[]? pool = null) =>
        (pool ?? All).FirstOrDefault(e => e.Id == id) ?? (pool ?? All)[0];

    public static bool IsBuiltIn(string? id) => Find(id).BuiltIn;

    /// <summary>把界面字体写进 XAML 主题资源。必须在任何窗体和控件创建之前调用（即启动早期）。</summary>
    public static void ApplyToXaml(string? uiFontId, string? monoFontId)
    {
        var ui = Find(uiFontId);
        var mono = Find(monoFontId, MonoAll);

        var app = Application.Current;
        if (app is null) return;

        try
        {
            // 只覆盖"文本"字体；SymbolThemeFontFamily 决不动，否则 FontIcon 全变方框
            app.Resources["ContentControlThemeFontFamily"] = new FontFamily(ui.XamlFamily ?? "Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
            app.Resources["TextControlThemeFontFamily"] = new FontFamily(ui.XamlFamily ?? "Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
            if (mono.XamlFamily is { Length: > 0 })
                app.Resources["MonoFontFamily"] = new FontFamily(mono.XamlFamily);
        }
        catch
        {
            // 主题资源改不动也不该让整个程序起不来
        }
    }

    /// <summary>内置页用的 @font-face 声明（只写给用到的内置字体，页面自己去挑）。</summary>
    public const string HtmlFontFaces = """
@font-face{font-family:awaStarNotoSans;src:url("/Fonts/NotoSansSC.woff2") format("woff2");font-weight:400;font-display:swap}
@font-face{font-family:awaStarLXGW;src:url("/Fonts/LXGWWenKai.woff2") format("woff2");font-weight:400;font-display:swap}
@font-face{font-family:awaStarNotoSerif;src:url("/Fonts/NotoSerifSC.woff2") format("woff2");font-weight:400;font-display:swap}
@font-face{font-family:awaStarZCOOL;src:url("/Fonts/ZCOOLKuaiLe.woff2") format("woff2");font-weight:400;font-display:swap}
@font-face{font-family:awaStarJetBrains;src:url("/Fonts/JetBrainsMono.woff2") format("woff2");font-weight:400;font-display:swap}
@font-face{font-family:awaStarHarmony;src:url("/Fonts/HarmonyOSSansSC.ttf") format("truetype");font-weight:400;font-display:swap}
""";

    /// <summary>强制网页字体要注入的 CSS。排除代码块、图标字体、SVG 与 emoji。</summary>
    public static string ForceWebFontCss(string? uiFontId)
    {
        var entry = Find(uiFontId);
        var stack = entry.CssStack;
        // 注意：选择器必须写在一行里。换行会被 CSS 解析成"后代选择器"，整条规则就永远匹配不到元素。
        var selector = "html body *:not(code):not(pre):not(kbd):not(samp):not(var):not(tt)"
                     + ":not(textarea):not(input):not(select):not(svg):not(svg *)"
                     + ":not([class*=\"icon\"]):not([class*=\"fa-\"]):not([class*=\"emoji\"])";

        // 字体栈里带双引号，直接塞进 JS 单引号字符串会把它截断（之前就是这样静默失败）。
        // 这里先把整段 CSS 做成 JSON 字符串字面量，再交给页面，省掉手工转义。
        // 网页里没有我们内置页那套 @font-face，所以这里要自己带上，
        // 字体文件走 minibrowser.local/Fonts/*（那边加了 CORS 头，跨源也能加载）。
        var cssText = FontFaceRule(entry.Id)
                    + selector + " { font-family: " + stack + " !important; }";
        var cssLiteral = System.Text.Json.JsonSerializer.Serialize(cssText);

        return $$"""
(function(){
  if (window.__awaStarFont) return;
  window.__awaStarFont = true;
  var css = {{cssLiteral}};
  function inject(){
    try{
      var s = document.getElementById('__awaStarFontStyle');
      if(!s){ s = document.createElement('style'); s.id='__awaStarFontStyle';
              (document.head||document.documentElement).appendChild(s); }
      s.textContent = css;
    }catch(e){}
  }
  inject();
  document.addEventListener('DOMContentLoaded', inject, { once:true });
})();
""";
    }

    /// <summary>
    /// 关掉「强制网页字体」时要注册的脚本。
    /// AddScriptToExecuteOnDocumentCreatedAsync 只能加不能删，所以按"后注册的覆盖先注册的"
    /// 解决：关的时候注册一个移除器，它在新文档里跑在注入器之后，把效果收回去。
    /// </summary>
    public const string ForceWebFontOffCss = """
(function(){
  window.__awaStarFont = false;
  try{
    var s = document.getElementById('__awaStarFontStyle');
    if (s) s.remove();
  }catch(e){}
})();
""";

    /// <summary>给内置字体生成一条 @font-face（供注入到网页里用）；系统字体返回空串。</summary>
    public static string FontFaceRule(string? id)
    {
        var e = Find(id);
        var (file, format) = e.Id switch
        {
            "builtin:notosans" => ("NotoSansSC.woff2", "woff2"),
            "builtin:notoserif" => ("NotoSerifSC.woff2", "woff2"),
            "builtin:lxgw" => ("LXGWWenKai.woff2", "woff2"),
            "builtin:zcool" => ("ZCOOLKuaiLe.woff2", "woff2"),
            "builtin:jetbrains" => ("JetBrainsMono.woff2", "woff2"),
            // 授权不允许转换/子集，网页也直接吃原始 ttf
            "builtin:harmony" => ("HarmonyOSSansSC.ttf", "truetype"),
            _ => (null, null),
        };
        if (file is null) return "";

        var family = e.CssStack.Split(',')[0].Trim().Trim('"');
        return $"@font-face{{font-family:\"{family}\";font-display:swap;" +
               $"src:url(\"https://minibrowser.local/Fonts/{file}\") format(\"{format}\");}}";
    }
}
