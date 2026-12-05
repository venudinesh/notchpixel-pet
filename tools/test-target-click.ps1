param([long]$Target, [long]$PetHwnd = 0)

Add-Type -Namespace TE -Name N -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
'@

function Cls([IntPtr]$h) {
  $sb = New-Object System.Text.StringBuilder 256
  [void][TE.N]::GetClassName($h, $sb, 256)
  return $sb.ToString()
}

$t = [IntPtr]$Target
[void][TE.N]::SetWindowPos($t, [IntPtr](-1), 0, 0, 0, 0, 0x0003)   # TOPMOST
Start-Sleep -Milliseconds 900

$r = New-Object TE.N+RECT
[void][TE.N]::GetWindowRect($t, [ref]$r)
$cx = [int](($r.Left + $r.Right) / 2)
$cy = [int](($r.Top + $r.Bottom) / 2)

$pt = New-Object TE.N+POINT
$pt.X = $cx; $pt.Y = $cy
$under = [TE.N]::WindowFromPoint($pt)
"click $cx,$cy  under=$under ($(Cls $under))  target=$Target  pet=$PetHwnd"

if ($under -eq [IntPtr]$PetHwnd -and $PetHwnd -ne 0) {
  'FAIL pet overlay is the top window at the click point'
} else {
  [void][TE.N]::SetCursorPos($cx, $cy)
  Start-Sleep -Milliseconds 300
  [TE.N]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 90
  [TE.N]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 800
  $fg = [TE.N]::GetForegroundWindow()
  if ($fg -eq $t) { 'PASS click reached the target app, it holds the foreground' }
  else { "FAIL foreground=$fg ($(Cls $fg)) target=$t" }
}

[void][TE.N]::SetWindowPos($t, [IntPtr](-2), 0, 0, 0, 0, 0x0003)   # NOTOPMOST
