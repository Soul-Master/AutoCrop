using System.ComponentModel;
using AutoCrop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace AutoCrop;

public sealed class CropPreview : Grid
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(nameof(Item), typeof(PhotoItem),
        typeof(CropPreview), new PropertyMetadata(null, (sender, _) => ((CropPreview)sender).BindItem()));

    private static readonly SemaphoreSlim PreviewSlots = new(4);
    private readonly Canvas _canvas = new();
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly Canvas _overlay = new() { IsHitTestVisible = false };
    private readonly TextBlock _placeholder = new()
    {
        Text = "Loading…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 222, 247)), FontSize = 12
    };
    private static readonly Brush Dim = new SolidColorBrush(Color.FromArgb(124, 5, 11, 25));
    private static readonly Brush Outline = new SolidColorBrush(Color.FromArgb(255, 112, 226, 170));
    private static readonly Brush FocusOutline = new SolidColorBrush(Color.FromArgb(255, 139, 205, 255));
    private static readonly Brush ShadowOutline = new SolidColorBrush(Color.FromArgb(200, 13, 28, 43));
    private PhotoItem? _boundItem;
    private CancellationTokenSource? _loading;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _selected = -1;
    private bool _showCrop;
    private bool _drawing;
    private Point? _origin;
    private Rect _draft;
    private Rect _photoArea;

    public CropPreview()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _canvas.Children.Add(_image);
        _canvas.Children.Add(_overlay);
        Children.Add(_canvas);
        Children.Add(_placeholder);
        Loaded += (_, _) => BindItem();
        Unloaded += (_, _) => DetachItem();
        SizeChanged += (_, _) => Draw();
        PointerPressed += StartPointer;
        PointerMoved += MovePointer;
        PointerReleased += EndPointer;
        PointerCanceled += (_, _) => ClearDraft();
        PointerCaptureLost += (_, _) => ClearDraft();
    }

    public PhotoItem? Item { get => (PhotoItem?)GetValue(ItemProperty); set => SetValue(ItemProperty, value); }
    public bool IsInspector { get; set; }
    public event Action<CropRect>? CropDrawn;

    public void Show(int selected, bool cropped)
    {
        _selected = selected;
        _showCrop = cropped;
        Draw();
    }

    public void SetDrawing(bool enabled)
    {
        _drawing = enabled;
        if (!enabled) ClearDraft();
    }

    private void BindItem()
    {
        if (!IsLoaded || ReferenceEquals(_boundItem, Item)) return;
        DetachItem();
        _boundItem = Item;
        if (_boundItem is null) return;
        _boundItem.PropertyChanged += OnItemUpdated;
        _placeholder.Text = "Loading…";
        _placeholder.Visibility = Visibility.Visible;
        var source = new CancellationTokenSource();
        _loading = source;
        _ = LoadAsync(_boundItem.Path, source);
    }

    private void DetachItem()
    {
        _loading?.Cancel();
        _loading = null;
        if (_boundItem is not null) _boundItem.PropertyChanged -= OnItemUpdated;
        _boundItem = null;
        _image.Source = null;
        _overlay.Children.Clear();
        ClearDraft();
    }

    private async Task LoadAsync(string path, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            await PreviewSlots.WaitAsync(token);
            try
            {
                int maxEdge = IsInspector ? 960 : 256;
                using var bitmap = await Task.Run(() => PhotoFiles.LoadPreviewAsync(path, maxEdge, token), token);
                token.ThrowIfCancellationRequested();
                var preview = new SoftwareBitmapSource();
                await preview.SetBitmapAsync(bitmap);
                token.ThrowIfCancellationRequested();
                _pixelWidth = bitmap.PixelWidth;
                _pixelHeight = bitmap.PixelHeight;
                _image.Source = preview;
                _placeholder.Visibility = Visibility.Collapsed;
                Draw();
            }
            finally { PreviewSlots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception) { _placeholder.Text = "Preview unavailable"; }
        finally
        {
            if (ReferenceEquals(_loading, source)) _loading = null;
            source.Dispose();
        }
    }

    private void OnItemUpdated(object? sender, PropertyChangedEventArgs args) => Draw();

    private void Draw()
    {
        _overlay.Children.Clear();
        if (_boundItem is null || _image.Source is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        int width = _boundItem.Detection?.Width ?? _pixelWidth;
        int height = _boundItem.Detection?.Height ?? _pixelHeight;
        var crops = _boundItem.Crops;
        bool cropped = _showCrop && _selected >= 0 && _selected < crops.Count;
        CropRect sample = cropped ? crops[_selected] : new(0, 0, width, height);
        double scale = Math.Min(ActualWidth / sample.Width, ActualHeight / sample.Height);
        double left = (ActualWidth - sample.Width * scale) / 2;
        double top = (ActualHeight - sample.Height * scale) / 2;
        _photoArea = new(left, top, sample.Width * scale, sample.Height * scale);
        _canvas.Clip = new RectangleGeometry { Rect = _photoArea };
        _image.Width = width * scale;
        _image.Height = height * scale;
        Canvas.SetLeft(_image, left - sample.X * scale);
        Canvas.SetTop(_image, top - sample.Y * scale);
        if (cropped) return;

        for (int i = 0; i < crops.Count; i++)
        {
            var crop = crops[i];
            var frame = new Rect(left + crop.X * scale, top + crop.Y * scale, crop.Width * scale, crop.Height * scale);
            if (crops.Count == 1)
            {
                AddShape(new(left, top, _photoArea.Width, crop.Y * scale), Dim);
                AddShape(new(left, frame.Bottom, _photoArea.Width, (height - crop.Bottom) * scale), Dim);
                AddShape(new(left, frame.Top, crop.X * scale, frame.Height), Dim);
                AddShape(new(frame.Right, frame.Top, (width - crop.Right) * scale, frame.Height), Dim);
            }
            AddShape(frame, null, ShadowOutline, 3.5);
            AddShape(frame, null, IsInspector && i == _selected ? FocusOutline : Outline, 1.6);
        }
        if (_origin is not null) AddShape(_draft, null, FocusOutline, 2);
    }

    private void AddShape(Rect bounds, Brush? fill, Brush? stroke = null, double thickness = 0)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var rectangle = new Rectangle
        {
            Width = bounds.Width, Height = bounds.Height, Fill = fill, Stroke = stroke, StrokeThickness = thickness
        };
        Canvas.SetLeft(rectangle, bounds.X);
        Canvas.SetTop(rectangle, bounds.Y);
        _overlay.Children.Add(rectangle);
    }

    private void StartPointer(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(this);
        if (!_drawing || _showCrop || _image.Source is null || !pointer.Properties.IsLeftButtonPressed
            || !_photoArea.Contains(pointer.Position) || !CapturePointer(e.Pointer)) return;
        _origin = pointer.Position;
        _draft = new(pointer.Position.X, pointer.Position.Y, 0, 0);
        e.Handled = true;
    }

    private void MovePointer(object sender, PointerRoutedEventArgs e)
    {
        if (_origin is not { } start) return;
        var point = e.GetCurrentPoint(this).Position;
        double x = Math.Clamp(point.X, _photoArea.Left, _photoArea.Right);
        double y = Math.Clamp(point.Y, _photoArea.Top, _photoArea.Bottom);
        _draft = new(Math.Min(start.X, x), Math.Min(start.Y, y), Math.Abs(x - start.X), Math.Abs(y - start.Y));
        Draw();
        e.Handled = true;
    }

    private void EndPointer(object sender, PointerRoutedEventArgs e)
    {
        if (_origin is null || _boundItem?.Detection is not { } detection) return;
        MovePointer(sender, e);
        var draft = _draft;
        ClearDraft();
        ReleasePointerCapture(e.Pointer);
        if (draft.Width < 3 || draft.Height < 3) return;
        int left = (int)Math.Round((draft.Left - _photoArea.Left) / _photoArea.Width * detection.Width);
        int top = (int)Math.Round((draft.Top - _photoArea.Top) / _photoArea.Height * detection.Height);
        int right = (int)Math.Round((draft.Right - _photoArea.Left) / _photoArea.Width * detection.Width);
        int bottom = (int)Math.Round((draft.Bottom - _photoArea.Top) / _photoArea.Height * detection.Height);
        if (right > left && bottom > top) CropDrawn?.Invoke(new(left, top, right - left, bottom - top));
    }

    private void ClearDraft()
    {
        if (_origin is null) return;
        _origin = null;
        Draw();
    }
}
