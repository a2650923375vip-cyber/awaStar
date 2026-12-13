# 稀疏 MSIX（给 awaStar 补包标识，只为 SMTC）

目的：让 `SmtcBridge` 里的 `GlobalSystemMediaTransportControlsSessionManager.RequestAsync()`
能正常返回会话（未打包 Win32 会抛异常 → 岛拿不到歌名/进度/暂停）。

## 事实

- 主程序仍是普通 exe（`dist\app\awaStar.exe`），安装位置不变、可改目录、可卸载。
- 稀疏包只提供 `AppxManifest.xml`，`Application` 用 `Executable="awaStar.exe"` 外链到安装目录。
- Identity 一旦确定就不能变（Publisher 必须与签名证书主题一致）：
  - `Name="awaStar.Browser"`，`Publisher="CN=awaStar-dev"`，`Version="0.0.1.0"`，`ProcessorArchitecture="x64"`

## 需要的工具（本机已有，来自 NuGet 包）

```
%USERPROFILE%\.nuget\packages\microsoft.windows.sdk.buildtools\10.0.28000.3231\bin\10.0.28000.0\x64\makeappx.exe
%USERPROFILE%\.nuget\packages\microsoft.windows.sdk.buildtools\10.0.28000.3231\bin\10.0.28000.0\x64\signtool.exe
```

> `signtool.exe` 不在 PATH 里；`Windows Kits\10\bin` 目录为空，别去那儿找。

## 一次性步骤

1. **证书**（当前用户，不需要管理员）
   ```powershell
   $c = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=awaStar-dev" `
        -KeyUsage DigitalSignature -FriendlyName "awaStar Dev" `
        -CertStoreLocation "Cert:\CurrentUser\My" -NotAfter (Get-Date).AddYears(5)
   Export-PfxCertificate -Cert $c -FilePath installer\SparsePackage\awaStar-dev.pfx -Password (ConvertTo-SecureString -String "awaStar" -Force -AsPlainText)
   Export-Certificate  -Cert $c -FilePath installer\SparsePackage\awaStar-dev.cer
   Import-Certificate  -FilePath installer\SparsePackage\awaStar-dev.cer -CertStoreLocation Cert:\CurrentUser\Root
   Import-Certificate  -FilePath installer\SparsePackage\awaStar-dev.cer -CertStoreLocation Cert:\CurrentUser\TrustedPeople
   ```
   （用户机器上安装时要先装这个 .cer 到「受信任的根」，安装器里用 `certutil -addstore -user Root` 做）

2. **清单**：`AppxManifest.xml` 中 `Executable` 写相对路径 `awaStar.exe`，
   安装时把 `AppxManifest.xml` + `Assets\*.png` 拷到 `{app}` 目录，再由安装器执行
   ```powershell
   Add-AppxPackage -Register "{app}\AppxManifest.xml" -ExternalLocation "{app}"
   ```
   `-ExternalLocation` 是关键：包内容不在 WindowsApps，而在安装目录。

3. **卸载**：`Remove-AppxPackage awaStar.Browser_0.0.1.0_x64__<PublisherId>`
   （安装器 `[UninstallRun]` 里调，`Flags: runhidden`）

## 需要补的文件（下一轮）

- `AppxManifest.xml`：`Identity` / `Properties` / `Dependencies(TargetDeviceFamily Windows.Desktop 10.0.19041)` /
  `Applications > Application(Executable="awaStar.exe", EntryPoint="Windows.FullTrustApplication") +
  uap:VisualElements(AppListEntry="none")` / `Capabilities: rescap:runFullTrust`
- `Assets\Square150x150Logo.png`、`Square44x44Logo.png`、`StoreLogo.png`（从 `MiniBrowser\Assets\awaStar.ico` 导出多尺寸）
- 安装器 `awaStar.iss` 里加 `[Files]`（manifest + assets）与 `[Run]`
  `Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""Add-AppxPackage -Register '{app}\AppxManifest.xml' -ExternalLocation '{app}'"""; Flags: runhidden waituntilterminated`

## 验证 SMTC 是否通的判据

启动 awaStar → 打开 QQ 音乐播放器页并播放 → 岛应显示**真歌名 + 真进度**（不再是站点标题、不再卡「已暂停」）。
若仍是站点标题，说明 `SmtcBridge.Has` 还是 false：先单独跑 `Get-CimInstance` 之外的最小测试——
在 PowerShell 里 `Add-AppxPackage` 注册成功后，用 `Get-AppxPackage awaStar.Browser` 确认包已注册。
