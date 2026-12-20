param(
    [string]$Version = '0.2.0-dev',
    [switch]$SkipVerify
)
# 打包发布：dist\tia-openness-mcp-v<Version>-win-x64\ + 同名 zip
# 用法: pwsh -File scripts\package.ps1 [-Version 0.2.0-dev] [-SkipVerify]
$ErrorActionPreference = 'Stop'

$repo = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $repo 'dist'
$stageName = "tia-openness-mcp-v$Version-win-x64"
$stage = Join-Path $dist $stageName
$zip = Join-Path $dist ($stageName + '.zip')

# 找 dotnet（优先用户目录安装的 SDK）
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
$env:DOTNET_ROOT = Split-Path $dotnet -Parent
Write-Host "[package] dotnet = $dotnet"

if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'app') | Out-Null

# 1) Server：self-contained win-x64（目标机不需要装 .NET 10）
Write-Host '[package] publish TiaMcp.Server (self-contained win-x64)...'
& $dotnet publish (Join-Path $repo 'src\TiaMcp.Server\TiaMcp.Server.csproj') -c Release -r win-x64 --self-contained true `
    -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $stage 'app') -v m 2>&1 | Select-Object -Last 6
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish Server 失败' }
if (-not (Test-Path -LiteralPath (Join-Path $stage 'app\TiaMcp.Server.exe'))) { throw '未生成 app\TiaMcp.Server.exe' }

# 2) Worker：Release net48/x64，和 Server 放同一目录（Server 默认就会找同目录的 TiaMcp.Worker.exe）
Write-Host '[package] build TiaMcp.Worker (Release net48)...'
& $dotnet build (Join-Path $repo 'src\TiaMcp.Worker\TiaMcp.Worker.csproj') -c Release -v m 2>&1 | Select-Object -Last 4
if ($LASTEXITCODE -ne 0) { throw 'dotnet build Worker 失败' }
$workerOut = Join-Path $repo 'src\TiaMcp.Worker\bin\Release\net48'
foreach ($f in @('TiaMcp.Worker.exe', 'TiaMcp.Worker.exe.config', 'Newtonsoft.Json.dll')) {
    $src = Join-Path $workerOut $f
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $stage 'app') -Force }
    else { Write-Host "[package] WARN: worker 输出缺少 $f" }
}

# 3) MockWorker（可选，无 TIA 时协议自测用）
Write-Host '[package] build TiaMcp.MockWorker (Release net8)...'
& $dotnet build (Join-Path $repo 'mock\TiaMcp.MockWorker\TiaMcp.MockWorker.csproj') -c Release -v m 2>&1 | Select-Object -Last 4
if ($LASTEXITCODE -ne 0) { throw 'dotnet build MockWorker 失败' }
Copy-Item -Path (Join-Path $repo 'mock\TiaMcp.MockWorker\bin\Release\net8.0\*') -Destination (New-Item -ItemType Directory -Force -Path (Join-Path $stage 'mock')) -Force

# 4) 文档 / 配置 / 脚本 / README
foreach ($d in @('docs', 'config', 'tests')) {
    $dst = New-Item -ItemType Directory -Force -Path (Join-Path $stage $d)
    Copy-Item -Path (Join-Path $repo "$d\*") -Destination $dst -Force
}
$dstScripts = New-Item -ItemType Directory -Force -Path (Join-Path $stage 'scripts')
foreach ($f in @('smoke-mcp.ps1', 'real-smoke.ps1', 'real-block-test.ps1', 'openness-whitelist.ps1')) {
    Copy-Item -LiteralPath (Join-Path $repo "scripts\$f") -Destination $dstScripts -Force
}
Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $stage -Force

"tia-openness-mcp v$Version (win-x64)`nbuilt: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')" | Set-Content -LiteralPath (Join-Path $stage 'VERSION.txt') -Encoding UTF8

# 5) 打包 zip
Write-Host "[package] zip -> $zip"
Compress-Archive -Path $stage -DestinationPath $zip -CompressionLevel Optimal -Force

