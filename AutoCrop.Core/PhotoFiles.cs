using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

namespace AutoCrop.Core;

public static class PhotoFiles
{
    private const BitmapPixelFormat PixelFormat = BitmapPixelFormat.Bgra8;
    private const int DetectionSize = 560;

    public static bool IsSupported(string path) => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png";

    public static async Task<CropResult> DetectAsync(string path, CancellationToken cancellationToken = default)
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        int width = (int)decoder.PixelWidth;
        int height = (int)decoder.PixelHeight;
        if (await HasUnsupportedOrientationAsync(decoder, cancellationToken))
            return new(width, height, [], DetectionStatus.UnsupportedOrientation,
                "This file uses EXIF rotation or mirroring. Save an upright copy to crop it.");
        if (width < 24 || height < 24)
            return new(width, height, [], DetectionStatus.NoBoundary, "Image is too small for automatic detection.");

        var transform = ScaleTo(decoder, DetectionSize);
        var data = await decoder.GetPixelDataAsync(PixelFormat, BitmapAlphaMode.Ignore, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return PhotoDetector.Find(data.DetachPixelData(), (int)transform.ScaledWidth, (int)transform.ScaledHeight, width, height);
    }

    public static async Task<SoftwareBitmap> LoadPreviewAsync(string path, int maxEdge, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        return await decoder.GetSoftwareBitmapAsync(PixelFormat, BitmapAlphaMode.Premultiplied, ScaleTo(decoder, maxEdge),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);
    }

    private static BitmapTransform ScaleTo(BitmapDecoder decoder, int maxEdge)
    {
        double scale = Math.Min(1, maxEdge / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        return new()
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
    }

    private static async Task<bool> HasUnsupportedOrientationAsync(BitmapDecoder decoder, CancellationToken cancellationToken)
    {
        if (decoder.OrientedPixelWidth != decoder.PixelWidth || decoder.OrientedPixelHeight != decoder.PixelHeight)
            return true;
        const string property = "System.Photo.Orientation";
        try
        {
            var properties = await decoder.BitmapProperties.GetPropertiesAsync(new[] { property }).AsTask(cancellationToken);
            return properties.TryGetValue(property, out var orientation) && Convert.ToInt32(orientation.Value) is >= 2 and <= 8;
        }
        catch (COMException ex) when ((uint)ex.HResult is 0x88982F40 or 0x88982F41 or 0x88982F81)
        {
            return false;
        }
    }
}
