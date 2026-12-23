<#
  End-to-end live test for SmartLauncherNext ClipHostBridge mode.
  Requires ClipHostRust running on http://127.0.0.1:28965.
#>
param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [int]$Port = 28965
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

public static class BridgeSmokeUtil {
    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static void TapKey(byte vk) {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(35);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
    }

    public static string PostJson(string url, string body) {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Proxy = null;
        req.Method = "POST";
        req.ContentType = "application/json; charset=utf-8";
        req.Timeout = 3000;
        var data = Encoding.UTF8.GetBytes(body);
        req.ContentLength = data.Length;
        using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    public static string GetText(string url) {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Proxy = null;
        req.Timeout = 3000;
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }
}
'@

$exePath = Join-Path $RepoRoot 'out\SmartLauncherNext.exe'
$testDir = Join-Path $RepoRoot '.smoke\bridge'
$testExe = Join-Path $testDir 'SmartLauncherNext.exe'
$cfgPath = Join-Path $testDir 'launcher.json'
$cmdPath = Join-Path $testDir 'fire.cmd'
$marker  = Join-Path $testDir 'marker.txt'
$logPath = Join-Path $testDir 'debug.log'
$instArg = '--instance=bridge-smoke'
$baseUrl = "http://127.0.0.1:$Port"

$script:failures = New-Object System.Collections.ArrayList
$script:proc = $null

function Assert([bool]$ok, [string]$msg) {
    if ($ok) {
        Write-Host ("  ok   " + $msg) -ForegroundColor Green
    } else {
        Write-Host ("  FAIL " + $msg) -ForegroundColor Red
        [void]$script:failures.Add($msg)
    }
}

function Read-Log {
    if (-not (Test-Path $logPath)) { return '' }
    $fs = [IO.File]::Open($logPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
        try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
    } finally { $fs.Dispose() }
}

function Wait-Log([string]$pattern, [int]$timeoutMs) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        if ((Read-Log) -match $pattern) { return $true }
        Start-Sleep -Milliseconds 80
    }
    return $false
}

