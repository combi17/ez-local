# Builds a self-contained single-file EZLocal.exe for win-x64 into .\publish
# Usage: .\publish.ps1
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$running = Get-Process EZLocal -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq (Join-Path $PSScriptRoot 'publish\EZLocal.exe') }
if ($running) {
    Write-Host 'EZLocal.exe from .\publish is open. Close it first, then run this again.' -ForegroundColor Yellow
    exit 1
}

dotnet publish src/EasyModels -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o publish
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exe = Get-Item publish\EZLocal.exe
'{0}  ({1:N0} MB)' -f $exe.FullName, ($exe.Length / 1MB)
