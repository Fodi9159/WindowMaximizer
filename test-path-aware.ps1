# Regression test for path-aware window state and reopen behavior.
#   Explorer: maximize + close -> reopen maximized; restore + close -> reopen normal.
#   LuaTools: same cycle, when it is installed and not already running.
# The test uses its own temp folder and removes the records it creates.
param([switch]$SkipLuaTools)

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WMP {
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr h, ref WP p);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, ref R r);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [StructLayout(LayoutKind.Sequential)] public struct P { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct R { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)] public struct WP { public int length, flags, showCmd; public P min, max; public R normal; }
}
"@

if (-not (Get-Process WindowMaximizer -ErrorAction SilentlyContinue)) {
    "FAIL WindowMaximizer is not running; start it before this test."
    exit 2
}

$script:failed = 0
function Check($ok, $name) {
    if ($ok) { "PASS $name" } else { "FAIL $name"; $script:failed++ }
}
function Find-Title([string]$title) {
    $script:found = [IntPtr]::Zero
    [WMP]::EnumWindows({
        param($h, $p)
        $s = New-Object Text.StringBuilder 512
        [void][WMP]::GetWindowText($h, $s, 512)
        if ($s.ToString() -eq $title) { $script:found = $h; return $false }
        return $true
    }, [IntPtr]::Zero) | Out-Null
    return $script:found
}
function Wait-Title([string]$title, [int]$seconds = 15) {
    for ($i = 0; $i -lt $seconds * 10; $i++) {
        $h = Find-Title $title
        if ($h -ne [IntPtr]::Zero) { return $h }
        Start-Sleep -Milliseconds 100
    }
    return [IntPtr]::Zero
}
function Get-State($h) {
    $p = New-Object WMP+WP
    $p.length = [Runtime.InteropServices.Marshal]::SizeOf([type][WMP+WP])
    [void][WMP]::GetWindowPlacement($h, [ref]$p)
    return $p.showCmd
}
function Close-Title([string]$title) {
    $h = Find-Title $title
    if ($h -ne [IntPtr]::Zero) {
        [void][WMP]::PostMessage($h, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        for ($i = 0; $i -lt 50 -and (Find-Title $title) -ne [IntPtr]::Zero; $i++) {
            Start-Sleep -Milliseconds 100
        }
    }
}
function Get-PathHash([string]$path) {
    $full = (Resolve-Path $path).Path.ToUpperInvariant()
    $sha = [Security.Cryptography.SHA256]::Create()
    $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($full))
    return ([BitConverter]::ToString($bytes)).Replace("-", "").ToLower().Substring(0, 12)
}
function Get-RegName([string]$key) {
    $sha = [Security.Cryptography.SHA1]::Create()
    $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($key))
    return ([BitConverter]::ToString($bytes)).Replace("-", "").ToLower()
}
function Clear-State([string]$exe, [string]$exePath, [string]$cls, [string]$title) {
    $ph = Get-PathHash $exePath
    $new = "$exe|$ph|$cls|$title"
    $old = "$exe|$cls|$title"
    foreach ($key in @($new, $old)) {
        foreach ($name in @((Get-RegName $key), (Get-RegName ($key + "|bounds")))) {
            Remove-ItemProperty HKCU:\Software\WindowMaximizer -Name $name -ErrorAction SilentlyContinue
            Remove-ItemProperty HKCU:\Software\WindowMaximizer -Name ($name + ":seen") -ErrorAction SilentlyContinue
        }
    }
}
# Restore with a real caption double-click: the app now puts back a window
# demoted without input, so a programmatic ShowWindow would be re-maximized.
# The window must be foreground for the input to land on it.
function Restore-ByTitleBar([IntPtr]$h) {
    for ($i = 0; $i -lt 4 -and [WMP]::GetForegroundWindow() -ne $h; $i++) {
        [WMP]::keybd_event(0x12, 0, 0, [IntPtr]::Zero)
        [WMP]::keybd_event(0x1B, 0, 0, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [WMP]::keybd_event(0x1B, 0, 2, [IntPtr]::Zero)
        [WMP]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 450
    }
    if ([WMP]::GetForegroundWindow() -ne $h) { return $false }
    $r = New-Object WMP+R
    [void][WMP]::GetWindowRect($h, [ref]$r)
    [WMP]::SetCursorPos([int](($r.l + $r.r) / 2), $r.t + 12)
    Start-Sleep -Milliseconds 80
    [WMP]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 30
    [WMP]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 40
    [WMP]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 30
    [WMP]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
    return $true
}
function Test-Cycle([string]$name, [scriptblock]$open, [string]$title, [string]$exe, [string]$exePath, [string]$cls) {
    # Close first: a stale test window can write its state after the clear.
    Close-Title $title
    Clear-State $exe $exePath $cls $title
    & $open
    $h = Wait-Title $title
    if ($h -eq [IntPtr]::Zero) { Check $false "$name window opened"; return }
    [void][WMP]::ShowWindow($h, 3)
    Start-Sleep -Seconds 2
    Close-Title $title
    Start-Sleep -Seconds 4

    & $open
    $h = Wait-Title $title
    $max = if ($h -eq [IntPtr]::Zero) { -1 } else { Get-State $h }
    Check ($max -eq 3) "$name reopens maximized (got $max)"
    if ($h -ne [IntPtr]::Zero) {
        # Wait past the open re-assert window, then restore the way a user does.
        Start-Sleep -Seconds 3
        if (-not (Restore-ByTitleBar $h)) {
            Check $false "$name window is foreground for the restore"
            Close-Title $title
            return
        }
        # Let Explorer commit the restore before the app's next placement pass;
        # without the short gap the close can race the transition animation.
        Start-Sleep -Milliseconds 500
        $restored = Get-State $h
        Check ($restored -eq 1) "$name restores on a title-bar double-click (got $restored)"
        # Wait past MaximizeHistoryMs so a late max reading cannot decide this
        # close as maximized; the point here is the record, not animation timing.
        Start-Sleep -Seconds 4
        Close-Title $title
        Start-Sleep -Seconds 4

        & $open
        $h = Wait-Title $title
        $normal = if ($h -eq [IntPtr]::Zero) { -1 } else { Get-State $h }
        Check ($normal -eq 1) "$name reopens normal after a restore (got $normal)"
        Close-Title $title
    }
    Clear-State $exe $exePath $cls $title
}

$folder = Join-Path $env:TEMP "WindowMaximizerPathTest"
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$explorer = Join-Path $env:WINDIR "explorer.exe"
$folderTitle = (Split-Path $folder -Leaf) + " - File Explorer"
Test-Cycle "Explorer" { Start-Process $explorer $folder } $folderTitle "explorer.exe" $explorer "CabinetWClass"
Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue

if (-not $SkipLuaTools) {
    $lua = Join-Path $env:LOCALAPPDATA "LuaTools\current\LuaTools.exe"
    $luaRunning = @(Get-Process LuaTools -ErrorAction SilentlyContinue).Count -gt 0
    if ((Test-Path $lua) -and -not $luaRunning) {
        try {
            Test-Cycle "LuaTools" { Start-Process $lua } "LuaTools" "LuaTools.exe" $lua "HwndWrapper[LuaTools;]"
        }
        finally {
            # LuaTools hides on close instead of exiting. Remove only the
            # process this test started; the pre-run check proved none existed.
            Get-Process LuaTools -ErrorAction SilentlyContinue | Stop-Process -Force
        }
    }
    else {
        "SKIP LuaTools (not installed or already running)"
    }
}

if ($script:failed -eq 0) { "All regression checks passed."; exit 0 }
"$script:failed regression check(s) failed."
exit 1
