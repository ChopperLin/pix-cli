# Compare decoded pixtool PNG samples. This command never opens a capture.
param(
    [Parameter(Mandatory)][string]$Left,
    [Parameter(Mandatory)][string]$Right
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore

function Read-PixPng([string]$File) {
    $stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $File).Path)
    try {
        $image = [Windows.Media.Imaging.PngBitmapDecoder]::new($stream,
            [Windows.Media.Imaging.BitmapCreateOptions]::PreservePixelFormat,
            [Windows.Media.Imaging.BitmapCacheOption]::OnLoad).Frames[0]
        $format = $image.Format.ToString()
        if ($format -notin 'Bgra32','Rgba64','Gray16','Gray8','Rgb24','Bgr24','Rgb48') {
            throw "Unsupported PNG sample format $format"
        }
        $bytesPerPixel = [int]($image.Format.BitsPerPixel / 8)
        $stride = $image.PixelWidth * $bytesPerPixel
        $bytes = [byte[]]::new($stride * $image.PixelHeight)
        $image.CopyPixels($bytes, $stride, 0)
        return @{ Width=$image.PixelWidth; Height=$image.PixelHeight; Format=$format; BytesPerPixel=$bytesPerPixel; Bytes=$bytes }
    } finally { $stream.Dispose() }
}

$a = Read-PixPng $Left
$b = Read-PixPng $Right
$result = [ordered]@{
    comparable = $a.Width -eq $b.Width -and $a.Height -eq $b.Height -and $a.Format -eq $b.Format
    left = @{width=$a.Width; height=$a.Height; format=$a.Format}
    right = @{width=$b.Width; height=$b.Height; format=$b.Format}
    equal = $false; changedPixels = $null; totalPixels = $null; boundsInclusive = $null
}
if ($result.comparable) {
    if (!('PixCliValidation.PixelComparison' -as [type])) {
        Add-Type -Namespace PixCliValidation -Name PixelComparison -MemberDefinition @'
public static int Count(byte[] a, byte[] b, int width, int bytesPerPixel, out int[] bounds)
{
    int changed = 0, xMin = width, yMin = int.MaxValue, xMax = -1, yMax = -1;
    for (int offset = 0; offset < a.Length; offset += bytesPerPixel)
    {
        for (int c = 0; c < bytesPerPixel; c++)
        {
            if (a[offset + c] == b[offset + c]) continue;
            int pixel = offset / bytesPerPixel, x = pixel % width, y = pixel / width;
            xMin = Math.Min(xMin, x); yMin = Math.Min(yMin, y);
            xMax = Math.Max(xMax, x); yMax = y;
            changed++;
            break;
        }
    }
    bounds = changed == 0 ? null : new int[] { xMin, yMin, xMax, yMax };
    return changed;
}
'@
    }
    [int[]]$bounds = $null
    $result.changedPixels = [PixCliValidation.PixelComparison]::Count($a.Bytes,$b.Bytes,$a.Width,$a.BytesPerPixel,[ref]$bounds)
    $result.totalPixels = $a.Width * $a.Height
    $result.equal = $result.changedPixels -eq 0
    $result.boundsInclusive = $bounds
}
[pscustomobject]$result
