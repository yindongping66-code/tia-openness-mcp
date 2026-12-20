param(
    [string]$Server,
    [string]$Worker
)
# MCP stdio 冒烟测试：对 MockWorker 跑完整链路
# 用法: pwsh -File scripts\smoke-mcp.ps1
$ErrorActionPreference = 'Stop'
if (-not $Server) {
    $cands = @('..\src\TiaMcp.Server\bin\Debug\net10.0\TiaMcp.Server.exe', '..\app\TiaMcp.Server.exe')
    $Server = $cands | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_)) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Server) { throw "Server not found, tried: $($cands -join ', ')" }
}
if (-not $Worker) {
    $cands = @('..\mock\TiaMcp.MockWorker\bin\Debug\net8.0\TiaMcp.MockWorker.exe', '..\mock\TiaMcp.MockWorker.exe')
    $Worker = $cands | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_)) } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Worker) { throw "MockWorker not found, tried: $($cands -join ', ')" }
}
$Server = [IO.Path]::GetFullPath($Server)
$Worker = [IO.Path]::GetFullPath($Worker)
if (-not (Test-Path -LiteralPath $Server)) { throw "Server not found: $Server" }
if (-not (Test-Path -LiteralPath $Worker)) { throw "Worker not found: $Worker" }

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $Server
$psi.WorkingDirectory = Split-Path $Server
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.EnvironmentVariables['TIA_MCP_WORKER'] = $Worker
$psi.EnvironmentVariables['TIA_MCP_TIMEOUT_SEC'] = '120'
$psi.EnvironmentVariables['TIA_MCP_ALLOW_MOCK'] = '1'
# 运行时在用户目录（非系统级安装），apphost 需要 DOTNET_ROOT 才能找到 .NET 10
$userDotnet = Join-Path $env:USERPROFILE '.dotnet'
if (Test-Path (Join-Path $userDotnet 'dotnet.exe')) {
    $psi.EnvironmentVariables['DOTNET_ROOT'] = $userDotnet
    $psi.EnvironmentVariables['DOTNET_ROOT_X64'] = $userDotnet
}

$p = [System.Diagnostics.Process]::Start($psi)
$utf8 = [System.Text.UTF8Encoding]::new($false)
$sw = [System.IO.StreamWriter]::new($p.StandardInput.BaseStream, $utf8); $sw.AutoFlush = $true
$sr = [System.IO.StreamReader]::new($p.StandardOutput.BaseStream, $utf8)
$errTask = $p.StandardError.ReadToEndAsync()

$script:nextId = 0
$script:pass = 0
$script:fail = 0

function Invoke-Mcp([string]$Method, $Params, [switch]$Notification) {
    $msg = @{ jsonrpc = '2.0'; method = $Method }
    if ($null -ne $Params) { $msg.params = $Params }
    if (-not $Notification) { $script:nextId++; $msg.id = $script:nextId }
    $sw.WriteLine(($msg | ConvertTo-Json -Depth 40 -Compress))
    if ($Notification) { return $null }
    while ($true) {
        $respLine = $sr.ReadLine()
        if ($null -eq $respLine) { throw "server closed stdout while waiting for '$Method'" }
        if ([string]::IsNullOrWhiteSpace($respLine)) { continue }
        $resp = $respLine | ConvertFrom-Json -Depth 80
        if ($resp.PSObject.Properties['id'] -and $resp.id -eq $script:nextId) { return $resp }
    }
}

function Call-Tool([string]$Name, [hashtable]$Arguments) {
    $resp = Invoke-Mcp 'tools/call' @{ name = $Name; arguments = $Arguments }
    if ($resp.error) { throw "tools/call $Name error: $($resp.error.message)" }
    $text = $resp.result.content[0].text
    return ($text | ConvertFrom-Json -Depth 80)
}

function Check([string]$What, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) { $script:pass++; Write-Host "[PASS] $What" }
    else { $script:fail++; Write-Host "[FAIL] $What  $Detail" }
}

