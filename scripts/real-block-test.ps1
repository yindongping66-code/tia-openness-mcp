param(
    [string]$Worker,
    [string]$ProjectPath
)
# 真实 V20 块级测试：project_open(沙箱副本) → list_blocks → list_tags/list_types → create_tags
#   → generate_from_scl(好块/覆盖备份/坏块) → compile → close(save=false)
# 源工程不会被修改（只操作沙箱副本）。
# 用法: pwsh -File scripts\real-block-test.ps1 [-ProjectPath <某个 .ap20 工程>]
#      不传 -ProjectPath 时，自动在 %USERPROFILE%\Documents\Automation 下找第一个 .ap20。
$ErrorActionPreference = 'Stop'
if (-not $Worker) {
    $cands = @('..\app\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Release\net48\TiaMcp.Worker.exe', '..\src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe')
    $Worker = $cands | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_)) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Worker) { throw "Worker not found, tried: $($cands -join ', ')" }
}
$Worker = [IO.Path]::GetFullPath($Worker)
if (-not $ProjectPath) {
    $autoDir = Join-Path $env:USERPROFILE 'Documents\Automation'
    $hit = Get-ChildItem -Path $autoDir -Filter '*.ap20' -Recurse -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $hit) { throw "未找到测试工程：请用 -ProjectPath 指定一个 .ap20 工程（脚本只操作它的沙箱副本，不会改源工程）" }
    $ProjectPath = $hit.FullName
    Write-Host "[test] auto project: $ProjectPath"
}
if (-not (Test-Path -LiteralPath $ProjectPath)) { throw "Project not found: $ProjectPath" }

