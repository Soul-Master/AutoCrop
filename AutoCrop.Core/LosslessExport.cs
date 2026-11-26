using ImageMagick;

namespace AutoCrop.Core;

public sealed class LosslessExport : IDisposable
{
    private readonly MagickImage _source;
    private readonly string _name;

    public LosslessExport(string path)
    {
        if (!PhotoFiles.IsSupported(path)) throw new InvalidDataException("Only JPEG and PNG sources are supported.");
        using var file = File.OpenRead(path);
        var format = Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
            ? MagickFormat.Png : MagickFormat.Jpeg;
        _source = new MagickImage(file, ReadSettings(format));
        if (_source.Orientation is not (Orientation.Undefined or Orientation.TopLeft))
        {
            _source.Dispose();
            throw new InvalidDataException("The source image uses EXIF rotation or mirroring.");
        }
        _name = Path.GetFileNameWithoutExtension(path);
    }

    public string Save(CropRect bounds, string outputDirectory, int cropNumber, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
            || (long)bounds.X + bounds.Width > _source.Width || (long)bounds.Y + bounds.Height > _source.Height)
            throw new InvalidDataException("The crop no longer fits the source image.");

        using var crop = _source.Clone();
        crop.ResetPage();
        crop.Crop(new MagickGeometry(bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height));
        crop.ResetPage();
        bool cmyk = crop.ColorSpace == ColorSpace.CMYK;
        if (cmyk) crop.Settings.Compression = CompressionMethod.Zip;
        else
        {
            crop.Settings.SetDefine(MagickFormat.Png, "preserve-iCCP", true);
            if (_source.Depth > 8) crop.Settings.SetDefine(MagickFormat.Png, "bit-depth", 16);
        }
        var format = cmyk ? MagickFormat.Tiff : MagickFormat.Png;
        string extension = cmyk ? ".tif" : ".png";
        string signature = crop.Signature;
        var profile = crop.GetColorProfile();

        Directory.CreateDirectory(outputDirectory);
        string temporaryPath = Path.Combine(outputDirectory, $".autocrop-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                crop.Write(output, format);

            using (var input = File.OpenRead(temporaryPath))
            using (var saved = new MagickImage(input, ReadSettings(format)))
            {
                if (saved.Width != crop.Width || saved.Height != crop.Height || saved.Signature != signature
                    || (_source.Depth > 8 && saved.Depth < _source.Depth)
                    || (profile is not null && (saved.GetColorProfile() is not { } savedProfile
                        || !profile.ToByteArray().AsSpan().SequenceEqual(savedProfile.ToByteArray()))))
                    throw new InvalidDataException("The output did not preserve the original pixels and color profile.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            for (int attempt = 1; ; attempt++)
            {
                string suffix = attempt == 1 ? "" : $" ({attempt})";
                string destination = Path.Combine(outputDirectory, $"{_name}_crop_{cropNumber:00}{suffix}{extension}");
                try
                {
                    File.Move(temporaryPath, destination);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination)) { }
            }
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static MagickReadSettings ReadSettings(MagickFormat format)
    {
        var settings = new MagickReadSettings { Format = format };
        if (format == MagickFormat.Png) settings.SetDefine(MagickFormat.Png, "preserve-iCCP", true);
        return settings;
    }

    public void Dispose() => _source.Dispose();
}
