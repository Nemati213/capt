[CmdletBinding()]
param([switch] $Offline)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/Capt.App/Capt.App.csproj'
$destination = Join-Path $PSScriptRoot 'publish'
if ($Offline) {
    & (Join-Path $PSScriptRoot 'scripts/Publish-InstalledRuntime.ps1') -Project $project -Destination $destination
    return
}
$options = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:IncludeAllContentForSelfExtract=true', '-p:EnableCompressionInSingleFile=true',
    '-m:1', '-nr:false', '-p:UseSharedCompilation=false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $destination
)
& dotnet @options
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

$executable = Get-Item -LiteralPath (Join-Path $destination 'Capt.exe')
Write-Output $executable.FullName