# 6) 自检（可选跳过）
if (-not $SkipVerify) {
    Write-Host '[package] verify: mock 冒烟（package\scripts\smoke-mcp.ps1）...'
    & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $stage 'scripts\smoke-mcp.ps1') 2>&1 | Select-Object -Last 6
    if ($LASTEXITCODE -ne 0) { throw 'package 内 smoke-mcp.ps1 验证失败' }

    Write-Host '[package] verify: 默认 Worker 发现（不设 TIA_MCP_WORKER，Server 自动拉起同目录 TiaMcp.Worker.exe 调 env_check）...'
    $serverExe = Join-Path $stage 'app\TiaMcp.Server.exe'
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $serverExe
    $psi.WorkingDirectory = Split-Path $serverExe
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    if ($psi.EnvironmentVariables.ContainsKey('TIA_MCP_WORKER')) { $psi.EnvironmentVariables.Remove('TIA_MCP_WORKER') }
    $p = [System.Diagnostics.Process]::Start($psi)
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    $sw = [System.IO.StreamWriter]::new($p.StandardInput.BaseStream, $utf8); $sw.AutoFlush = $true
    $sr = [System.IO.StreamReader]::new($p.StandardOutput.BaseStream, $utf8)
    $errTask = $p.StandardError.ReadToEndAsync()
    function Read-Resp([int]$Id) {
        while ($true) {
            $line = $sr.ReadLine()
            if ($null -eq $line) { throw 'server stdout closed' }
            if ($line.Trim().Length -eq 0) { continue }
            $r = $line | ConvertFrom-Json -Depth 60
            if ($r.PSObject.Properties['id'] -and $r.id -eq $Id) { return $r }
        }
    }
    try {
        $sw.WriteLine((@{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'pkg-verify'; version = $Version } } } | ConvertTo-Json -Depth 10 -Compress))
        $null = Read-Resp 1
        $sw.WriteLine((@{ jsonrpc = '2.0'; method = 'notifications/initialized' } | ConvertTo-Json -Compress))
        $sw.WriteLine((@{ jsonrpc = '2.0'; id = 2; method = 'tools/call'; params = @{ name = 'tia_env_check'; arguments = @{} } } | ConvertTo-Json -Depth 10 -Compress))
        $r2 = Read-Resp 2
        $envText = $r2.result.content[0].text
        $envObj = $envText | ConvertFrom-Json
        if (-not ($envObj.ok -eq $true -and $envObj.hasOpennessGroup -eq $true)) { throw "env_check 未通过: $envText" }
        Write-Host ("[package] default-worker env_check ok: opennessDllVersion={0}, user={1}" -f $envObj.opennessDllVersion, $envObj.user)
    }
    finally {
        try { $sw.Close() } catch { }
        if (-not $p.WaitForExit(5000)) { try { $p.Kill($true) } catch { } }
    }
}

# 7) 提示：发布包内 Worker 是新 exe（路径/修改时间/SHA256 都变了），首次真机运行需要一次 Openness 访问授权
$stageWorker = Join-Path $stage 'app\TiaMcp.Worker.exe'
$wlScript = Join-Path $stage 'scripts\openness-whitelist.ps1'
if ((Test-Path -LiteralPath $wlScript) -and (Test-Path -LiteralPath $stageWorker)) {
    Write-Host '[package] Openness 访问白名单检查（发布包里的 Worker）...'
    & pwsh -NoProfile -ExecutionPolicy Bypass -File $wlScript -Worker $stageWorker -Check 2>&1 | ForEach-Object { Write-Host "  $_" }
    Write-Host '  tip: 首次真机 project_open 时桌面弹「Openness 访问」→ 点【全部确定】；或管理员运行 scripts\openness-whitelist.ps1 预授权'
}

# 8) 汇总
$zipItem = Get-Item -LiteralPath $zip
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
$sizeMB = [Math]::Round($zipItem.Length / 1MB, 1)
Write-Host ''
Write-Host "[package] DONE"
Write-Host "  dir : $stage"
Write-Host "  zip : $zip ($sizeMB MB)"
Write-Host "  sha256: $hash"
