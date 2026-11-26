using AutoCrop.Core;
using ImageMagick;
using Xunit;

namespace AutoCrop.Tests;

public sealed class CropTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("AutoCrop.Tests-").FullName;

    [Fact]
    public async Task DetectsFourPhotosSeparatedByGutters()
    {
        using var canvas = new MagickImage(MagickColor.FromRgb(240, 238, 236), 410, 350);
        CropRect[] expected = [new(30, 25, 165, 135), new(215, 25, 165, 135),
            new(30, 190, 165, 135), new(215, 190, 165, 135)];
        var random = new Random(3741);
        foreach (var box in expected)
        {
            var data = new byte[box.Width * box.Height * 3];
            random.NextBytes(data);
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(40 + data[i] / 2);
            using var photo = new MagickImage();
            photo.ReadPixels(data, new PixelReadSettings((uint)box.Width, (uint)box.Height, StorageType.Char, PixelMapping.RGB));
            canvas.Composite(photo, box.X, box.Y, CompositeOperator.Copy);
        }
        string input = Path.Combine(_folder, "collage.png");
        canvas.Write(input);

        var result = await PhotoFiles.DetectAsync(input);

        Assert.Equal(DetectionStatus.Detected, result.Status);
        Assert.Equal(expected.Length, result.Crops.Count);
        var actual = result.Crops.OrderBy(crop => crop.Y < 100 ? 0 : 1).ThenBy(crop => crop.X).ToArray();
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.InRange(actual[i].X, expected[i].X - 2, expected[i].X + 2);
            Assert.InRange(actual[i].Y, expected[i].Y - 2, expected[i].Y + 2);
            Assert.InRange(actual[i].Right, expected[i].Right - 2, expected[i].Right + 2);
            Assert.InRange(actual[i].Bottom, expected[i].Bottom - 2, expected[i].Bottom + 2);
        }
    }

    [Fact]
    public void ExportPreservesExact16BitPixelsAndIccProfile()
    {
        const int sourceSize = 32;
        var random = new Random(214);
        var original = new ushort[sourceSize * sourceSize * 4];
        for (int i = 0; i < original.Length; i++) original[i] = (ushort)random.Next(0, 65536);
        for (int i = 3; i < original.Length; i += 28) original[i] = 0;
        using var source = new MagickImage();
        source.ReadPixels(original, new PixelReadSettings(sourceSize, sourceSize, StorageType.Quantum, PixelMapping.RGBA));
        source.Depth = 16;
        source.SetProfile(ColorProfiles.AdobeRGB1998);
        string input = Path.Combine(_folder, "precision.png");
        source.Write(input, MagickFormat.Png64);

        using var exporter = new LosslessExport(input);
        var crop = new CropRect(1, 5, 19, 21);
        string output = exporter.Save(crop, _folder, 1);
        string next = exporter.Save(crop, _folder, 1);
        using var saved = new MagickImage(output);
        using var pixels = saved.GetPixels();
        var actual = pixels.ToShortArray(PixelMapping.RGBA)!;

        Assert.NotEqual(output, next);
        Assert.Equal(16u, saved.Depth);
        Assert.Equal((uint)crop.Width, saved.Width);
        Assert.Equal((uint)crop.Height, saved.Height);
        Assert.Equal(ColorProfiles.AdobeRGB1998.ToByteArray(), saved.GetColorProfile()!.ToByteArray());
        for (int y = 0; y < crop.Height; y++)
        for (int x = 0; x < crop.Width; x++)
        for (int channel = 0; channel < 4; channel++)
            Assert.Equal(original[((y + crop.Y) * sourceSize + x + crop.X) * 4 + channel],
                actual[(y * crop.Width + x) * 4 + channel]);
    }

    [Fact]
    public async Task RejectsExifRotationEvenWhenDimensionsStayTheSame()
    {
        using var source = new MagickImage(MagickColors.IndianRed, 32, 32);
        var profile = new ExifProfile();
        profile.SetValue(ExifTag.Orientation, (ushort)3);
        source.SetProfile(profile);
        source.Orientation = Orientation.BottomRight;
        string input = Path.Combine(_folder, "rotated.jpg");
        source.Write(input);

        Assert.Equal(DetectionStatus.UnsupportedOrientation, (await PhotoFiles.DetectAsync(input)).Status);
        Assert.Throws<InvalidDataException>(() => new LosslessExport(input));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
