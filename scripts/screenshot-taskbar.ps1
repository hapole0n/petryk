<#
.SYNOPSIS
  Saves the primary taskbar strip as a PNG at physical resolution (per-monitor DPI aware, layered windows included).
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\screenshot-taskbar.ps1 -Out C:\Temp\taskbar.png
  Without -Out the file goes to %LOCALAPPDATA%\Petryk\screenshots\taskbar-<time>.png. Prints the path written.
#>
param([string]$Out)
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PetrykShot
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string windowName);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
}
'@

# Per-monitor v2 before any coordinate is read; Windows PowerShell is DPI-unaware and would see scaled pixels.
$pmv2 = [IntPtr]-4
[void][PetrykShot]::SetProcessDpiAwarenessContext($pmv2)
[void][PetrykShot]::SetThreadDpiAwarenessContext($pmv2)

$tray = [PetrykShot]::FindWindow('Shell_TrayWnd', [NullString]::Value) # $null would arrive as ""
if ($tray -eq [IntPtr]::Zero) { throw 'Shell_TrayWnd not found' }
$r = New-Object PetrykShot+RECT
if (-not [PetrykShot]::GetWindowRect($tray, [ref]$r)) { throw 'GetWindowRect failed' }

if (-not $Out) {
    $dir = Join-Path $env:LOCALAPPDATA 'Petryk\screenshots'
    $Out = Join-Path $dir ('taskbar-{0:yyyyMMdd-HHmmss-fff}.png' -f (Get-Date))
}
$Out = [IO.Path]::GetFullPath($Out)
[void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Out))

$bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T), ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
try {
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $screen = [PetrykShot]::GetDC([IntPtr]::Zero)
    $dst = $g.GetHdc()
    try {
        # SRCCOPY | CAPTUREBLT includes layered windows such as the widget surface (Graphics.CopyFromScreen in
        # .NET Framework rejects the combined flag).
        if (-not [PetrykShot]::BitBlt($dst, 0, 0, $bmp.Width, $bmp.Height, $screen, $r.L, $r.T, 0x40CC0020)) { throw 'BitBlt failed' }
    } finally {
        $g.ReleaseHdc($dst)
        [void][PetrykShot]::ReleaseDC([IntPtr]::Zero, $screen)
        $g.Dispose()
    }
    $bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
} finally { $bmp.Dispose() }
Write-Output $Out
