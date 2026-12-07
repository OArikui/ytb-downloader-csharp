param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$sourcePath = (Resolve-Path -LiteralPath $Source).Path
$outputPath = [IO.Path]::GetFullPath($Output)
$outputDir = Split-Path -Parent $outputPath
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @()

$icon = New-Object System.Drawing.Icon($sourcePath)
try {
    $sourceBitmap = $icon.ToBitmap()
    try {
        foreach ($size in $sizes) {
            $bitmap = New-Object System.Drawing.Bitmap(
                $size,
                $size,
                [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            try {
                $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.CompositingMode =
                        [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
                    $graphics.CompositingQuality =
                        [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                    $graphics.InterpolationMode =
                        [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.SmoothingMode =
                        [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                    $graphics.PixelOffsetMode =
                        [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                    $graphics.DrawImage(
                        $sourceBitmap,
                        (New-Object System.Drawing.Rectangle(0, 0, $size, $size)),
                        (New-Object System.Drawing.Rectangle(
                            0, 0, $sourceBitmap.Width, $sourceBitmap.Height)),
                        [System.Drawing.GraphicsUnit]::Pixel)
                }
                finally {
                    $graphics.Dispose()
                }

                $stream = New-Object IO.MemoryStream
                try {
                    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
                    $images += [pscustomobject]@{
                        Size = $size
                        Bytes = $stream.ToArray()
                    }
                }
                finally {
                    $stream.Dispose()
                }
            }
            finally {
                $bitmap.Dispose()
            }
        }
    }
    finally {
        $sourceBitmap.Dispose()
    }
}
finally {
    $icon.Dispose()
}

$tempPath = "$outputPath.tmp"
$fileStream = [IO.File]::Create($tempPath)
try {
    $writer = New-Object IO.BinaryWriter($fileStream)
    try {
        $writer.Write([uint16]0) # reserved
        $writer.Write([uint16]1) # icon type
        $writer.Write([uint16]$images.Count)

        $offset = 6 + (16 * $images.Count)
        foreach ($image in $images) {
            $dimension = if ($image.Size -eq 256) { 0 } else { $image.Size }
            $writer.Write([byte]$dimension)
            $writer.Write([byte]$dimension)
            $writer.Write([byte]0) # color count
            $writer.Write([byte]0) # reserved
            $writer.Write([uint16]1) # color planes
            $writer.Write([uint16]32) # bits per pixel
            $writer.Write([uint32]$image.Bytes.Length)
            $writer.Write([uint32]$offset)
            $offset += $image.Bytes.Length
        }
        foreach ($image in $images) {
            $writer.Write($image.Bytes)
        }
        $writer.Flush()
    }
    finally {
        $writer.Dispose()
    }
}
finally {
    $fileStream.Dispose()
}

Move-Item -LiteralPath $tempPath -Destination $outputPath -Force
Write-Output "Generated multi-size icon: $outputPath"
