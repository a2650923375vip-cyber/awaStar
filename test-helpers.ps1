# MiniBrowser 测试小工具（dot-source 使用：. .\test-helpers.ps1）
# 注意：每个 pwsh 调用都是新进程，所以类型定义写在这里，dot-source 一次即可。
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$helperSrc = @"
using System;
using System.Runtime.InteropServices;
public class MBHelper {
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr extra);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
"@
if (-not ("MBHelper" -as [type])) { Add-Type -TypeDefinition $helperSrc }
# 让进程按物理像素工作，截图与点击坐标一致
[void][MBHelper]::SetProcessDpiAwarenessContext([IntPtr](-4))

$global:Keys = New-Object -ComObject WScript.Shell
$global:MBShotDir = "C:\Users\awaRRtf\Documents\deepseek-harness\default-workspace\minibrowser\shots"
New-Item -ItemType Directory -Force -Path $global:MBShotDir | Out-Null

function Get-Rect($proc) {
  $proc.Refresh()
  $r = New-Object MBHelper+RECT
  [void][MBHelper]::GetWindowRect($proc.MainWindowHandle, [ref]$r)
  return $r
}

function Shot($proc, [string]$name, [string]$sub = "") {
  $r = Get-Rect $proc
  $bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
  $g.Dispose()
  $dir = if ($sub) { Join-Path $global:MBShotDir $sub } else { $global:MBShotDir }
  New-Item -ItemType Directory -Force -Path $dir | Out-Null
  $path = Join-Path $dir "$name.png"
  $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  Write-Host "shot $name -> $path"
  return $path
}

function Click-At([int]$x, [int]$y) {
  [void][MBHelper]::SetCursorPos($x, $y)
  Start-Sleep -Milliseconds 160
  [MBHelper]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [MBHelper]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 400
}

function Right-Click-At([int]$x, [int]$y) {
  [void][MBHelper]::SetCursorPos($x, $y)
  Start-Sleep -Milliseconds 160
  [MBHelper]::mouse_event(0x0008, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [MBHelper]::mouse_event(0x0010, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 400
}

function Activate-Window($proc) {
  $proc.Refresh()
  [void][MBHelper]::ShowWindow($proc.MainWindowHandle, 9)
  $ok = [void][MBHelper]::SetForegroundWindow($proc.MainWindowHandle)
  Start-Sleep -Milliseconds 250
  return $ok
}

# 取消置顶：自动化为了让按键落进窗口会临时用 HWND_TOPMOST，
# 用完必须摘掉，否则用户会觉得这个程序永远盖着别的窗口。
function Release-Topmost($proc) {
  $proc.Refresh()
  # 0x0001 NOSIZE | 0x0002 NOMOVE | 0x0010 NOACTIVATE
  [void][MBHelper]::SetWindowPos($proc.MainWindowHandle, [IntPtr](-2), 0, 0, 0, 0, 0x0013)
  Start-Sleep -Milliseconds 150
}

# 把窗口摆到固定位置和大小，方便按像素坐标点击/截图
function Set-WindowBox($proc, [int]$x, [int]$y, [int]$w, [int]$h) {
  $proc.Refresh()
  [void][MBHelper]::SetWindowPos($proc.MainWindowHandle, [IntPtr]::Zero, $x, $y, $w, $h, 0x0040)
  Start-Sleep -Milliseconds 500
}
