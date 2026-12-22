<#
.SYNOPSIS
  tia-openness-mcp 一键安装（本地 stdio MCP，供 Claude Code / Codex 等本地 agent 使用）

.DESCRIPTION
  一条命令安装：
    irm https://raw.githubusercontent.com/yindongping66-code/tia-openness-mcp/main/install.ps1 | iex

  脚本做的事（全部在本机，不需要管理员权限，幂等可重复运行）：
    1. 优先从 GitHub Release 下载预编译包 tia-openness-mcp-v0.2.0-win-x64.zip
       （Server/MockWorker 自包含发布 + 预编译 Worker，不含任何 Siemens 程序集）；
       若 Release 资产尚不可用，自动改为下载源码在本机构建
       （需要 .NET SDK，缺失时尝试用 winget 安装；Worker 引用本机博图 Openness 程序集构建）。
    2. 安装到 %LOCALAPPDATA%\tia-openness-mcp（可用环境变量 TIA_MCP_INSTALL_DIR 覆盖）。
    3. 检测本机 TIA Portal V20 / Openness 程序集与 Siemens TIA Openness 用户组
       （找不到会明确提示，但继续安装）。
    4. 生成 MCP 配置片段 mcp-config.json，并尽量自动注册：
       检测到 claude CLI 则执行 claude mcp add；检测到 Codex 配置则写入 config.toml；
       否则打印可粘贴的 mcpServers JSON。
    5. 打印验证方法。

  前提：Windows x64，交互式桌面会话，已安装 TIA Portal V20，
  当前用户在 Siemens TIA Openness 组（加组后需注销重登）。
  首次真机运行会弹「Openness 访问」确认，点【全部确定】；
  或用包内 scripts\openness-whitelist.ps1 以管理员预授权。
  脚本开源，建议先打开上面的链接查看内容再执行。

  卸载：删除 %LOCALAPPDATA%\tia-openness-mcp 目录，并从 agent 配置中删除 tia 一节
  （Claude Code: claude mcp remove tia -s user；Codex: 删除 config.toml 中 [mcp_servers.tia] 段）。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = $(if ($env:TIA_MCP_INSTALL_DIR) { $env:TIA_MCP_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'tia-openness-mcp' }),
    [string]$Version = 'v0.2.0',
    [switch]$SkipRegister
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Repo = 'yindongping66-code/tia-openness-mcp'
$AssetName = "tia-openness-mcp-$Version-win-x64.zip"
$AssetUrl = "https://github.com/$Repo/releases/download/$Version/$AssetName"
$SourceUrl = "https://codeload.github.com/$Repo/zip/refs/heads/main"
$AllowedRoots = 'C:\TIA_Projects'
$OpennessDll = 'C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20\Siemens.Engineering.dll'

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Warn2([string]$Message) { Write-Host "警告: $Message" -ForegroundColor Yellow }

function Test-TiaEnvironment {
    if (Test-Path $OpennessDll) {
        Write-Step "检测到 TIA Portal V20 Openness 程序集: $OpennessDll"
    } else {
        Write-Warn2 '未检测到 TIA Portal V20（PublicAPI\V20\Siemens.Engineering.dll 不存在）。安装会继续，但真机运行需要博图 V20；装好后无需重装本包。'
    }
    try {
        $groups = [System.Security.Principal.WindowsIdentity]::GetCurrent().Groups |
            ForEach-Object { try { $_.Translate([System.Security.Principal.NTAccount]).Value } catch { } }
        if ($groups -match 'Siemens TIA Openness') {
            Write-Step '当前用户在 Siemens TIA Openness 组。'
        } else {
            Write-Warn2 '当前用户不在 Siemens TIA Openness 组，Openness 调用会被拒绝。请以管理员把当前用户加入该组，然后注销重登。'
        }
    } catch {
        Write-Warn2 "无法检查 Siemens TIA Openness 组（$($_.Exception.Message)），请手动确认当前用户在该组。"
    }
}

