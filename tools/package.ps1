# Builds a portable, self-contained Quizzler (no .NET install needed) and zips it for sharing:
#   dist\Quizzler\            Quizzler.App.exe (+ cli\quizzler.exe, content\, Quizzler.Sandbox.exe, runtime files)
#   dist\Quizzler-win-x64.zip
# Unzip anywhere and run Quizzler.App.exe. Each Windows user gets their own progress in %LOCALAPPDATA%\Quizzler.
# Doesn't install, launch anything or touch your database.
#
#   powershell -ExecutionPolicy Bypass -File tools/package.ps1
param([string]$Output = (Join-Path (Split-Path $PSScriptRoot) 'dist'))

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$folder = Join-Path $Output 'Quizzler'
$zip = Join-Path $Output 'Quizzler-win-x64.zip'

if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }

$common = @('-c', 'Release', '--nologo', '-v', 'quiet', '-r', 'win-x64', '--self-contained', 'true')

Write-Host "Publishing app ..."
dotnet publish "$root\src\Quizzler.App" @common -o $folder
if ($LASTEXITCODE -ne 0) { throw "App publish failed." }

Write-Host "Publishing CLI ..."
dotnet publish "$root\src\Quizzler.Cli" @common -o (Join-Path $folder 'cli')
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed." }

Get-ChildItem $folder -Recurse -Filter *.pdb | Remove-Item -Force

Write-Host "Zipping ..."
Compress-Archive -Path $folder -DestinationPath $zip
$size = '{0:N0} MB' -f ((Get-Item $zip).Length / 1MB)
Write-Host "Done: $zip ($size)"
