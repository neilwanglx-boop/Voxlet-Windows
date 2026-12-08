<#
GUI test helpers for VoiceInput. Dot-source it:  . .\gui.ps1
  Find-Windows -Title "语音输入"                    -> objects with Hwnd, Rect, Class, Title, Pid
  Save-WindowShot -Hwnd $h -Path x.png [-Front]     -> screen capture of the window rect
  Save-ScreenRegion -Left .. -Top .. -Width .. -Height .. -Path x.png
  Send-Key -Vk 0xA5 [-Up]                           -> SendInput (0xA5 = right Alt)
  Get-UiText -Hwnd $h                               -> text of the first Document/Edit element (UI Automation)
#>

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not ("GuiTest" -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class GuiTest {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public delegate bool EnumProc(IntPtr h, IntPtr p);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int c);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int c);
  [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint type);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);

  public static List<object[]> Find(string titlePart, string clsPart) {
    var hits = new List<object[]>();
    EnumWindows((h, p) => {
      if (!IsWindowVisible(h)) return true;
      var c = new StringBuilder(256); GetClassNameW(h, c, 256);
      var t = new StringBuilder(512); GetWindowTextW(h, t, 512);
      if (!string.IsNullOrEmpty(titlePart) && t.ToString().IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) < 0) return true;
      if (!string.IsNullOrEmpty(clsPart) && c.ToString().IndexOf(clsPart, StringComparison.OrdinalIgnoreCase) < 0) return true;
      RECT r;
      // The DWM frame bounds exclude the invisible resize border that GetWindowRect includes.
      if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) != 0) GetWindowRect(h, out r);
      uint pid; GetWindowThreadProcessId(h, out pid);
      hits.Add(new object[] { h.ToInt64(), r.Left, r.Top, r.Right, r.Bottom, c.ToString(), t.ToString(), (int)pid });
      return true;
    }, IntPtr.Zero);
    return hits;
  }
}
'@
}

# Per-monitor DPI aware, so window rects and screen pixels agree.
[GuiTest]::SetThreadDpiAwarenessContext([IntPtr]-4) | Out-Null

function Find-Windows([string]$Title, [string]$Class) {
  foreach ($h in [GuiTest]::Find($Title, $Class)) {
    [pscustomobject]@{ Hwnd = [IntPtr][long]$h[0]; Left = $h[1]; Top = $h[2]; Right = $h[3]; Bottom = $h[4]; Class = $h[5]; Title = $h[6]; Pid = $h[7] }
  }
}

function Save-ScreenRegion([int]$Left, [int]$Top, [int]$Width, [int]$Height, [string]$Path) {
  $bmp = New-Object System.Drawing.Bitmap $Width, $Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($Left, $Top, 0, 0, (New-Object System.Drawing.Size $Width, $Height))
  $g.Dispose()
  $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
}

function Save-WindowShot([IntPtr]$Hwnd, [string]$Path, [switch]$Front) {
  if ($Front) {
    [GuiTest]::ShowWindow($Hwnd, 9) | Out-Null
    [GuiTest]::SetForegroundWindow($Hwnd) | Out-Null
    Start-Sleep -Milliseconds 700
  }
  $w = Find-Windows | Where-Object { $_.Hwnd -eq $Hwnd } | Select-Object -First 1
  if (-not $w) { throw "window $Hwnd not visible" }
  Save-ScreenRegion $w.Left $w.Top ($w.Right - $w.Left) ($w.Bottom - $w.Top) $Path
}

function Send-Key([int]$Vk, [switch]$Up) {
  $flags = 0
  if ($Vk -in 0xA5, 0xA3, 0x2E, 0x2D, 0x25, 0x26, 0x27, 0x28) { $flags = $flags -bor 1 }   # extended keys
  if ($Up) { $flags = $flags -bor 2 }
  [GuiTest]::keybd_event([byte]$Vk, [byte][GuiTest]::MapVirtualKey($Vk, 0), $flags, [UIntPtr]::Zero)
}

function Get-UiText([IntPtr]$Hwnd) {
  $root = [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
  foreach ($type in [System.Windows.Automation.ControlType]::Document, [System.Windows.Automation.ControlType]::Edit) {
    $cond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty), $type
    $el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if ($el) {
      $pattern = $null
      if ($el.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) { return $pattern.DocumentRange.GetText(-1) }
      if ($el.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) { return $pattern.Current.Value }
    }
  }
  return $null
}
