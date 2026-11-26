namespace AutoCrop.Core;

public readonly record struct CropRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

public enum DetectionStatus { Detected, Review, NoBoundary, UnsupportedOrientation }

public sealed record CropResult(int Width, int Height, IReadOnlyList<CropRect> Crops, DetectionStatus Status, string Message);
