# Full build: RecompOne recompiler -> generated code -> game executable.
# usage: powershell -ExecutionPolicy Bypass -File tools\build.ps1 [-SkipRecompile] [-Configuration Release]
param(
    [switch]$SkipRecompile,
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    if (-not $SkipRecompile) {
        dotnet build RecompOne\RecompOne.Recompiler -c Release -v q -nologo
        if ($LASTEXITCODE -ne 0) { throw "recompiler build failed" }
        & RecompOne\RecompOne.Recompiler\bin\Release\net10.0\recompone.exe config\TomorrowNeverDies.json |
            Select-String -Pattern "WARN|Error|total functions|finished"
        if ($LASTEXITCODE -ne 0) { throw "recompilation failed" }
    }
    dotnet build RecompOne.TomorrowNeverDies.csproj -c $Configuration -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw "game build failed" }
    Write-Host "built: bin\$Configuration\net10.0\tomorrowneverdies.exe"
}
finally { Pop-Location }
