[CmdletBinding()]
param([version] $Version, [switch] $SkipIceValidation)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$publish = Join-Path $root 'publish'
$exe = Join-Path $publish 'Capt.exe'
$fileVersion = (Get-Item -LiteralPath $exe -ErrorAction Stop).VersionInfo
$publishedVersion = [version]::new($fileVersion.FileMajorPart, $fileVersion.FileMinorPart, $fileVersion.FileBuildPart)
if (!$Version) { $Version = $publishedVersion }
if ($Version -ne $publishedVersion) { throw "MSI version $Version differs from Capt.exe $publishedVersion. Publish the matching build first." }
$icon = Join-Path $root 'src\Capt.App\Assets\Capt.ico'
$models = Join-Path $publish 'models'
$source = Join-Path $root 'installer\Capt.wxs'
$destination = Join-Path $publish 'Capt-Setup.msi'
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "capt-msi-$([Guid]::NewGuid().ToString('N'))")
try {
    $object = Join-Path $work.FullName 'Capt.wixobj'
    $package = Join-Path $work.FullName 'Capt-Setup.msi'
    & candle.exe -nologo "-dCaptVersion=$Version" "-dCaptExe=$exe" "-dCaptIcon=$icon" "-dCaptModels=$models" -out $object $source
    if ($LASTEXITCODE -ne 0) { throw "WiX candle failed (exit $LASTEXITCODE)." }
    $options = @('-nologo', '-spdb')
    if ($SkipIceValidation) {
        Write-Warning 'Skipping ICE checks. Verify the MSI contents before installing.'
        $options += '-sval'
    }
    & light.exe @options -out $package $object
    if ($LASTEXITCODE -ne 0) { throw "WiX light failed (exit $LASTEXITCODE)." }
    Copy-Item -LiteralPath $package -Destination $destination -Force
    Write-Output $destination
}
finally {
    if ($work.Parent.FullName -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and
        $work.Name -like 'capt-msi-*') {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
