$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.ApartmentState -ne [Threading.ApartmentState]::STA) {
    throw 'Run this build-only vector export with pwsh -STA.'
}
Add-Type -AssemblyName PresentationCore,WindowsBase
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$geometry = [Windows.Media.Geometry]::Parse('M7,1 L17,1 Q19,1 19,3 L19,21 Q19,23 17,23 L7,23 Q5,23 5,21 L5,3 Q5,1 7,1 Z M10,3 L14,3 M10,21 L14,21')
$pen = [Windows.Media.Pen]::new([Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(128,128,128)),1.5)
# A white phone face keeps the gray outline legible on dark/inactive native captions;
# the area outside the shared geometry remains transparent.
$drawing = [Windows.Media.GeometryDrawing]::new([Windows.Media.Brushes]::White,$pen,$geometry)
$drawing.Freeze()
$image = [Windows.Media.DrawingImage]::new($drawing)
$image.Freeze()
function Export-PhonePng([int]$Size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    $height = $Size * 0.84
    $width = $height * $drawing.Bounds.Width / $drawing.Bounds.Height
    $context.DrawImage($image,[Windows.Rect]::new(($Size-$width)/2,($Size-$height)/2,$width,$height))
    $context.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($Size,$Size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try { $encoder.Save($stream); return ,$stream.ToArray() }
    finally { $stream.Dispose() }
}
$png = Join-Path $repo 'AndroidRuntime\VirtualDisplay\phone-icon.png'
[IO.File]::WriteAllBytes($png, (Export-PhonePng 256))
Get-FileHash -LiteralPath $png | Format-List Path,Hash
