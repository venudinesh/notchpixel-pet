param([int]$Pid_ = 0)

Add-Type -Namespace T7 -Name N -MemberDefinition @'
public delegate bool EnumProc(IntPtr h, IntPtr l);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@

$script:rows = @()
$cb = [T7.N+EnumProc]{
  param($h, $l)
  $p = 0
  [void][T7.N]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq $Pid_) {
    $c = New-Object System.Text.StringBuilder 256
    [void][T7.N]::GetClassName($h, $c, 256)
    $t = New-Object System.Text.StringBuilder 256
    [void][T7.N]::GetWindowText($h, $t, 256)
    $r = New-Object T7.N+RECT
    [void][T7.N]::GetWindowRect($h, [ref]$r)
    $ex = [T7.N]::GetWindowLongPtr($h, -20).ToInt64()
    $vis = [T7.N]::IsWindowVisible($h)
    $script:rows += [pscustomobject]@{
      hwnd = $h.ToInt64()
      vis  = $vis
      ex   = ('0x{0:X}' -f $ex)
      T    = (($ex -band 0x20) -ne 0)
      rect = "$($r.Left),$($r.Top) $($r.Right - $r.Left)x$($r.Bottom - $r.Top)"
      cls  = $c.ToString()
      title = $t.ToString()
    }
  }
  return $true
}
[void][T7.N]::EnumWindows($cb, [IntPtr]::Zero)
$rows | Sort-Object hwnd | Format-Table -AutoSize | Out-String -Width 240
