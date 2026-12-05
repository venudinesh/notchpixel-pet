param([int]$Pid_ = 0, [int]$Step = 120, [long]$Hwnd = 0)

Add-Type -Namespace T6 -Name N -MemberDefinition @'
public delegate bool EnumProc(IntPtr h, IntPtr l);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@

$script:hwnd = [IntPtr]$Hwnd
$cb = [T6.N+EnumProc]{
  param($h, $l)
  $p = 0
  [void][T6.N]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq $Pid_ -and [T6.N]::IsWindowVisible($h) -and $script:hwnd -eq [IntPtr]::Zero) {
    $r = New-Object T6.N+RECT
    [void][T6.N]::GetWindowRect($h, [ref]$r)
    if (($r.Right - $r.Left) -ge 1500) { $script:hwnd = $h }
  }
  return $true
}
[void][T6.N]::EnumWindows($cb, [IntPtr]::Zero)
"hwnd=$hwnd"

$W = 2048; $H = 1152
$blocked = @()
for ($y = 60; $y -lt $H; $y += $Step) {
  $row = ''
  for ($x = 40; $x -lt $W; $x += $Step) {
    [void][T6.N]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 45
    $ex = [T6.N]::GetWindowLongPtr($script:hwnd, -20).ToInt64()
    if (($ex -band 0x20) -ne 0) { $row += '.' } else { $row += '#'; $blocked += ,@($x, $y) }
  }
  "{0,4} {1}" -f $y, $row
}
"blocked points: $($blocked.Count)"
foreach ($b in $blocked) { "  {0},{1}" -f $b[0], $b[1] }
