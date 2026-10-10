# Captures a window (by process id) to a PNG so the coding agent can visually
# inspect running game instances. Tries PrintWindow with PW_RENDERFULLCONTENT
# first (works for hardware-accelerated windows, no focus steal); falls back to
# bring-to-front + screen copy if the frame comes back empty.
#
# Usage: .\scripts\capture-window.ps1 -ProcessId 12345 -OutPath C:\temp\p1.png

param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$OutPath
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

if (-not ('Win32Cap' -as [type])) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32Cap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
}

$proc = Get-Process -Id $ProcessId -ErrorAction Stop
$hwnd = $proc.MainWindowHandle
if ($hwnd -eq [IntPtr]::Zero) { throw "No main window handle for PID $ProcessId ($($proc.ProcessName))." }

$rect = New-Object Win32Cap+RECT
[Win32Cap]::GetWindowRect($hwnd, [ref]$rect) | Out-Null
$width  = $rect.Right - $rect.Left
$height = $rect.Bottom - $rect.Top
if ($width -le 0 -or $height -le 0) { throw "Window rect is empty for PID $ProcessId." }

function Test-FrameNonEmpty([System.Drawing.Bitmap]$b) {
    # Sample a sparse grid; D3D frames captured without content come back all-black.
    $samples = 0; $lit = 0
    for ($x = 10; $x -lt $b.Width; $x += [Math]::Max(1, [int]($b.Width / 8))) {
        for ($y = 10; $y -lt $b.Height; $y += [Math]::Max(1, [int]($b.Height / 8))) {
            $c = $b.GetPixel($x, $y); $samples++
            if (($c.R + $c.G + $c.B) -gt 12) { $lit++ }
        }
    }
    return ($lit -gt ($samples * 0.02))
}

$bmp = New-Object System.Drawing.Bitmap($width, $height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [Win32Cap]::PrintWindow($hwnd, $hdc, 2)   # 2 = PW_RENDERFULLCONTENT
[void]$g.ReleaseHdc($hdc)
$g.Dispose()

if (-not $ok -or -not (Test-FrameNonEmpty $bmp)) {
    # Fallback: bring to front and copy from screen (steals focus briefly).
    [Win32Cap]::SetForegroundWindow($hwnd) | Out-Null
    Start-Sleep -Milliseconds 350
    [Win32Cap]::GetWindowRect($hwnd, [ref]$rect) | Out-Null
    $width  = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    if ($width -le 0 -or $height -le 0) { throw "Window rect became empty on fallback." }
    $bmp.Dispose()
    $bmp = New-Object System.Drawing.Bitmap($width, $height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size($width, $height))) | Out-Null
    $g.Dispose()
}

$dir = Split-Path -Parent $OutPath
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Host "saved: $OutPath (${width}x${height})"
