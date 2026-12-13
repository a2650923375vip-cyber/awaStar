# awaStar

一个用 **WinUI 3 + WebView2（Chromium）** 写的 Windows 桌面浏览器，简体中文界面。
标签管理、下载中心、扩展挂载、内置页、字体与壁纸均由本项目自行实现，未套用第三方浏览器外壳。

<p align="center">
  <img src="docs/screenshots/newtab.png" width="780" alt="新标签页">
</p>

当前版本：**0.0.2.1-Alpha** ｜ 平台：Windows 10 1809+ / Windows 11 x64 ｜ 外壳：WinUI 3 (Windows App SDK) ｜ 内核：WebView2 Runtime 159+

---

## 功能

### 浏览
- 多标签（TabView 只画标签头，页面独立一层，切标签不重载）
- 地址栏补全：本地历史 + 搜索引擎建议
- 书签、历史、页内查找（Ctrl+F）
- 侧栏形态的 Edge DevTools（F12 停靠，Shift+F12 独立窗口）
- 右键菜单：重载 / 复制标签页 / 复制页面地址 / 静音 / 关闭其他 / 关闭右侧
- 私密标签（`CoreWebView2ControllerOptions.IsInPrivate`，历史与 session 均不落盘）
- 标签静音（Ctrl+M）

### 下载中心
- 工具栏按钮 + 弹出面板，环形进度、速度、剩余时间
- 暂停 / 继续 / 取消、完成后打勾、CSV 导出、清空记录
- 危险文件（`.exe` 等）先确认再落盘
- 下载触发的导航中断不会误报成"网页打不开"

<p align="center">
  <img src="docs/screenshots/downloads.png" width="760" alt="下载面板">
</p>

### 扩展
- 从 Chrome / Edge 本地已装扩展**直接挂载**（只读原目录，不复制，可随时撤销）
- 内置 Edge 加载项商店入口，商店详情页会出现「用 awaStar 安装」按钮
- 扩展 popup 在页面右上角浮层打开（不改标签页）
- 启用 / 禁用 / 卸载 / 检查更新

<p align="center">
  <img src="docs/screenshots/extensions.png" width="760" alt="扩展面板">
</p>

### 内置页
`https://minibrowser.local/{newtab,settings,history,bookmarks,error}.html`
- **新标签页**：时钟 + 搜索框 + 三种布局（简洁 / 组件）、自定义壁纸（静态图 / 动态视频）、小恐龙
- **设置**：搜索、密码与自动填充、隐私、外观、启动与下载、语言、系统与性能、扩展、重置、关于
- **历史 / 书签**：搜索、分组、删除、清空
- **错误页**：按错误类型给中文说明，附「运行网络疑难解答」「复制详情」

<p align="center">
  <img src="docs/screenshots/about.png" width="760" alt="关于页">
</p>

### 外观与本地化
- 跟随系统 / 强制浅色 / 强制深色；Mica、Acrylic 背景材质（Win10 自动退回纯色）
- 自绘标题栏（标签条在最上，工具栏在下，对齐 Edge）
- 内置字体：HarmonyOS Sans、思源黑体 / 宋体、霞鹜文楷、站酷快乐体、JetBrains Mono
- 程序界面语言与网页语言（`Accept-Language` / `navigator.language`）分开设置
- 新标签页卡片入场动效（错峰淡入 + 上移 + 缩放，手写补间不依赖 Storyboard）

### 实验功能（默认全部关闭）
设置 → 侧栏红字「测试功能」，总开关默认关，打开前弹确认框。
- **音乐灵动岛**：页面顶部胶囊，显示正在播放的歌名 / 频谱 / 进度，悬停展开控制条

<p align="center">
  <img src="docs/screenshots/island.png" width="640" alt="音乐灵动岛">
</p>

---

## 构建

```powershell
# 需要 .NET 8 SDK、Windows App SDK（走 NuGet）、WebView2 Runtime
dotnet build .\MiniBrowser\MiniBrowser.csproj -c Debug
.\MiniBrowser\bin\Debug\net8.0-windows10.0.19041.0\win-x64\awaStar.exe
```

发布（自包含，用户机器不需要装 .NET / Windows App SDK）：

```powershell
dotnet publish .\MiniBrowser\MiniBrowser.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=false -o .\dist\app
```

打安装包（Inno Setup 6）：

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" .\installer\awaStar.iss
# 产物：dist\awaStar-Setup-<version>.exe
```

> 注意：`MiniBrowser.csproj` 里 `EnableMsixTooling=false`。打开它会让 `dotnet publish` **不再生成 `awaStar.pri`**，Release 启动即崩（`XamlCheckProcessRequirements`）。开发期用 Debug 不受影响。

---

## 目录

```
MiniBrowser/
  MainWindow.xaml(.cs)         外壳：标签条、工具栏、WebView2 宿主
  MainWindow.Downloads.cs      下载中心
  MainWindow.Library.cs        历史 / 书签 / 设置 / 补全 / 查找
  MainWindow.Island*.cs        灵动岛（含音乐探测、频谱）
  MainWindow.MediaNet.cs       媒体探测的网络层兜底
  MainWindow.Errors.cs         错误页
  MainWindow.Extensions*.cs    扩展（清单管理、安装、挂载）
  BrowserStore.cs              data.json 持久化
  BrowserTab.cs / Downloads.cs 标签与下载项模型
  Assets/                      内置页 HTML、图标、字体、壁纸、小游戏
