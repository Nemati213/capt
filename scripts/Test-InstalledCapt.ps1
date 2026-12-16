# Compare a per-user installation with the tested package without launching the UI.
[CmdletBinding()]
param(
    [string] $InstallDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Capt')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$publish = Join-Path $root 'publish'
$files = @(
    'Capt.exe'
    'models\vad\silero_vad.onnx'
    'models\whisper\ggml-small.bin'
    'models\whisper\ggml-large-v3-turbo-q5_0.bin'
)
$differences = foreach ($name in $files) {
    $expected = Join-Path $publish $name
    $installed = Join-Path $InstallDirectory $name
    if (!(Test-Path -LiteralPath $expected -PathType Leaf)) { throw "Publish the application first. Missing $expected" }
    if (!(Test-Path -LiteralPath $installed -PathType Leaf)) {
        "Missing $installed"
    }
    elseif ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $expected).Hash) {
        "Different version of $installed"
    }
}
if ($differences) { throw ($differences -join [Environment]::NewLine) }

$previous = $env:CAPT_TEST_PUBLISH_DIR
try {
    $env:CAPT_TEST_PUBLISH_DIR = (Resolve-Path -LiteralPath $InstallDirectory).Path
    $tests = Join-Path $root 'tests\Capt.App.Tests'
    & dotnet test $tests --no-build -m:1 --filter 'FullyQualifiedName~RecognitionWorkerTests'
    if ($LASTEXITCODE -ne 0) { throw "Installed worker tests failed (exit $LASTEXITCODE)." }
}
finally {
    $env:CAPT_TEST_PUBLISH_DIR = $previous
}