function Install-FromRelease([string]$DestDir) {
    $tmp = Join-Path $env:TEMP ("tia-mcp-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    try {
        $zip = Join-Path $tmp $AssetName
        Write-Step "下载预编译包 $AssetUrl"
        Invoke-WebRequest -Uri $AssetUrl -OutFile $zip -UseBasicParsing
        Write-Step "解压到 $DestDir"
        Expand-Archive -Path $zip -DestinationPath $tmp -Force
        $src = Join-Path $tmp 'tia-openness-mcp'
        if (-not (Test-Path (Join-Path $src 'app\TiaMcp.Server.exe'))) { $src = $tmp }
        New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
        Copy-Item -Path (Join-Path $src '*') -Destination $DestDir -Recurse -Force
        return $true
    }
    catch {
        Write-Warn2 "Release 预编译包下载失败（$($_.Exception.Message)），改为源码构建。"
        return $false
    }
    finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Ensure-DotnetSdk {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnet) {
        $sdks = & dotnet --list-sdks 2>$null
        if ($sdks) { return $true }
    }
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($winget) {
        Write-Step '未检测到 .NET SDK，尝试用 winget 安装 Microsoft.DotNet.SDK.10（可能需要几分钟）'
        & winget install --id Microsoft.DotNet.SDK.10 --exact --accept-source-agreements --accept-package-agreements
        $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
        if (Get-Command dotnet -ErrorAction SilentlyContinue) {
            $sdks = & dotnet --list-sdks 2>$null
            if ($sdks) { return $true }
        }
    }
    return $false
}

