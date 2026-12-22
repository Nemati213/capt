# Offline WPF design study. No application startup, real screens, settings or API keys.
# Run with pwsh -STA -File .\docs\design\Render.ps1
param([string]$OutputDirectory = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework
$output = [System.IO.Directory]::CreateDirectory($OutputDirectory).FullName
$iconPath = (Resolve-Path "$PSScriptRoot/../../src/Capt.App/Assets/Capt.ico").Path
$icon = [Windows.Media.Imaging.IconBitmapDecoder]::new([Uri]$iconPath, 0, 1)
$chrome = Get-Content "$PSScriptRoot/Frame.xaml" -Raw
foreach ($theme in 'Light','Dark') {
    $palette = [xml](Get-Content "$PSScriptRoot/$theme.xaml" -Raw)
    foreach ($page in 'Snapshots','Settings') {
        $markup = $chrome.Replace('<!--palette-->', $palette.DocumentElement.InnerXml).
            Replace('<!--content-->', (Get-Content "$PSScriptRoot/$page.xaml" -Raw))
        $root = [Windows.Markup.XamlReader]::Parse($markup)
        $root.FindName('Logo').Source = $icon.Frames.Where({$_.PixelWidth -eq 32})[0]
        if ($page -eq 'Settings') {
            $root.FindName('WindowTitle').Text = 'Настройки Capt'
            $root.FindName($theme + 'Choice').IsChecked = $true
        }
        $root.Measure([Windows.Size]::new([double]::PositiveInfinity,[double]::PositiveInfinity))
        $size = $root.DesiredSize
        $root.Arrange([Windows.Rect]::new($size))
        $root.UpdateLayout()
        $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size.Width,$size.Height,96,96,[Windows.Media.PixelFormats]::Pbgra32)
        $bitmap.Render($root)
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
        $file = [IO.File]::Create((Join-Path $output "$page-$theme.png"))
        try { $encoder.Save($file) } finally { $file.Dispose() }
        "$page-$theme  $($bitmap.PixelWidth) × $($bitmap.PixelHeight)"
    }
}