installer/                     安装脚本 + 稀疏包清单 + 向导图
docs/screenshots/              README 用截图
```

运行时数据（**不入库**）：`%LOCALAPPDATA%\awaStar\`
— `data.json`（书签 / 历史 / 密码 / 设置）、`WebView2Data\`（cookie、扩展、登录态）、`Wallpapers\`

---

## 已知问题

- **音乐灵动岛**在 QQ 音乐网页版（`y.qq.com/n/ryqq_v2/player`）只能显示「正在播放音频」：该页面的音频不出现在 DOM 中，也没有 `MediaSession` 元数据，宿主侧因此无法取得曲目名，也无法精确判定暂停
- DevTools 里的那大块**页面预览（Screencast）无法关闭**：属于 DevTools 自身面板，没有公开开关，改它的 DOM 会连带摧毁 Elements 面板
- 设置页 `#lab` 直接访问会落到「关于」pane（hash 路由未注册该 id，从侧栏点击正常）
- 版本检查 / 自动更新**尚未实现**
- 安装包未签名，SmartScreen 会拦一次

---

## 字体与第三方

| 组件 | 协议 |
|---|---|
| HarmonyOS Sans | 华为设备有限公司字体授权（原样分发，未修改字形） |
| 思源黑体 / 思源宋体 / 霞鹜文楷 / 站酷快乐体 | SIL OFL 1.1 |
| JetBrains Mono | SIL OFL 1.1 |
| Windows App SDK / WebView2 | MIT / Microsoft 许可 |

各字体的许可证原文随安装包一起放在 `Assets\Fonts\LICENSES`。

---

## 许可

GPL-3.0，见 [LICENSE](LICENSE)。

```
awaStar — 一个用 WinUI 3 + WebView2 写的 Windows 桌面浏览器
Copyright (C) 2026 awaRRtf
```

本项目与 Microsoft、Google 无关联；「awaStar」为个人项目名称。
## 更新记录

### 0.0.2.1-Alpha

- **修复**：点下载链接（`.exe` / `.zip` / `.mp4` 等）会误报「连接被中断」错误页。下载其实成功了——只是 WebView2 为了转下载主动中断了这次导航，现在不再盖错误页，页面原地不动
- **修复**：收藏夹抽屉 / 标签搜索 / 查找栏关闭后焦点留在界面上，接着按快捷键或打字没反应；现在关闭时自动把焦点还给网页
- **修复**：收藏夹抽屉和标签搜索能同时叠着开；现在互斥，且 `Esc` 能关掉收藏夹

### 0.0.2-Alpha

- **页面右键菜单**：新增「转到此链接」「在新标签页中打开链接」「复制链接地址」；选中一段网址右键可直接跳转或丢给必应搜索（Chromium 原生菜单没有这几项，是自绘的）
- **标签页组**：标签右键 →「标签页组」，可折叠 / 重命名 / 改颜色 / 从组中移除 / 关闭整组，折叠后只留一个组标签
- **性能**：后台标签休眠、节能模式、游戏加速、启动时预热内核、单标签内存超阈值提醒。默认是「全速」（什么都不降级），要省电省内存在「设置 → 系统和性能」里逐项打开
- **新标签页改为 iTab 式网格**：10 个小组件（时钟 / 天气 / 日历 / 待办 / 便签 / 最近访问 / 常用网站 / 快捷入口 / 倒数日 / 书签），可调尺寸、`◀ ▶` 调顺序、一键重置布局
- **收藏夹抽屉**：工具条的文件夹图标或 `Ctrl+Shift+B`，从右侧滑出，带搜索
- **标签搜索** `Ctrl+Shift+A`：按标题或网址模糊找标签，`↑↓` 选、`Enter` 切
- **恢复关闭的标签** `Ctrl+Shift+T`（保留最近 25 个）
- **网页截图**：⋯ 菜单里，可视区 / 整页两种，直接进剪贴板
- **下载可执行文件前的提示**改到灵动岛里问：「这个文件可能会损害你的设备」+「仍然下载 / 取消」，不再弹系统对话框

## 反馈与建议

用着有问题、或者希望加什么功能，直接开 Issue：

**https://github.com/a2650923375vip-cyber/awaStar/issues**

- **报 BUG**：带上版本号、复现步骤、期望结果与实际结果，有截图最好
- **提建议**：说清「你想解决什么问题」，而不是只写「加个 XX 功能」——知道问题才好挑做法

不保证每一条都实现，但都会看。
