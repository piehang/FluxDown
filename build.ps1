<#
.SYNOPSIS
    One-click build script for FluxDown v2.1.0 using built-in Windows .NET Framework 4.8 MSBuild.
    Requires ZERO external SDKs or installers (no Visual Studio, no Inno Setup, no Node.js).
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$msbuild = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe'

if (-not (Test-Path $msbuild)) {
    throw "MSBuild not found at $msbuild (.NET Framework 4.8 required)."
}

Write-Host '[1/5] Building FluxDown.exe (Desktop GUI + Bridge + MCP)...' -ForegroundColor Cyan
& $msbuild "$root\src\FluxDown\FluxDown.csproj" /p:Configuration=Release /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'FluxDown build failed.' }

Write-Host '[2/5] Building flux.exe (Console CLI companion)...' -ForegroundColor Cyan
& $msbuild "$root\src\FluxCli\FluxCli.csproj" /p:Configuration=Release /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'FluxCli build failed.' }

Write-Host '[3/5] Building Uninstall.exe...' -ForegroundColor Cyan
& $msbuild "$root\src\Uninstaller\Uninstaller.csproj" /p:Configuration=Release /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'Uninstaller build failed.' }

Write-Host '[4/5] Packaging Payload.zip...' -ForegroundColor Cyan
$stage = Join-Path $env:TEMP ('fluxdown_stage_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path "$stage\BrowserExtension" -Force | Out-Null
New-Item -ItemType Directory -Path "$stage\AgentSkill" -Force | Out-Null
try {
    Copy-Item "$root\src\FluxDown\bin\Release\FluxDown.exe" "$stage\FluxDown.exe" -Force
    Copy-Item "$root\src\FluxCli\bin\Release\flux.exe" "$stage\flux.exe" -Force
    Copy-Item "$root\src\Uninstaller\bin\Release\Uninstall.exe" "$stage\Uninstall.exe" -Force
    Copy-Item "$root\src\BrowserExtension\*" "$stage\BrowserExtension" -Recurse -Force
    Copy-Item "$root\src\AgentSkill\SKILL.md" "$stage\AgentSkill\SKILL.md" -Force

    $zipPath = "$root\src\Installer\Payload.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
} finally {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
}

Write-Host '[5/5] Building FluxDown_Setup_v2.1.0.exe...' -ForegroundColor Cyan
& $msbuild "$root\src\Installer\Installer.csproj" /p:Configuration=Release /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }

Copy-Item "$root\src\FluxDown\bin\Release\FluxDown.exe" "$root\FluxDown.exe" -Force
Copy-Item "$root\src\FluxCli\bin\Release\flux.exe" "$root\flux.exe" -Force
Copy-Item "$root\src\Installer\bin\Release\FluxDown_Setup_v2.1.0.exe" "$root\FluxDown_Setup_v2.1.0.exe" -Force
Copy-Item "$root\src\BrowserExtension\*" "$root\BrowserExtension" -Recurse -Force

Write-Host ''
Write-Host 'Build complete:' -ForegroundColor Green
Get-Item "$root\FluxDown.exe", "$root\flux.exe", "$root\FluxDown_Setup_v2.1.0.exe" |
    Select-Object Name, @{N='KB';E={[math]::Round($_.Length / 1KB, 1)}} | Format-Table -AutoSize