try {
    Write-Host '== 1. Prepare isolated bridge instance ==' -ForegroundColor Cyan
    $health = [BridgeSmokeUtil]::GetText("$baseUrl/api/health")
    Assert ($health -match '"ok":true') "ClipHostRust reachable on port $Port"

    if (Test-Path $testDir) { Remove-Item $testDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $testDir | Out-Null
    Copy-Item $exePath $testExe -Force

    [IO.File]::WriteAllText($cmdPath, "@echo off`r`necho FIRED > `"$marker`"`r`n", [Text.Encoding]::ASCII)

    $cfg = @{
        SchemaVersion = 2
        HideWhenInactive = $true
        IdleExitMinutes = 5
        StartWithWindows = $false
        HiddenProcesses = @()
        ClipHostBridgeEnabled = $true
        ClipHostPort = $Port
        Categories = @(
            @{
                Name = 'Test'
                Items = @(
                    @{
                        Name = 'BridgeTest'
                        Type = 'exe'
                        Path = $cmdPath
                        Key = 'F9'
                        IconPath = ''
                        Args = ''
                    }
                )
            }
        )
    } | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText($cfgPath, $cfg, (New-Object Text.UTF8Encoding($false)))

    Write-Host '== 2. Cold-start --cliphost-window opens window menu & arms single-key ==' -ForegroundColor Cyan
    [BridgeSmokeUtil]::PostJson("$baseUrl/api/clip/super-menu", '{"v":1,"kind":"clipSuperMenu","action":"idle"}') | Out-Null
    Start-Sleep -Milliseconds 200
    $script:proc = Start-Process -FilePath $testExe -ArgumentList '--cliphost-window', $instArg -PassThru
    Assert (Wait-Log 'cliphost bridge sse connected' 5000) 'SSE connected on cold-start --cliphost-window'
    Assert (Wait-Log 'cliphost toggle openWindow=True' 3000) 'cold-start --cliphost-window opened ClipHost window menu'
    Assert (Wait-Log 'cliphost superMenu armed=True action=window docked=False hook=True' 3000) 'cold-start armed bridge hook immediately'

    Write-Host '== 3. Warm second-instance --cliphost-window toggles menu closed ==' -ForegroundColor Cyan
    & $testExe --cliphost-window $instArg | Out-Null
    Assert (Wait-Log 'cliphost toggle closeMenu=True' 3000) 'second --cliphost-window toggled menu closed'
    Assert (Wait-Log 'cliphost superMenu armed=False.*hook=False' 3000) 'bridge disarmed after toggle close'

    Write-Host '== 4. Negative test: menu closed -> F9 must NOT trigger ==' -ForegroundColor Cyan
    Start-Sleep -Milliseconds 200
    [BridgeSmokeUtil]::TapKey(0x78) # VK_F9
    Start-Sleep -Milliseconds 350
    Assert (-not (Test-Path $marker)) 'F9 ignored while Super Menu is closed'

    Write-Host '== 5. Negative test: menu on text category -> F9 must NOT trigger ==' -ForegroundColor Cyan
    [BridgeSmokeUtil]::PostJson("$baseUrl/api/host/verb", '{"line":"menu text"}') | Out-Null
    Assert (Wait-Log 'cliphost superMenu ignored action=text' 3000) 'debug.log recorded ignored non-window category (text)'
    Start-Sleep -Milliseconds 200
    [BridgeSmokeUtil]::TapKey(0x78)
    Start-Sleep -Milliseconds 350
    Assert (-not (Test-Path $marker)) 'F9 ignored while Super Menu is on text category'
    [BridgeSmokeUtil]::PostJson("$baseUrl/api/clip/super-menu", '{"v":1,"kind":"clipSuperMenu","action":"idle"}') | Out-Null
    Start-Sleep -Milliseconds 250

    Write-Host '== 6. Positive test: warm --cliphost-window -> F9 triggers launch & closes menu ==' -ForegroundColor Cyan
    & $testExe --cliphost-window $instArg | Out-Null
    Start-Sleep -Milliseconds 350
    [BridgeSmokeUtil]::TapKey(0x78)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path $marker) -and $sw.ElapsedMilliseconds -lt 3000) { Start-Sleep -Milliseconds 80 }

    Assert (Test-Path $marker) 'marker.txt created by single-key launch (F9)'
    Assert (Wait-Log 'cliphost launch key=F9 name=BridgeTest type=exe closeMenu=True ok=True' 3000) 'debug.log recorded launch + closeMenu=True'

    Write-Host '== 7. Clean exit via --quit ==' -ForegroundColor Cyan
    & $testExe --quit $instArg | Out-Null
    $exited = $script:proc.WaitForExit(4000)
    Assert $exited 'process exited cleanly via --quit'

    $finalLog = Read-Log
    Assert (-not ($finalLog -match 'Exception|FAIL')) 'debug.log contains no exceptions'
    Assert (-not ($finalLog -match 'Panel ctor')) 'PanelWindow stayed lazy (never constructed in --cliphost-window mode)'

    Write-Host '== debug.log excerpt ==' -ForegroundColor DarkCyan
    $finalLog -split "`r?`n" | Where-Object { $_ -match 'cliphost|Main|ipc' } | ForEach-Object { Write-Host ("  " + $_) -ForegroundColor DarkGray }
}
finally {
    try { [BridgeSmokeUtil]::PostJson("$baseUrl/api/clip/super-menu", '{"v":1,"kind":"clipSuperMenu","action":"idle"}') | Out-Null } catch {}
    if ($script:proc -and -not $script:proc.HasExited) {
        Stop-Process -Id $script:proc.Id -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($script:failures.Count -gt 0) {
    Write-Host ("FAILED (" + $script:failures.Count + " failures)") -ForegroundColor Red
    exit 1
}
Write-Host 'ALL CLIPHOST BRIDGE TESTS PASSED' -ForegroundColor Green