function Install-FromSource([string]$DestDir) {
    if (-not (Ensure-DotnetSdk)) {
        throw '源码构建需要 .NET SDK，且自动安装失败。请到 https://dotnet.microsoft.com/download 安装 .NET 10 SDK 后重跑本脚本。'
    }
    if (-not (Test-Path $OpennessDll)) {
        throw '源码构建 Worker 需要本机博图 Openness 程序集，但未检测到 TIA Portal V20。请先安装博图 V20 后重跑。'
    }
    $tmp = Join-Path $env:TEMP ("tia-mcp-src-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    try {
        $zip = Join-Path $tmp 'source.zip'
        Write-Step "下载源码 $SourceUrl"
        Invoke-WebRequest -Uri $SourceUrl -OutFile $zip -UseBasicParsing
        Expand-Archive -Path $zip -DestinationPath $tmp -Force
        $srcRoot = Get-ChildItem -Path $tmp -Directory | Select-Object -First 1
        if (-not $srcRoot) { throw '源码包解压后未找到目录。' }
        $srcRoot = $srcRoot.FullName

        $appDir = Join-Path $DestDir 'app'
        $mockDir = Join-Path $DestDir 'mock'
        New-Item -ItemType Directory -Path $appDir -Force | Out-Null
        New-Item -ItemType Directory -Path $mockDir -Force | Out-Null

        Write-Step '构建 Server（win-x64 自包含单文件，免装运行时）'
        & dotnet publish (Join-Path $srcRoot 'src\TiaMcp.Server') -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o $appDir
        if ($LASTEXITCODE -ne 0) { throw 'Server 构建失败，见上方 dotnet 输出。' }

        Write-Step '构建 MockWorker（win-x64 自包含单文件）'
        & dotnet publish (Join-Path $srcRoot 'mock\TiaMcp.MockWorker') -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o $mockDir
        if ($LASTEXITCODE -ne 0) { throw 'MockWorker 构建失败，见上方 dotnet 输出。' }

        Write-Step "构建 Worker（引用本机博图 Openness 程序集: $OpennessDll）"
        & dotnet build (Join-Path $srcRoot 'src\TiaMcp.Worker') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Worker 构建失败，见上方 dotnet 输出。' }
        $workerOut = Join-Path $srcRoot 'src\TiaMcp.Worker\bin\Release\net48'
        Copy-Item (Join-Path $workerOut 'TiaMcp.Worker.exe') $appDir -Force
        Copy-Item (Join-Path $workerOut 'TiaMcp.Worker.exe.config') $appDir -Force -ErrorAction SilentlyContinue
        Copy-Item (Join-Path $workerOut 'Newtonsoft.Json.dll') $appDir -Force

        foreach ($d in @('docs', 'config', 'scripts')) {
            $from = Join-Path $srcRoot $d
            if (Test-Path $from) {
                Copy-Item -Path $from -Destination $DestDir -Recurse -Force
            }
        }
        Copy-Item (Join-Path $srcRoot 'README.md') $DestDir -Force -ErrorAction SilentlyContinue
    }
    finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---- 主流程 ----
Write-Step "安装目录: $InstallDir"
Test-TiaEnvironment

$ok = Install-FromRelease $InstallDir
if (-not $ok) { Install-FromSource $InstallDir }

$serverExe = Join-Path $InstallDir 'app\TiaMcp.Server.exe'
$workerExe = Join-Path $InstallDir 'app\TiaMcp.Worker.exe'
if (-not (Test-Path $serverExe)) { throw "安装后未找到 $serverExe，安装失败。" }
if (-not (Test-Path $workerExe)) { throw "安装后未找到 $workerExe，安装失败。" }

try { New-Item -ItemType Directory -Path $AllowedRoots -Force | Out-Null }
catch { Write-Warn2 "无法创建工程白名单目录 $AllowedRoots（$($_.Exception.Message)），请手动创建或改配置 TIA_MCP_ALLOWED_ROOTS。" }

$configObj = [ordered]@{
    mcpServers = [ordered]@{
        tia = [ordered]@{
            command = $serverExe
            args = @()
            env = [ordered]@{
                TIA_MCP_WORKER = $workerExe
                TIA_MCP_ALLOWED_ROOTS = $AllowedRoots
                TIA_MCP_ALLOW_MOCK = '0'
                TIA_MCP_READ_ONLY = '0'
                TIA_MCP_ALLOW_ONLINE = '0'
                TIA_MCP_ALLOW_DOWNLOAD = '0'
                TIA_MCP_ALLOW_FORCE = '0'
                TIA_MCP_TIMEOUT_SEC = '600'
            }
        }
    }
}
$configJson = $configObj | ConvertTo-Json -Depth 6
$configPath = Join-Path $InstallDir 'mcp-config.json'
Set-Content -Path $configPath -Value $configJson -Encoding UTF8
Write-Step "MCP 配置片段已写入 $configPath"

$registered = $false
if (-not $SkipRegister) {
    $claude = Get-Command claude -ErrorAction SilentlyContinue
    if ($claude) {
        Write-Step '检测到 Claude Code，注册 MCP server（user scope）'
        & claude mcp remove tia -s user 2>$null | Out-Null
        & claude mcp add tia -s user `
            -e "TIA_MCP_WORKER=$workerExe" `
            -e "TIA_MCP_ALLOWED_ROOTS=$AllowedRoots" `
            -e 'TIA_MCP_ALLOW_MOCK=0' `
            -e 'TIA_MCP_ALLOW_ONLINE=0' `
            -e 'TIA_MCP_ALLOW_DOWNLOAD=0' `
            -e 'TIA_MCP_ALLOW_FORCE=0' `
            -e 'TIA_MCP_TIMEOUT_SEC=600' `
            -- $serverExe
        if ($LASTEXITCODE -eq 0) { $registered = $true }
        else { Write-Warn2 'claude mcp add 失败，请按下方 JSON 手动配置。' }
    }
    $codexConfig = Join-Path $env:USERPROFILE '.codex\config.toml'
    if (Test-Path $codexConfig) {
        $toml = Get-Content $codexConfig -Raw
        if ($toml -notmatch '\[mcp_servers\.tia\]') {
            Write-Step '检测到 Codex 配置，写入 [mcp_servers.tia]'
            $esc = { param($s) $s -replace '\\', '\\' }
            $section = @"

[mcp_servers.tia]
command = "$(& $esc $serverExe)"
args = []

[mcp_servers.tia.env]
TIA_MCP_WORKER = "$(& $esc $workerExe)"
TIA_MCP_ALLOWED_ROOTS = "$(& $esc $AllowedRoots)"
TIA_MCP_ALLOW_MOCK = "0"
TIA_MCP_ALLOW_ONLINE = "0"
TIA_MCP_ALLOW_DOWNLOAD = "0"
TIA_MCP_ALLOW_FORCE = "0"
TIA_MCP_TIMEOUT_SEC = "600"
"@
            Add-Content -Path $codexConfig -Value $section -Encoding UTF8
            $registered = $true
        } else {
            Write-Warn2 'Codex config.toml 已有 [mcp_servers.tia]，未覆盖；如需更新请手动核对。'
        }
    }
}

Write-Host ''
Write-Host '安装完成。' -ForegroundColor Green
Write-Host "  Server : $serverExe"
Write-Host "  Worker : $workerExe"
Write-Host "  白名单 : $AllowedRoots（工程只能建/改在此目录内，可改 TIA_MCP_ALLOWED_ROOTS）"
if (-not $registered) {
    Write-Host ''
    Write-Host '未自动注册到 agent，请把下面 JSON 合并到你的 MCP 配置（Claude Code .mcp.json 等）：'
    Write-Host $configJson
}
Write-Host ''
Write-Host '验证：重启本地 agent，让它调用 tia_env_check 和 tia_capabilities，'
Write-Host '应返回 mode=real、Openness DLL 版本与白名单。'
Write-Host '首次真机 project_open/project_create 时桌面会弹「Openness 访问」确认，点【全部确定】；'
Write-Host "或以管理员运行 $InstallDir\scripts\openness-whitelist.ps1 预授权。"
Write-Host "卸载：删除 $InstallDir 目录，并从 agent 配置删除 tia 一节。"
