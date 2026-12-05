param([long]$PetHwnd, [int]$Seconds = 45)

Add-Type -Namespace TH -Name N -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
'@

function T { return ((([TH.N]::GetWindowLongPtr([IntPtr]$PetHwnd, -20).ToInt64()) -band 0x20) -ne 0) }

$W = 2048; $H = 1104
$islandL = [int]($W/2 - 130); $islandR = [int]($W/2 + 130); $islandB = 60

$samples = 0; $blocked = 0; $blockedOut = 0
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$a = 0.0
while ($sw.Elapsed.TotalSeconds -lt $Seconds) {
  $a += 0.21
  $x = [int](1024 + [Math]::Cos($a) * 520)
  $y = [int](620 + [Math]::Sin($a * 0.8) * 330)
  if ($x -lt 20) { $x = 20 }; if ($x -gt $W-20) { $x = $W-20 }
  if ($y -lt 20) { $y = 20 }; if ($y -gt $H-20) { $y = $H-20 }
  [void][TH.N]::SetCursorPos($x, $y)
  Start-Sleep -Milliseconds 45
  $samples++
  if (-not (T)) {
    $blocked++
    $inIsland = ($y -le $islandB -and $x -ge $islandL -and $x -le $islandR)
    if (-not $inIsland) { $blockedOut++; "  BLOCKED at $x,$y" }
  }
}
"motion samples=$samples blocked=$blocked blockedOutsideIsland=$blockedOut"
if ($blockedOut -eq 0) { 'PASS desktop stayed clickable for the whole motion run' } else { 'FAIL cursor entered the pet hit rect while roaming' }
