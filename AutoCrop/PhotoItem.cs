using System.ComponentModel;
using AutoCrop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AutoCrop;

public enum PhotoState { Waiting, Ready, Review, Saved, Error }

public sealed class PhotoItem(string path) : INotifyPropertyChanged
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public CropResult? Detection { get; private set; }
    public IReadOnlyList<CropRect> Crops { get; private set; } = [];
    public PhotoState State { get; private set; }
    public string Message { get; private set; } = "Waiting to scan.";
    public bool CanEdit => Detection is { Status: not DetectionStatus.UnsupportedOrientation };
    public IReadOnlyDictionary<int, string> Outputs => _outputs;
    private readonly Dictionary<int, string> _outputs = [];

    public string Dimensions => Detection is { } result ? $"{result.Width:N0} × {result.Height:N0}" : "—";
    public string CropCount => Crops.Count == 1 ? "1 crop" : $"{Crops.Count} crops";
    public string Badge => State switch
    {
        PhotoState.Ready => "Ready",
        PhotoState.Review => "Review",
        PhotoState.Saved => "Saved",
        PhotoState.Error => "Error",
        _ => "Queued"
    };

    public Brush BadgeBackground => Resource(State switch
    {
        PhotoState.Ready or PhotoState.Saved => "PaleGreenBrush",
        PhotoState.Review or PhotoState.Error => "PaleAmberBrush",
        _ => "PaleBlueBrush"
    });

    public Brush BadgeForeground => Resource(State switch
    {
        PhotoState.Ready or PhotoState.Saved => "GreenBrush",
        PhotoState.Review or PhotoState.Error => "AmberBrush",
        _ => "MutedBrush"
    });

    public event PropertyChangedEventHandler? PropertyChanged;

    public void ApplyDetection(CropResult result)
    {
        Detection = result;
        Restore();
    }

    public void Restore()
    {
        if (Detection is not { } result) return;
        Crops = result.Crops;
        _outputs.Clear();
        SetState(result.Status switch
        {
            DetectionStatus.Detected => PhotoState.Ready,
            DetectionStatus.UnsupportedOrientation => PhotoState.Error,
            _ => PhotoState.Review
        }, result.Message);
    }

    public void Edit(int index, CropRect? bounds)
    {
        var updated = Crops.ToList();
        if (index < 0 && bounds is { } added) updated.Add(added);
        if (index >= 0 && index < updated.Count)
        {
            if (bounds is { } replacement) updated[index] = replacement;
            else updated.RemoveAt(index);
        }
        Crops = updated;
        _outputs.Clear();
        SetState(PhotoState.Review,
            Crops.Count > 0 ? "Crop boxes edited. Review them and select Mark ready." : "No crop boxes. Draw a crop if needed.");
    }

    public void Approve() => SetState(PhotoState.Ready, "Crops reviewed and ready to export.");

    public void RegisterExport(int index, string output) => _outputs[index] = output;

    public void FinishExport() => SetState(PhotoState.Saved, Crops.Count == 1 ? "1 crop exported." : $"{Crops.Count} crops exported.");

    public void FailExport(string message) => SetState(PhotoState.Ready, $"Export failed. {message}");

    public void SetError(string message) => SetState(PhotoState.Error, message);

    public void SetUnscanned() => SetState(PhotoState.Waiting, "Scan stopped. Reopen the folder to scan this image.");

    private void SetState(PhotoState state, string message)
    {
        State = state;
        Message = message;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static Brush Resource(string name) => (Brush)Application.Current.Resources[name];
}
