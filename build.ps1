<#
.SYNOPSIS
    构建并发布 GameAgent（未打包、自包含 Windows App SDK 的 x64 桌面程序）。

.DESCRIPTION
    1. 运行 GameAgent.Core 的单元测试（除非指定 -SkipTests）
    2. 以 Release 发布 GameAgent.App 到 dist\GameAgent-win-x64
    3. 用 tools\TidyPublish 整理发布目录：托管库归入 lib\、语言资源目录只保留 zh-CN / en-us、
       元数据 / 调试符号 / 工具分别归入 metadata\、symbols\、tools\
    4. 打印可执行文件路径；指定 -Run 时立即启动

.EXAMPLE
    .\build.ps1
    .\build.ps1 -SkipTests -Run
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$Run,
    [string]$OutputDir = (Join-Path $PSScriptRoot 'dist\GameAgent-win-x64')
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Require-DotNet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) {
        throw '未找到 dotnet。请先安装 .NET 8 SDK：https://dotnet.microsoft.com/download/dotnet/8.0'
    }
    $version = (& dotnet --version).Trim()
    if ([int]($version.Split('.')[0]) -lt 8) {
        throw "需要 .NET 8 或更高版本 SDK，当前为 $version。"
    }
    Write-Host "dotnet SDK $version" -ForegroundColor DarkGray
}

Require-DotNet

if (-not $SkipTests) {
    Write-Host "`n[1/4] 运行单元测试..." -ForegroundColor Cyan
    & dotnet test tests\GameAgent.Core.Tests\GameAgent.Core.Tests.csproj -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw '单元测试未通过。' }
} else {
    Write-Host "`n[1/4] 已跳过单元测试。" -ForegroundColor DarkGray
}

Write-Host "`n[2/4] 发布 GameAgent.App（win-x64，自包含）..." -ForegroundColor Cyan
if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }

& dotnet publish src\GameAgent.App\GameAgent.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:WindowsPackageType=None `
    -p:WindowsAppSDKSelfContained=true `
    -p:DebugType=none `
    -o $OutputDir `
    --nologo
if ($LASTEXITCODE -ne 0) { throw '发布失败。' }

$exe = Join-Path $OutputDir 'GameAgent.exe'
if (-not (Test-Path $exe)) { throw "发布输出中找不到 GameAgent.exe：$OutputDir" }
$pri = Join-Path $OutputDir 'GameAgent.pri'
if (-not (Test-Path $pri)) { throw "发布输出中找不到 GameAgent.pri：$OutputDir（请确认已启用 EnableMsixTooling）" }

Write-Host "`n[3/4] 整理发布目录（托管库 → lib\，精简语言资源与元数据）..." -ForegroundColor Cyan
$tidyProject = Join-Path $PSScriptRoot 'tools\TidyPublish\TidyPublish.csproj'
& dotnet run --project $tidyProject -c Release -- $OutputDir
if ($LASTEXITCODE -ne 0) { throw '整理发布目录失败。' }
$coreDll = Join-Path $OutputDir 'lib\GameAgent.Core.dll'
if (-not (Test-Path $coreDll)) { throw "发布目录整理后找不到 lib\GameAgent.Core.dll：$OutputDir" }

# 随发布目录附带 README（含用户数据位置、模型服务设置与重置说明）。
Copy-Item (Join-Path $PSScriptRoot 'README.md') (Join-Path $OutputDir 'README.md') -Force

Write-Host "`n[4/4] 完成。" -ForegroundColor Green
Write-Host "输出目录：$OutputDir"
Write-Host "可执行文件：$exe"
Write-Host "提示：如果目标游戏以管理员身份运行，请右键 GameAgent.exe → 以管理员身份运行。" -ForegroundColor Yellow

if ($Run) {
    Start-Process -FilePath $exe
}