# 预检：TIA V20 Openness 白名单（未授权时首次启动 TIA 会在桌面弹「Openness 访问」模态窗，无人点击就表现为 project_open 超时）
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
    if ($whit) { Write-Host "[whitelist] Worker 已授权（Openness 白名单命中）" }
    else {
        Write-Host "[whitelist] WARN: 该 Worker 未在 TIA V20 Openness 白名单中：$($wfi.FullName)"
        Write-Host "  首次启动 TIA 时桌面会弹出「Openness 访问 (0033:000666)」对话框，请点击【全部确定】授权（一次即永久记住此 exe）"
        Write-Host "  无人值守可先以管理员运行：pwsh -File scripts\openness-whitelist.ps1 -Worker `"$($wfi.FullName)`""
    }
} catch { Write-Host "[whitelist] pre-check skipped: $_" }

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $Worker
$psi.WorkingDirectory = Split-Path $Worker
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$p = [System.Diagnostics.Process]::Start($psi)
$utf8 = [System.Text.UTF8Encoding]::new($false)
$sw = [System.IO.StreamWriter]::new($p.StandardInput.BaseStream, $utf8); $sw.AutoFlush = $true
$sr = [System.IO.StreamReader]::new($p.StandardOutput.BaseStream, $utf8)
$errTask = $p.StandardError.ReadToEndAsync()
$script:id = 0

function Invoke-Worker([string]$Method, [hashtable]$Params = @{}, [int]$TimeoutSec = 120) {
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
    Write-Host ((Invoke-Worker 'env_check' @{} 30) | ConvertTo-Json -Compress)

    Write-Host '--- project_open (copy to sandbox) ---'
    $t = [System.Diagnostics.Stopwatch]::StartNew(); $t.Start()
    $opened = Invoke-Worker 'project_open' @{ path = $ProjectPath } 280
    Write-Host ("project_open ok in {0:N1}s" -f $t.Elapsed.TotalSeconds)
    Write-Host ($opened | ConvertTo-Json -Compress)
    $sid = $opened.sessionId

    Write-Host '--- project_info ---'
    $info = Invoke-Worker 'project_info' @{ sessionId = $sid } 60
    Write-Host ($info | ConvertTo-Json -Depth 6 -Compress)

    Write-Host '--- list_blocks ---'
    $blocks = Invoke-Worker 'list_blocks' @{ sessionId = $sid } 60
    Write-Host ("blocks count = $($blocks.count)")
    $blocks.blocks | Select-Object -First 12 | ForEach-Object { Write-Host ("  {0}  [{1}] #{2}  {3}" -f $_.name, $_.language, $_.number, $_.group) }

    Write-Host '--- list_tags / list_types ---'
    $tags = Invoke-Worker 'list_tags' @{ sessionId = $sid } 60
    Write-Host ("tag tables={0} tags={1}" -f $tags.tableCount, $tags.tagCount)
    if ($tags.tableCount -ge 1) {
        $tags.tables | Select-Object -First 3 | ForEach-Object { Write-Host ("  table [{0}] {1} tags={2}" -f $_.group, $_.name, $_.tagCount) }
    }
    $types = Invoke-Worker 'list_types' @{ sessionId = $sid } 60
    Write-Host ("types count = {0}" -f $types.count)
    if ($types.count -gt 0) { $types.types | Select-Object -First 6 | ForEach-Object { Write-Host ("  {0} (ns={1}, group={2})" -f $_.name, $_.namespace, $_.group) } }

    Write-Host '--- create_tags (AI_Probe_Tags: 2 个变量) → list_tags 复核 ---'
    $madeTags = Invoke-Worker 'create_tags' @{ sessionId = $sid; table = 'AI_Probe_Tags'; tags = @(
            @{ name = 'ProbeStart'; type = 'Bool'; address = '%I10.0' },
            @{ name = 'ProbeRun'; type = 'Bool'; address = '%Q10.0' }
        ) } 60
    Write-Host ($madeTags | ConvertTo-Json -Depth 6 -Compress)
    if (-not $madeTags.ok -or @($madeTags.created).Count -ne 2) { throw "create_tags 未创建 2 个变量" }
    $madeAgain = Invoke-Worker 'create_tags' @{ sessionId = $sid; table = 'AI_Probe_Tags'; tags = @(@{ name = 'ProbeStart'; type = 'Bool'; address = '%I10.0' }) } 60
    if (@($madeAgain.existing).Count -ne 1 -or @($madeAgain.created).Count -ne 0) { throw "create_tags 重复创建未被跳过" }
    $tags2 = Invoke-Worker 'list_tags' @{ sessionId = $sid } 60
    Write-Host ("after create: tag tables={0} tags={1}" -f $tags2.tableCount, $tags2.tagCount)
    $probeTable = @($tags2.tables | Where-Object name -eq 'AI_Probe_Tags')
    if ($probeTable.Count -ne 1 -or @($probeTable[0].tags).Count -ne 2) { throw "list_tags 未看到 AI_Probe_Tags 的 2 个变量" }
    $probeTable[0].tags | ForEach-Object { Write-Host ("  {0} : {1} @ {2}" -f $_.name, $_.type, $_.address) }

    Write-Host '--- generate_from_scl (good FB) ---'
    $goodScl = @'
FUNCTION_BLOCK "FB_McpProbe"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      Start : Bool;   // 启动
      Stop  : Bool;   // 停止
   END_VAR
   VAR_OUTPUT
      Running : Bool; // 运行
   END_VAR
BEGIN
   Running := Start AND NOT Stop;
END_FUNCTION_BLOCK
'@
    $gen = Invoke-Worker 'generate_from_scl' @{ sessionId = $sid; sourceName = 'AI_Probe_Good'; scl = $goodScl } 180
    Write-Host ($gen | ConvertTo-Json -Depth 6 -Compress)
    if (-not $gen.ok) { throw "generate_from_scl(good) 返回 ok=false" }

    Write-Host '--- compile block FB_McpProbe ---'
    $compOk = Invoke-Worker 'compile' @{ sessionId = $sid; blockName = 'FB_McpProbe' } 180
    Write-Host ($compOk | ConvertTo-Json -Depth 6 -Compress)

    Write-Host '--- overwrite=true 覆盖 FB_McpProbe（应先备份旧块 XML）---'
    $genOver = Invoke-Worker 'generate_from_scl' @{ sessionId = $sid; sourceName = 'AI_Probe_Good2'; scl = $goodScl; overwrite = $true } 180
    Write-Host ($genOver | ConvertTo-Json -Depth 6 -Compress)
    if (-not $genOver.ok) { throw "overwrite generate 返回 ok=false" }
    $bk = @($genOver.backups | Where-Object name -eq 'FB_McpProbe')
    if ($bk.Count -lt 1) { throw "overwrite 未返回 FB_McpProbe 的备份路径" }
    $bkPath = $bk[0].backupPath
    if (-not (Test-Path -LiteralPath $bkPath)) { throw "备份文件不存在: $bkPath" }
    $bkLen = (Get-Item -LiteralPath $bkPath).Length
    Write-Host ("backup ok: {0} ({1} bytes)" -f $bkPath, $bkLen)
    if ($bkLen -lt 200) { throw "备份文件过小，疑似空导出: $bkPath" }

    Write-Host '--- compile block FB_McpProbe (after overwrite) ---'
    $compOk2 = Invoke-Worker 'compile' @{ sessionId = $sid; blockName = 'FB_McpProbe' } 180
    Write-Host ($compOk2 | ConvertTo-Json -Depth 6 -Compress)
    if ($compOk2.state -ne 'Success') { throw "覆盖后编译未成功: $($compOk2.state)" }

    Write-Host '--- generate_from_scl (bad FB, 故意语法错误) ---'
    $badScl = @'
FUNCTION_BLOCK "FB_McpBad"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      Start : Bool;
   END_VAR
   VAR_OUTPUT
      Running : Bool;
   END_VAR
BEGIN
   Running := Start AND ;
END_FUNCTION_BLOCK
'@
    $genBad = Invoke-Worker 'generate_from_scl' @{ sessionId = $sid; sourceName = 'AI_Probe_Bad'; scl = $badScl } 180
    Write-Host ($genBad | ConvertTo-Json -Depth 6 -Compress)

    Write-Host '--- compile block FB_McpBad ---'
    $compBad = Invoke-Worker 'compile' @{ sessionId = $sid; blockName = 'FB_McpBad' } 180
    Write-Host ($compBad | ConvertTo-Json -Depth 6 -Compress)

    Write-Host '--- project_close (save=false, 丢弃副本修改) ---'
    $cl = Invoke-Worker 'project_close' @{ sessionId = $sid; save = $false } 120
    Write-Host ($cl | ConvertTo-Json -Compress)

    Write-Host 'REAL-BLOCK-TEST: OK'
}
catch {
    $failed = $true
    Write-Host "REAL-BLOCK-TEST: FAILED -> $_"
}
finally {
    try { $null = Invoke-Worker 'shutdown' @{} 10 } catch { }
    try { $sw.Close() } catch { }
    if (-not $p.WaitForExit(15000)) { try { $p.Kill($true) } catch { } }
    $stderr = ''
    try { $stderr = $errTask.Result } catch { }
    Write-Host '--- worker stderr (tail) ---'
    if ($stderr.Length -gt 3000) { Write-Host $stderr.Substring($stderr.Length - 3000) } else { Write-Host $stderr }
    if ($failed) { exit 1 }
}