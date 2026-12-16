; awaStar 安装脚本（Inno Setup 6）
; 由 DSH 会话生成：中文向导、可改安装目录、可选桌面/开始菜单快捷方式、开机启动

#define AppName "awaStar"
#define AppVersion "0.0.3.2-Alpha"
#define AppPublisher "awaRRtf"
#define AppExe "awaStar.exe"
#define AppSrc "..\dist\app"

[Setup]
AppId={{7C1F2B54-9E4A-4B7E-9A21-6F3C8D5E1A02}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=no
AllowNoIcons=yes
OutputDir=..\dist
OutputBaseFilename=awaStar-Setup-{#AppVersion}
SetupIconFile=..\MiniBrowser\Assets\awaStar.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; 安装界面：深色渐变横幅 + 自定义左侧大图
WizardImageFile=wizard.bmp
WizardSmallImageFile=wizard-small.bmp
WizardImageStretch=no
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
PrivilegesRequired=lowest
MinVersion=10.0.17763
; 动画：安装时显示进度 + 完成页跑马灯
DisableWelcomePage=no
DisableFinishedPage=no
ShowLanguageDialog=no
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "cn"; MessagesFile: "compiler:Default.isl"

; 只覆盖关键文案（完整简体中文 isl 是第三方文件，暂不引入）
[Messages]
WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=即将在你的电脑上安装 [name/ver]。%n%n建议先关闭其他正在运行的程序，然后点「下一步」继续。
WizardNext=下一步(&N) >
WizardBack=< 上一步(&B)
WizardCancel=取消
ButtonNext=下一步(&N) >
ButtonBack=< 上一步(&B)
ButtonInstall=安装(&I)
ButtonFinish=完成(&F)
ButtonCancel=取消
ButtonBrowse=浏览(&R)...
SelectDirLabel3=安装程序将把 [name] 安装到下面的文件夹。%n%n如需换到别的盘或目录，点「浏览」选择；直接点「下一步」用默认位置。
SelectDirBrowseLabel=点「下一步」继续；想换位置就点「浏览」。
SelectTasksLabel2=选择安装程序要执行的附加任务，然后点「下一步」。
ReadyLabel1=准备就绪，可以开始安装
ReadyLabel2a=点「安装」开始；想复核或修改设置就点「上一步」。
FinishedHeadingLabel=[name] 安装完成
FinishedLabelNoIcons=[name] 已安装到你的电脑上。
FinishedLabel=[name] 已安装到你的电脑上，可以从开始菜单或桌面图标启动。
ClickFinish=点「完成」退出安装程序。
CreateAppDir=创建程序文件夹
ConfirmUninstall=确定要卸载 [name] 吗？%n%n书签、历史、密码、扩展等数据会一并删除。

[CustomMessages]
cn.LaunchApp=立即运行 awaStar
cn.CreateDesktopIcon=创建桌面快捷方式(&D)
cn.CreateQuickLaunch=创建开始菜单项(&S)
cn.AutoStart=开机自动启动(&A)
cn.TaskGroup=附加任务
cn.AutoStartDesc=登录 Windows 后自动打开 awaStar

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:TaskGroup}"
Name: "quicklaunchicon"; Description: "{cm:CreateQuickLaunch}"; GroupDescription: "{cm:TaskGroup}"; Flags: unchecked
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:TaskGroup}"; Flags: unchecked

[Files]
Source: "{#AppSrc}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{userstartup}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\WebView2Data"
Type: dirifempty; Name: "{app}"

; ===== 稀疏包：给 awaStar 补包标识（SMTC 需要）=====
[Files]
Source: "{#AppSrc}\AppxManifest.xml"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#AppSrc}\Assets\Square44x44Logo.png"; DestDir: "{app}\Assets"; Flags: ignoreversion
Source: "{#AppSrc}\Assets\Square150x150Logo.png"; DestDir: "{app}\Assets"; Flags: ignoreversion
Source: "{#AppSrc}\Assets\Wide310x150Logo.png"; DestDir: "{app}\Assets"; Flags: ignoreversion
Source: "{#AppSrc}\Assets\StoreLogo.png"; DestDir: "{app}\Assets"; Flags: ignoreversion

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Add-AppxPackage -Register '{app}\AppxManifest.xml' -ExternalLocation '{app}'"""; Flags: runhidden waituntilterminated; StatusMsg: "Registering browser identity..."

[UninstallRun]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-AppxPackage awaStar.Browser | Remove-AppxPackage"""; Flags: runhidden waituntilterminated

[Code]
// 前置检查：WebView2 运行时（Windows 10 1809 起多数已内置，但企业版/精简版可能没有）
function WebView2Installed(): Boolean;
var
  key: string;
begin
  Result :=
    RegKeyExists(HKLM64, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}') or
    RegKeyExists(HKLM,   'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}') or
    RegKeyExists(HKCU,   'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}');
end;

function InitializeSetup(): Boolean;
var
  r: Integer;
  code: Integer;
begin
  Result := True;
  if not WebView2Installed() then
  begin
    r := MsgBox('awaStar 需要 Microsoft Edge WebView2 运行时才能显示网页。' + #13#10#13#10 +
                '点「是」打开微软官方下载页（约 2 MB，装完再运行本安装程序）；' + #13#10 +
                '点「否」继续安装（装完可能打不开网页）。',
                mbConfirmation, MB_YESNO);
    if r = IDYES then
    begin
      ShellExec('open', 'https://go.microsoft.com/fwlink/p/?LinkId=2124703', '', '', SW_SHOWNORMAL, ewNoWait, code);
      Result := False;
    end;
  end;
end;
