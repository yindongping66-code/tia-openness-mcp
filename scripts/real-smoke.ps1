param(
    [string]$Worker,
    [string]$ProjectDir = (Join-Path $env:LOCALAPPDATA 'TiaMcp\projects'),
    [string]$Name = 'McpProbe',
    [int]$CreateTimeoutSec = 280
)
# 真实 TIA V20 Worker 冒烟：env_check → project_create（启动 TIA 无界面实例）→ project_info → save → close
# 用法: pwsh -File scripts\real-smoke.ps1
$ErrorActionPreference = 'Stop'
if (-not $Worker) {
    $cands = @('..\app\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Release\net48\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe')
    $Worker = $cands | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_)) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Worker) { throw "Worker not found, tried: $($cands -join ', ')" }
}
$Worker = [IO.Path]::GetFullPath($Worker)
if (-not (Test-Path $Worker)) { throw "Worker not found: $Worker" }
New-Item -ItemType Directory -Force -Path $ProjectDir | Out-Null

# 预检：TIA V20 Openness 白名单（未授权时首次启动 TIA 会在桌面弹「Openness 访问」模态窗，无人点击就表现为超时）
try {
    $wfi = Get-Item -LiteralPath $Worker
    $wkey = "HKLM:\SOFTWARE\Siemens\Automation\Openness\20.0\Whitelist\$($wfi.Name)"
    $wmt = $wfi.LastWriteTimeUtc.ToString('yyyy/MM/dd HH:mm:ss.fff')
    $wsha = [System.Security.Cryptography.SHA256]::Create()
    $wsh = [Convert]::ToBase64String($wsha.ComputeHash([System.IO.File]::ReadAllBytes($wfi.FullName))); $wsha.Dispose()
    $whit = $false
    if (Test-Path -LiteralPath $wkey) {
        foreach ($e in @(Get-ChildItem -LiteralPath $wkey -ErrorAction SilentlyContinue)) {
            $v = Get-ItemProperty -LiteralPath $e.PSPath -ErrorAction SilentlyContinue
            if ("$($v.Path)" -ieq $wfi.FullName -and "$($v.DateModified)" -eq $wmt -and "$($v.FileHash)" -eq $wsh) { $whit = $true; break }
        }
    }
    if (-not $whit) {
        Write-Host "[whitelist] WARN: Worker 未在 TIA V20 Openness 白名单中，首次启动 TIA 请在桌面弹窗点【全部确定】；或管理员运行 scripts\openness-whitelist.ps1"
    }
} catch { }

# 避免重名：已存在则加序号
$i = 1; $base = $Name
while (Test-Path (Join-Path $ProjectDir $Name)) { $Name = "$base`_$i"; $i++ }

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $Worker
$psi.WorkingDirectory = Split-Path $Worker
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

Write-Host "[real-smoke] starting worker: $Worker"
$p = [System.Diagnostics.Process]::Start($psi)
$utf8 = [System.Text.UTF8Encoding]::new($false)
$sw = [System.IO.StreamWriter]::new($p.StandardInput.BaseStream, $utf8); $sw.AutoFlush = $true
$sr = [System.IO.StreamReader]::new($p.StandardOutput.BaseStream, $utf8)
$errTask = $p.StandardError.ReadToEndAsync()
$script:id = 0

function Invoke-Worker([string]$Method, [hashtable]$Params = @{}, [int]$TimeoutSec = 60) {
    $script:id++
    $msg = @{ jsonrpc = '2.0'; id = $script:id; method = $Method; params = $Params } | ConvertTo-Json -Depth 20 -Compress
    $sw.WriteLine($msg)
    $task = $sr.ReadLineAsync()
    if (-not $task.Wait($TimeoutSec * 1000)) { throw "$Method 超时（${TimeoutSec}s）" }
    $line = $task.Result
    if ($null -eq $line) { throw "worker stdout 已关闭" }
    $resp = $line | ConvertFrom-Json -Depth 80
    if ($resp.error) { throw "$Method RPC 错误: $($resp.error.message)" }
    return $resp.result
}

$failed = $false
try {
    Write-Host '--- env_check ---'
    $envr = Invoke-Worker 'env_check' @{} 30
    Write-Host ($envr | ConvertTo-Json -Compress)

    Write-Host "--- project_create ($Name -> $ProjectDir) ---"
    $t = [System.Diagnostics.Stopwatch]::StartNew()
    $created = Invoke-Worker 'project_create' @{ name = $Name; directory = $ProjectDir } $CreateTimeoutSec
    $t.Stop()
    Write-Host ("project_create ok in {0:N1}s" -f $t.Elapsed.TotalSeconds)
    Write-Host ($created | ConvertTo-Json -Compress)
    $sid = $created.sessionId

    Write-Host '--- project_info ---'
    $info = Invoke-Worker 'project_info' @{ sessionId = $sid } 60
    Write-Host ($info | ConvertTo-Json -Depth 6 -Compress)

    Write-Host '--- session_list ---'
    $slist = Invoke-Worker 'session_list' @{} 30
    Write-Host ($slist | ConvertTo-Json -Depth 4 -Compress)

    Write-Host '--- project_save ---'
    $sv = Invoke-Worker 'project_save' @{ sessionId = $sid } 120
    Write-Host ($sv | ConvertTo-Json -Compress)

    Write-Host '--- project_close ---'
    $cl = Invoke-Worker 'project_close' @{ sessionId = $sid; save = $true } 120
    Write-Host ($cl | ConvertTo-Json -Compress)

    Write-Host 'REAL-SMOKE: OK'
}
catch {
    $failed = $true
    Write-Host "REAL-SMOKE: FAILED -> $_"
}
finally {
    try { $null = Invoke-Worker 'shutdown' @{} 10 } catch { }
    try { $sw.Close() } catch { }
    if (-not $p.WaitForExit(15000)) { try { $p.Kill($true) } catch { } }
    $stderr = ''
    try { $stderr = $errTask.Result } catch { }
    Write-Host '--- worker stderr (tail) ---'
    if ($stderr.Length -gt 2500) { Write-Host $stderr.Substring($stderr.Length - 2500) } else { Write-Host $stderr }
    if ($failed) { exit 1 }
}