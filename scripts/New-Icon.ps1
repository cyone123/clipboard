$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assetDirectory = Join-Path $PSScriptRoot '..\apps\windows\Clipboard.App\Assets'
[void][IO.Directory]::CreateDirectory($assetDirectory)
$bitmap = [Drawing.Bitmap]::new(64,64)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$background = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(36,101,220))
$white = [Drawing.Pen]::new([Drawing.Color]::White,4)
$line = [Drawing.Pen]::new([Drawing.Color]::FromArgb(200,225,255),3)
$path = [Drawing.Drawing2D.GraphicsPath]::new()
foreach ($arc in @(@(2,2,24,24,180,90),@(38,2,24,24,270,90),@(38,38,24,24,0,90),@(2,38,24,24,90,90))) {
    $path.AddArc($arc[0],$arc[1],$arc[2],$arc[3],$arc[4],$arc[5])
}
$path.CloseFigure()
$graphics.FillPath($background,$path)
$graphics.DrawRectangle($white,19,18,26,32)
$graphics.FillRectangle($background,25,14,14,10)
$graphics.DrawRectangle($white,26,14,12,8)
$graphics.DrawLine($line,25,31,39,31)
$graphics.DrawLine($line,25,39,36,39)
$stream = [IO.MemoryStream]::new()
$bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
$bytes = $stream.ToArray()
$file = [IO.File]::Create((Join-Path $assetDirectory 'Clip.ico'))
$writer = [IO.BinaryWriter]::new($file)
$writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]1)
$writer.Write([byte]64);$writer.Write([byte]64);$writer.Write([byte]0);$writer.Write([byte]0)
$writer.Write([uint16]1);$writer.Write([uint16]32);$writer.Write([uint32]$bytes.Length);$writer.Write([uint32]22);$writer.Write($bytes)
$writer.Dispose();$stream.Dispose();$graphics.Dispose();$bitmap.Dispose();$background.Dispose();$white.Dispose();$line.Dispose();$path.Dispose()
