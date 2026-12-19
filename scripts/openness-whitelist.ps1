param(
    [string]$Worker,
    [string]$TiaVersion = '20.0',
    [switch]$Check,
    [switch]$Remove
)
# TIA Portal V20 Openness 访问白名单管理
#
# 背景：TIA Portal V20 的 Openness 带「访问保护」。外部 exe 首次调用 new TiaPortal(...) 时，
#       TIA 会在桌面弹出模态对话框「Openness 访问 (0033:000666)」→ 是 / 全部确定 / 否。
#       点【全部确定】后，TIA 把「exe 完整路径 + 文件修改时间(UTC) + 文件 SHA256(Base64)」
#       写入 HKLM\SOFTWARE\Siemens\Automation\Openness\20.0\Whitelist\<exe文件名>\Entry (n)。
#       三者任一变化（重新编译、拷贝到别的目录、替换新版本）都会再次弹窗。
#       无人点击时 new TiaPortal(...) 一直阻塞，表现为 project_open 挂起/超时。
#
# 用法：
#   pwsh -File scripts\openness-whitelist.ps1 -Check      # 只检查（普通权限；0=已授权，1=未授权）
#   pwsh -File scripts\openness-whitelist.ps1             # 管理员运行：把当前 Worker 写入白名单
#   pwsh -File scripts\openness-whitelist.ps1 -Remove     # 管理员运行：删除该路径的全部旧条目
#   -Worker 可显式指定 exe；不指定则按 发布包布局 ..\app\ → 源码布局 Release → Debug 查找
$ErrorActionPreference = 'Stop'

if (-not $Worker) {
    $cands = @('..\app\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Release\net48\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe')
    $Worker = $cands | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_)) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Worker) { throw "Worker not found, tried: $($cands -join ', ')" }
}
if (-not (Test-Path -LiteralPath $Worker)) { throw "Worker not found: $Worker" }

$fi = Get-Item -LiteralPath $Worker
$exePath = $fi.FullName
$exeName = $fi.Name
$mtime = $fi.LastWriteTimeUtc.ToString('yyyy/MM/dd HH:mm:ss.fff')
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $hash = [Convert]::ToBase64String($sha.ComputeHash([System.IO.File]::ReadAllBytes($exePath))) } finally { $sha.Dispose() }

$root = "HKLM:\SOFTWARE\Siemens\Automation\Openness\$TiaVersion\Whitelist"
$keyPath = Join-Path $root $exeName

$entries = @()
if (Test-Path -LiteralPath $keyPath) {
    foreach ($e in @(Get-ChildItem -LiteralPath $keyPath -ErrorAction SilentlyContinue)) {
        $v = Get-ItemProperty -LiteralPath $e.PSPath -ErrorAction SilentlyContinue
        $entries += [pscustomobject]@{
            Name         = $e.PSChildName
            Path         = "$($v.Path)"
            DateModified = "$($v.DateModified)"
            FileHash     = "$($v.FileHash)"
        }
    }
}
$hit = $entries | Where-Object { $_.Path -ieq $exePath -and $_.DateModified -eq $mtime -and $_.FileHash -eq $hash } | Select-Object -First 1

Write-Host "[whitelist] worker : $exePath"
Write-Host "[whitelist] mtime  : $mtime (UTC)"
Write-Host "[whitelist] sha256 : $hash (Base64)"
Write-Host "[whitelist] regkey : $keyPath"

if ($Check) {
    if ($hit) {
        Write-Host "[whitelist] OK 已授权（命中 $($hit.Name)），TIA 启动时不会再弹「Openness 访问」"
        exit 0
    }
    Write-Host '[whitelist] NOT AUTHORIZED 未授权'
    Write-Host '  首次启动 TIA 时桌面会弹出「Openness 访问 (0033:000666)」模态对话框；无人点击时 project_open 会一直挂起直到超时。'
    Write-Host '  处理：在桌面弹窗点【全部确定】（一次即记住此 exe），或以管理员运行本脚本写入白名单。'
    exit 1
}

$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = ([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if ($Remove) {
    if (-not $isAdmin) {
        Write-Host '[whitelist] ERROR 需要管理员权限才能修改 HKLM。请用「以管理员身份运行」的 PowerShell 重试。' -ForegroundColor Red
        exit 2
    }
    $stale = @($entries | Where-Object { $_.Path -ieq $exePath })
    if ($stale.Count -eq 0) { Write-Host '[whitelist] 没有该路径的白名单条目'; exit 0 }
    foreach ($s in $stale) {
        Remove-Item -LiteralPath (Join-Path $keyPath $s.Name) -Force
        Write-Host "[whitelist] removed $($s.Name) ($($s.DateModified))"
    }
    exit 0
}

if ($hit) {
    Write-Host "[whitelist] 已存在相同授权条目（$($hit.Name)），无需重复添加"
    exit 0
}

if (-not $isAdmin) {
    Write-Host '[whitelist] ERROR 需要管理员权限才能写 HKLM 白名单。' -ForegroundColor Red
    Write-Host "  请以管理员身份打开 PowerShell 后运行：pwsh -File `"$PSCommandPath`" -Worker `"$exePath`""
    Write-Host '  或者：直接启动一次真实测试，在桌面弹出的「Openness 访问」对话框点【全部确定】。'
    exit 2
}

if (-not (Test-Path -LiteralPath $keyPath)) { New-Item -Path $keyPath -Force | Out-Null }
$maxIdx = -1
foreach ($e in $entries) {
    if ($e.Name -eq 'Entry') { if ($maxIdx -lt 0) { $maxIdx = 0 } }
    elseif ($e.Name -match '^Entry \((\d+)\)$') { if ([int]$Matches[1] -gt $maxIdx) { $maxIdx = [int]$Matches[1] } }
}
$newName = if ($maxIdx -lt 0) { 'Entry' } else { "Entry ($($maxIdx + 1))" }
$newKey = Join-Path $keyPath $newName
New-Item -Path $newKey -Force | Out-Null
New-ItemProperty -LiteralPath $newKey -Name 'Path' -Value $exePath -PropertyType String -Force | Out-Null
New-ItemProperty -LiteralPath $newKey -Name 'DateModified' -Value $mtime -PropertyType String -Force | Out-Null
New-ItemProperty -LiteralPath $newKey -Name 'FileHash' -Value $hash -PropertyType String -Force | Out-Null
Write-Host "[whitelist] ADDED $newName → 已授权，下次 new TiaPortal(...) 不再弹窗"