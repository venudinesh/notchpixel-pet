param(
  [int]$Clicks = 30,
  [long]$ProbeHwnd = 0,
  [string]$CountFile = "$env:TEMP\pet-probe.txt",
  [int]$MoveMs = 0,
  [int]$Jitter = 0,
  [switch]$KeepStill
)

# Physical coordinates everywhere. A DPI-unaware probe reads a virtualised
# GetWindowRect and then clicks with physical SetCursorPos, which lands the
# click somewhere else entirely and fakes a pass or a fail.
Add-Type -Namespace CK -Name N -MemberDefinition @'
[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
[DllImport("user32.dll")] public static extern IntPtr GetCapture();
[DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
[DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
'@

[void][CK.N]::SetThreadDpiAwarenessContext([IntPtr](-4))

if ($ProbeHwnd -eq 0) {
  $p = Get-Process powershell | Where-Object { $_.MainWindowTitle -eq 'Pet Click Probe' } | Select-Object -First 1
  if (-not $p) { throw 'probe window not found; pass -ProbeHwnd' }
  $ProbeHwnd = $p.MainWindowHandle.ToInt64()
}

$r = New-Object CK.N+RECT
[void][CK.N]::GetWindowRect([IntPtr]$ProbeHwnd, [ref]$r)
$w = $r.Right - $r.Left
$h = $r.Bottom - $r.Top
if ($w -lt 100 -or $h -lt 100) { throw "probe rect looks wrong: $($r.Left),$($r.Top) ${w}x${h}" }

$pp = 0
[void][CK.N]::GetWindowThreadProcessId([IntPtr]$ProbeHwnd, [ref]$pp)
"probe hwnd=$ProbeHwnd pid=$pp rect=$($r.Left),$($r.Top) ${w}x${h}"

$rand = New-Object System.Random 7
$missed = 0
$captureStuck = 0
$overPet = 0

for ($i = 0; $i -lt $Clicks; $i++) {
  $x = $rand.Next($r.Left + 25, $r.Right - 25)
  $y = $rand.Next($r.Top + 25, $r.Bottom - 25)

  [void][CK.N]::SetCursorPos($x, $y)

  if ($Jitter -gt 0) {
    for ($k = 1; $k -le 4; $k++) {
      [void][CK.N]::SetCursorPos($x + $k * $Jitter, $y + $k * $Jitter)
      Start-Sleep -Milliseconds 12
    }
    [void][CK.N]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 12
  } elseif ($KeepStill) {
    Start-Sleep -Milliseconds 40
  } else {
    Start-Sleep -Milliseconds ($(if ($MoveMs -gt 0) { $MoveMs } else { 40 }))
  }

  # who does the OS say is under the cursor right now
  $pt = New-Object CK.N+POINT
  $pt.X = $x; $pt.Y = $y
  $under = [CK.N]::GetAncestor([CK.N]::WindowFromPoint($pt), 2)
  if ($under -ne [IntPtr]$ProbeHwnd) { $overPet++ }

  $before = [int](Get-Content $CountFile -Raw)

  [CK.N]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 45
  [CK.N]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 55

  $after = [int](Get-Content $CountFile -Raw)
  if ($after -le $before) { $missed++; "  MISS at $x,$y under=0x{0:X} count=$after" -f $under.ToInt64() }

  if ([CK.N]::GetCapture() -ne [IntPtr]::Zero) { $captureStuck++ }
}

"clicks=$Clicks landed=$($Clicks - $missed) missed=$missed captureStuck=$captureStuck notProbeUnderCursor=$overPet"
if ($missed -eq 0) { 'PASS every click reached the probe window' }
else { "FAIL $missed of $Clicks clicks were swallowed" }