try {
    # 1) initialize + initialized
    $init = Invoke-Mcp 'initialize' @{
        protocolVersion = '2025-06-18'
        capabilities    = @{}
        clientInfo      = @{ name = 'smoke-test'; version = '0.2.0-dev' }
    }
    Check 'initialize 返回 serverInfo' ($null -ne $init.result.serverInfo) ($init | ConvertTo-Json -Depth 5 -Compress)
    Invoke-Mcp 'notifications/initialized' $null -Notification | Out-Null

    # 2) tools/list
    $list = Invoke-Mcp 'tools/list' @{}
    $names = @($list.result.tools | ForEach-Object { $_.name })
    Check "tools/list 返回 29 个工具 (实际 $($names.Count))" ($names.Count -eq 29) ($names -join ', ')
    Check 'tools/list 包含 tia_generate_from_scl' ($names -contains 'tia_generate_from_scl')
    Check 'tools/list 包含 tia_list_tags / tia_list_types / tia_create_tags' (($names -contains 'tia_list_tags') -and ($names -contains 'tia_list_types') -and ($names -contains 'tia_create_tags'))

    # 3) env_check
    $env = Call-Tool 'tia_env_check' @{}
    Check 'tia_env_check ok 且为 mock' ($env.ok -eq $true -and $env.mock -eq $true) ($env | ConvertTo-Json -Compress)

    # 4) project_create
    $work = Join-Path $env:TEMP 'tiamcp_mock'
    $created = Call-Tool 'tia_project_create' @{ name = 'Demo'; directory = $work }
    $sid = $created.sessionId
    Check "tia_project_create 返回 sessionId=$sid" ($created.ok -eq $true -and $sid)

    # 5) list_blocks（初始应有 Main）
    $blocks = Call-Tool 'tia_list_blocks' @{ session_id = $sid }
    Check "tia_list_blocks 初始含 Main (count=$($blocks.count))" (@($blocks.blocks | Where-Object name -eq 'Main').Count -eq 1)

    # 5b) list_tags / list_types（工程上下文）
    $tags = Call-Tool 'tia_list_tags' @{ session_id = $sid }
    Check "tia_list_tags 返回变量表 (tagCount=$($tags.tagCount))" ($tags.tagCount -ge 1 -and @($tags.tables[0].tags).Count -ge 1) ($tags | ConvertTo-Json -Depth 6 -Compress)
    $types = Call-Tool 'tia_list_types' @{ session_id = $sid }
    Check "tia_list_types 返回 UDT 列表 (count=$($types.count))" ($types.count -ge 1 -and @($types.types).Count -ge 1) ($types | ConvertTo-Json -Depth 6 -Compress)
    $made = Call-Tool 'tia_create_tags' @{ session_id = $sid; tags_json = '[{"name":"MotorStart","type":"Bool","address":"%I1.0"}]'; table = 'AI_Tags' }
    Check 'tia_create_tags 创建变量成功' ($made.ok -eq $true -and @($made.created | Where-Object name -eq 'MotorStart').Count -eq 1) ($made | ConvertTo-Json -Depth 6 -Compress)
    $tags2 = Call-Tool 'tia_list_tags' @{ session_id = $sid }
    Check "tia_create_tags 后 list_tags 可见新变量 (tagCount=$($tags2.tagCount))" ($tags2.tagCount -ge 4)
    $made2 = Call-Tool 'tia_create_tags' @{ session_id = $sid; tags_json = '[{"name":"MotorStart","type":"Bool","address":"%I1.0"}]'; table = 'AI_Tags' }
    Check 'tia_create_tags 已存在变量跳过不覆盖' ((@($made2.existing) -contains 'MotorStart') -and @($made2.created).Count -eq 0) ($made2 | ConvertTo-Json -Depth 6 -Compress)

    # 6) generate_from_scl（含中文注释，验证 UTF-8 链路）
    $scl = @'
FUNCTION_BLOCK "FB_SmokeMotor"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      Start : Bool;   // 启动按钮
      Stop  : Bool;   // 停止按钮
   END_VAR
   VAR_OUTPUT
      Run : Bool;     // 运行输出
   END_VAR
BEGIN
   Run := Start AND NOT Stop;
END_FUNCTION_BLOCK
'@
    $gen = Call-Tool 'tia_generate_from_scl' @{ session_id = $sid; source_name = 'AI_Motor'; scl = $scl }
    Check 'tia_generate_from_scl 首次生成成功' ($gen.ok -eq $true -and @($gen.blocksNowExisting | Where-Object name -eq 'FB_SmokeMotor').Count -eq 1) ($gen | ConvertTo-Json -Depth 6 -Compress)

    # 7) 再生成一次：应被覆盖保护拦截
    $gen2 = Call-Tool 'tia_generate_from_scl' @{ session_id = $sid; source_name = 'AI_Motor2'; scl = $scl }
    Check '重复生成被拒绝且列出 conflicts' ($gen2.ok -eq $false -and ((@($gen2.conflicts) -contains 'FB_SmokeMotor') -or (@($gen2.error.details.conflicts) -contains 'FB_SmokeMotor'))) ($gen2 | ConvertTo-Json -Compress)

    # 8) overwrite=true 放行，且覆盖前有块级备份
    $gen3 = Call-Tool 'tia_generate_from_scl' @{ session_id = $sid; source_name = 'AI_Motor3'; scl = $scl; overwrite = $true }
    Check 'overwrite=true 重新生成成功' ($gen3.ok -eq $true)
    Check 'overwrite=true 返回旧块备份路径 backups' (@($gen3.backups | Where-Object name -eq 'FB_SmokeMotor').Count -eq 1 -and $gen3.backups[0].backupPath) ($gen3 | ConvertTo-Json -Depth 6 -Compress)

    # 9) 带 SYNTAX_ERROR 标记的块 → compile 应报错（闭环验证）
    $badScl = @'
FUNCTION_BLOCK "FB_Bad"
VERSION : 0.1
BEGIN
   // SYNTAX_ERROR 故意触发的模拟编译错误
   y := x AND ;
END_FUNCTION_BLOCK
'@
    $genBad = Call-Tool 'tia_generate_from_scl' @{ session_id = $sid; source_name = 'AI_Bad'; scl = $badScl }
    $comp = Call-Tool 'tia_compile' @{ session_id = $sid }
    Check "compile 捕获到错误 (state=$($comp.state), errors=$($comp.errorCount))" ($comp.state -eq 'Error' -and $comp.errorCount -ge 1) ($comp | ConvertTo-Json -Depth 6 -Compress)

    # 10) project_info
    $info = Call-Tool 'tia_project_info' @{ session_id = $sid }
    Check 'project_info 返回 PLC_1' ($info.devices[0].plc -eq 'PLC_1') ($info | ConvertTo-Json -Compress)

    # 11) export_block
    $exp = Call-Tool 'tia_export_block' @{ session_id = $sid; block_name = 'FB_SmokeMotor' }
    Check 'export_block 返回 XML' ($exp.xml -like '*FB_SmokeMotor*')

    # 12) save + close
    $saved = Call-Tool 'tia_project_save' @{ session_id = $sid }
    Check 'project_save ok' ($saved.ok -eq $true)
    $closed = Call-Tool 'tia_project_close' @{ session_id = $sid }
    Check 'project_close ok' ($closed.ok -eq $true)
}
catch {
    $script:fail++
    Write-Host "[FAIL] 异常: $_"
}
finally {
    try { $sw.Close() } catch { }
    if (-not $p.WaitForExit(5000)) { try { $p.Kill($true) } catch { } }
    $stderr = ''
    try { $stderr = $errTask.Result } catch { }
    Write-Host "--- server exit code: $($p.ExitCode) ---"
    if ($script:fail -gt 0) {
        Write-Host '--- server stderr (tail) ---'
        Write-Host ($stderr.Substring([Math]::Max(0, $stderr.Length - 1200)))
    }
    Write-Host "RESULT: pass=$($script:pass) fail=$($script:fail)"
    exit $script:fail
}
