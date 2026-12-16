#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Project,
    [Parameter(Mandatory)][string] $Destination
)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet -CommandType Application).Source
$root = Split-Path $dotnet
$desktop = 'Microsoft.WindowsDesktop.App'
$core = 'Microsoft.NETCore.App'
$sdk = Get-ChildItem (Join-Path $root 'sdk') -Directory -Filter '8.0.*' |
    Where-Object Name -Match '^8\.0\.\d+$' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$runtime = Get-ChildItem (Join-Path $root "shared/$desktop") -Directory -Filter '8.0.*' |
    Where-Object { $_.Name -match '^8\.0\.\d+$' -and
        (Test-Path (Join-Path $root "shared/$core/$($_.Name)")) -and
        (Test-Path (Join-Path $root "packs/$core.Host.win-x64/$($_.Name)/runtimes/win-x64/native/singlefilehost.exe")) } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (!$sdk -or !$runtime -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Offline publishing needs the x64 .NET 8 SDK and matching Core, Desktop and win-x64 host packs.'
}
$version = $runtime.Name
$null = [Reflection.Assembly]::LoadFrom((Join-Path $sdk.FullName 'Microsoft.NET.HostModel.dll'))
$work = [IO.Directory]::CreateTempSubdirectory('capt-publish-').FullName
try {
    $app = Join-Path $work 'app'
    $output = Join-Path $work 'bundle'
    $feed = Join-Path $work 'empty-feed'
    New-Item -ItemType Directory -Path $output,$feed | Out-Null
    & $dotnet publish $Project -c Release -r win-x64 --self-contained false -o $app --source $feed -p:NuGetAudit=false -m:1 -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "Release build failed (exit $LASTEXITCODE)." }

    $template = Join-Path $root "packs/$core.Host.win-x64/$version/runtimes/win-x64/native/singlefilehost.exe"
    $hostPath = Join-Path $work 'Capt.exe'
    [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
        $template, $hostPath, 'Capt.dll', $true, (Join-Path $app 'Capt.dll'), $false)
    $files = [ordered]@{ 'Capt.exe' = $hostPath; 'Capt.dll' = (Join-Path $app 'Capt.dll');
                         'Capt.Core.dll' = (Join-Path $app 'Capt.Core.dll') }
    $deps = Get-Content (Join-Path $app 'Capt.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $config = Get-Content (Join-Path $app 'Capt.runtimeconfig.json') -Raw | ConvertFrom-Json -AsHashtable
    $target = $deps.targets[$deps.runtimeTarget.name]
    $rid = $deps.runtimeTarget.name
    $deps.runtimeTarget.name = $rid
    $deps.targets = [ordered]@{ $rid = $target }
    $appEntry = $target.Keys | Where-Object { $_ -like 'Capt/*' } | Select-Object -First 1
    $frameworks = $config.runtimeOptions.frameworks
    $config.runtimeOptions.Remove('frameworks')
    $config.runtimeOptions.includedFrameworks = $frameworks
    $coreAssets = $null

    # Keep package assemblies (including newer versions of framework assemblies) and the
    # two Windows Whisper backends in the same layout as a regular framework-dependent publish.
    $appAssets = @{}
    foreach ($asset in Get-ChildItem $app -Filter '*.dll' -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($app, $asset.FullName)
        if ($relative.StartsWith('runtimes\') -and $relative -notmatch '\\win-x64\\') { continue }
        $files[$relative] = $asset.FullName
        $appAssets[$relative] = $true
    }

    foreach ($framework in $frameworks) {
        $framework.version = $version
        $base = Join-Path $root "shared/$($framework.name)/$version"
        $installed = Get-Content (Join-Path $base "$($framework.name).deps.json") -Raw | ConvertFrom-Json -AsHashtable
        foreach ($package in $installed.targets[$rid].Keys) {
            $assets = $installed.targets[$rid][$package]
            foreach ($kind in $assets.Keys) {
                foreach ($name in @($assets[$kind].Keys)) {
                    if ($appAssets.ContainsKey($name)) { $assets[$kind].Remove($name); continue }
                    # Desktop supplies the full WindowsBase, System.Drawing and VisualBasic facades.
                    if ($files.Contains($name) -and $coreAssets) { $coreAssets[$kind].Remove($name) }
                    $files[$name] = Join-Path $base $name
                }
            }
            if ($framework.name -eq $core) { $coreAssets = $assets }
            $target[$package] = $assets
            $deps.libraries[$package] = $installed.libraries[$package]
            $target[$appEntry].dependencies[($package -split '/')[0]] = $version
        }
    }

    foreach ($entry in @{ 'Capt.deps.json' = $deps; 'Capt.runtimeconfig.json' = $config }.GetEnumerator()) {
        $files[$entry.Key] = Join-Path $work $entry.Key
        [IO.File]::WriteAllText($files[$entry.Key], ($entry.Value | ConvertTo-Json -Depth 32))
    }
    foreach ($notice in 'LICENSE.txt','ThirdPartyNotices.txt') { $files[$notice] = Join-Path $root $notice }
    $specs = [Collections.Generic.List[Microsoft.NET.HostModel.Bundle.FileSpec]]::new()
    foreach ($entry in $files.GetEnumerator()) {
        $specs.Add([Microsoft.NET.HostModel.Bundle.FileSpec]::new($entry.Value, $entry.Key.Replace('/', '\')))
    }
    $options = [Microsoft.NET.HostModel.Bundle.BundleOptions]::BundleAllContent -bor
               [Microsoft.NET.HostModel.Bundle.BundleOptions]::EnableCompression
    $bundler = [Microsoft.NET.HostModel.Bundle.Bundler]::new('Capt.exe', $output, $options,
        [Runtime.InteropServices.OSPlatform]::Windows, [Runtime.InteropServices.Architecture]::X64,
        [version]'8.0', $false, 'Capt', $false)
    $packed = $bundler.GenerateBundle($specs)
    [long]$offset = 0
    if (![Microsoft.NET.HostModel.AppHost.HostWriter]::IsBundle($packed, [ref]$offset)) { throw 'Invalid .NET bundle.' }
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $exe = Join-Path $Destination 'Capt.exe'
    # Keep model weights outside the bundle, just like the normal SDK publish.
    Copy-Item -LiteralPath (Join-Path $app 'models') -Destination $Destination -Recurse -Force
    Copy-Item -LiteralPath $packed -Destination $exe -Force
    Write-Output $exe
}
finally {
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if ((Split-Path $work) -eq $parent -and (Split-Path $work -Leaf) -like 'capt-publish-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
