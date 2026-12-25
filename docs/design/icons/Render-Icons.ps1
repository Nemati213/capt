# Without -Source: offline previews of the first round, src/Capt.App/Assets/Capt.ico stays as is.
# With -Source and -Icon: one ICO from one drawing. Sizes up to 24 use <name>-Small.xaml when it exists.
param([string]$OutputDirectory = $PSScriptRoot, [string]$Source, [string]$Icon)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework
$output = [System.IO.Directory]::CreateDirectory($OutputDirectory).FullName
$sizes = 16,20,24,32,40,48,64,96,128,256
$names = 'Рамка','Лента','Объектив','Звук','Курсор','Диалог'

function ConvertTo-PngBytes($visual, $width, $height) {
    $bounds = [Windows.Size]::new($width,$height)
    $visual.Measure($bounds)
    $visual.Arrange([Windows.Rect]::new($bounds))
    $visual.UpdateLayout()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($width,$height,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try { $encoder.Save($stream); return ,$stream.ToArray() } finally { $stream.Dispose() }
}

function Read-Drawing($file) {
    $view = [Windows.Controls.Viewbox]::new()
    $view.Child = [Windows.Markup.XamlReader]::Parse((Get-Content -LiteralPath $file -Raw))
    return $view
}

function Write-Icon($file, $path) {
    $view = Read-Drawing $file
    $smallFile = $file -replace '\.xaml$', '-Small.xaml'
    $smallView = if (Test-Path -LiteralPath $smallFile) { Read-Drawing $smallFile } else { $view }
    $images = @{}
    foreach ($s in $sizes) {
        $drawing = if ($s -le 24) { $smallView } else { $view }
        $images[$s] = ConvertTo-PngBytes $drawing $s $s
    }
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($path))
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        foreach ($s in $sizes) {
            # ICO stores 256 as zero and each directory entry takes 16 bytes.
            $writer.Write([byte]($s % 256))
            $writer.Write([byte]($s % 256))
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]32)
            $writer.Write([uint32]$images[$s].Length)
            $writer.Write([uint32]$offset)
            $offset += $images[$s].Length
        }
        foreach ($s in $sizes) { $writer.Write([byte[]]$images[$s]) }
    } finally { $writer.Dispose() }
}

if ($Source) {
    if (!$Icon) { throw 'Set -Icon to the ICO file to write' }
    $target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Icon)
    Write-Icon (Resolve-Path -LiteralPath $Source).ProviderPath $target
    "$target  $($sizes.Count) frames"
    return
}

function Add-Element($item, $x, $y) {
    [Windows.Controls.Canvas]::SetLeft($item,$x)
    [Windows.Controls.Canvas]::SetTop($item,$y)
    [void]$board.Children.Add($item)
}

$board = [Windows.Controls.Canvas]::new()
$board.Background = '#F2F5FA'
$dark = [Windows.Shapes.Rectangle]::new()
$dark.Fill = '#20242C'
$dark.Width = 1080
$dark.Height = 216
Add-Element $dark 0 216
$files = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.xaml' | Sort-Object Name)
if ($files.Count -ne $names.Count) { throw 'Expected six icon sources' }
for ($i=0; $i -lt $files.Count; $i++) {
    $file = $files[$i]
    $path = Join-Path $output ($file.BaseName + '.ico')
    Write-Icon $file.FullName $path
    $stream = [IO.File]::OpenRead($path)
    try { $decoder = [Windows.Media.Imaging.IconBitmapDecoder]::new($stream,0,[Windows.Media.Imaging.BitmapCacheOption]::OnLoad) }
    finally { $stream.Dispose() }
    $frames = @{}
    foreach ($frame in $decoder.Frames) {
        if ($frame.PixelHeight -ne $frame.PixelWidth) { throw "Invalid frame in $path" }
        $frames[$frame.PixelWidth] = $frame
    }
    foreach ($s in $sizes) { if (!$frames[$s]) { throw "Missing $s in $path" } }
    "$($file.BaseName)  $($frames.Count) frames"
    foreach ($top in 0,216) {
        $left = 180 * $i
        $label = [Windows.Controls.TextBlock]::new()
        $label.Text = "$($i+1)   $($names[$i])"
        $label.Width = 180
        $label.TextAlignment = 'Center'
        $label.FontFamily = 'Segoe UI Variable Text, Segoe UI'
        $label.FontWeight = 'SemiBold'
        $label.FontSize = 15
        $label.Foreground = if ($top) { '#F1F5FF' } else { '#182335' }
        Add-Element $label $left ($top+14)
        foreach ($s in 96,16,20,24,32) {
            $image = [Windows.Controls.Image]::new()
            $image.Width = $image.Height = $s
            $image.Source = $frames[$s]
            $centerX = @{96=90;16=36;20=66;24=100;32=140}[$s]
            $centerY = if ($s -eq 96) { 94 } else { 177 }
            Add-Element $image ($left+$centerX-$s/2) ($top+$centerY-$s/2)
        }
    }
}
[IO.File]::WriteAllBytes((Join-Path $output 'Capt-Icons.png'), (ConvertTo-PngBytes $board 1080 432))
