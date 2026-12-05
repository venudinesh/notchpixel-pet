param(
  [long]$PetHwnd = 0,
  [ValidateSet('add','remove','none')] [string]$Layered = 'add',
  [switch]$Raise,
  [switch]$RegionProbe,
  [int]$RegionW = 400,
  [int]$RegionH = 200
)

Add-Type -Namespace ST -Name N -MemberDefinition @'
[DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll", SetLastError=true)] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
[DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
[DllImport("user32.dll", SetLastError=true)] public static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
[DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
[DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
[DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr h, IntPtr rgn);
[DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr rgn, out RECT r);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@

[void][ST.N]::SetThreadDpiAwarenessContext([IntPtr](-4))

if ($PetHwnd -eq 0) {
  $petPid = (Get-Process NotchPixel.Pet -ErrorAction Stop).Id
  $script:best = [IntPtr]::Zero
  $script:area = -1
  Add-Type -Namespace EN -Name N -MemberDefinition @'
public delegate bool EnumProc(IntPtr h, IntPtr l);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@
  $cb = [EN.N+EnumProc]{
    param($h, $l)
    $p = 0
    [void][EN.N]::GetWindowThreadProcessId($h, [ref]$p)
    if ($p -eq $petPid) {
      $tb = New-Object System.Text.StringBuilder 128
      [void][EN.N]::GetWindowText($h, $tb, 128)
      if ($tb.ToString() -eq 'Tamanotch') {
        $script:best = $h
        $script:area = 1
      }
    }
    return $true
  }
  [void][EN.N]::EnumWindows($cb, [IntPtr]::Zero)
  $PetHwnd = $script:best.ToInt64()
}

$h = [IntPtr]$PetHwnd
$r = New-Object ST.N+RECT
[void][ST.N]::GetWindowRect($h, [ref]$r)
$w = $r.Right - $r.Left
$hh = $r.Bottom - $r.Top

$ex = [ST.N]::GetWindowLongPtr($h, -20).ToInt64()
"pet hwnd=$PetHwnd rect=$($r.Left),$($r.Top) ${w}x${hh} style=0x{0:X}" -f $ex

$probeRgn = [ST.N]::CreateRectRgn(0, 0, 0, 0)
$rgnType = [ST.N]::GetWindowRgn($h, $probeRgn)
$box = New-Object ST.N+RECT
$boxOk = [ST.N]::GetRgnBox($probeRgn, [ref]$box)
[void][ST.N]::DeleteObject($probeRgn)
"window region: type=$rgnType boxOk=$boxOk box=$($box.Left),$($box.Top)..$($box.Right),$($box.Bottom)"

if ($Layered -ne 'none') {
  $target = if ($Layered -eq 'add') { $ex -bor 0x80000 } else { $ex -band (-bnot 0x80000) }
  [void][ST.N]::SetWindowLongPtr($h, -20, [IntPtr]$target)
  Start-Sleep -Milliseconds 400
  $now = [ST.N]::GetWindowLongPtr($h, -20).ToInt64()
  $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
  "set layered=$Layered -> style=0x{0:X} (wanted 0x{1:X}) lasterr=$err" -f $now, $target
}

if ($RegionProbe) {
  # Region covering only the top-left corner: every click outside it must reach
  # the window below. If the OS honours a window region, this is the fix.
  $rgn = [ST.N]::CreateRectRgn(0, 0, $RegionW, $RegionH)
  $ok = [ST.N]::SetWindowRgn($h, $rgn, $true)
  "SetWindowRgn(0,0,${RegionW},${RegionH}) -> $ok"
}

if ($Raise) {
  # Put the pet at the top of the topmost band without activating it, so the
  # probe form is directly underneath and a passing click proves pass-through.
  Add-Type -Namespace RW -Name N -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
'@
  $ok = [RW.N]::SetWindowPos($h, [IntPtr](-1), 0, 0, 0, 0, 0x0001 -bor 0x0002 -bor 0x0010)
  "SetWindowPos(HWND_TOPMOST, noactivate) -> $ok"
}
