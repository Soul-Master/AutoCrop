using System.Collections.Concurrent;
using AutoCrop.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace AutoCrop;

public sealed partial class MainWindow : Window
{
    private readonly string? _startupFolder;
    private readonly DispatcherTimer _scanTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly ConcurrentQueue<(PhotoItem Item, CropResult? Result, string? Error)> _scanUpdates = new();
    private List<PhotoItem> _items = [];
    private List<PhotoItem> _visible = [];
    private string? _sourceFolder;
    private string? _outputFolder;
    private CancellationTokenSource? _work;
    private PhotoItem? _selected;
    private int? _drawIndex;
    private int _scanned;
    private bool _initialized;
    private bool _refreshing;
    private bool _updatingInspector;
    private bool _exporting;
    private bool _picking;
    private bool _isClosed;

    public MainWindow(string? startupFolder)
    {
        _startupFolder = startupFolder;
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(1380, 900));
        InspectorPreview.CropDrawn += OnCropDrawn;
        _scanTimer.Tick += (_, _) => DrainScanUpdates();
        Closed += (_, _) =>
        {
            _isClosed = true;
            _scanTimer.Stop();
            _work?.Cancel();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        if (!string.IsNullOrWhiteSpace(_startupFolder)) await ScanFolderAsync(_startupFolder);
    }

    private async void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is not null && !_isClosed) await ScanFolderAsync(folder.Path);
    }

    private async void OutputClick(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is null || _isClosed) return;
        _outputFolder = folder.Path;
        UpdateOutputButton();
        WorkStatus.Text = $"Export destination  ·  {_outputFolder}";
    }

    private async Task<StorageFolder?> PickFolderAsync()
    {
        if (_picking || _work is not null) return null;
        _picking = true;
        UpdateActions();
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            return await picker.PickSingleFolderAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosed) WorkStatus.Text = $"Couldn’t open the folder picker. {ex.Message}";
            return null;
        }
        finally
        {
            _picking = false;
            if (!_isClosed) UpdateActions();
        }
    }

    private async Task ScanFolderAsync(string folder)
    {
        using var work = new CancellationTokenSource();
        BeginWork(work, "Reading files…", 1);
        try
        {
            folder = Path.GetFullPath(folder);
            var paths = await Task.Run(() => Directory.EnumerateFiles(folder).Where(PhotoFiles.IsSupported)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
                    System.Globalization.CompareOptions.NumericOrdering | System.Globalization.CompareOptions.IgnoreCase)).ToArray(), work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (_isClosed) return;
            _sourceFolder = folder;
            _outputFolder = Path.Combine(folder, "AutoCrop Output");
            SourceLabel.Text = folder;
            ToolTipService.SetToolTip(SourceLabel, folder);
            _items = paths.Select(path => new PhotoItem(path)).ToList();
            _scanned = 0;
            WorkProgress.Maximum = Math.Max(1, _items.Count);
            SearchBox.Text = string.Empty;
            FilterBox.SelectedIndex = 0;
            RefreshGallery(keepSelection: false);
            UpdateMetrics();
            UpdateOutputButton();
            if (_items.Count == 0)
            {
                WorkStatus.Text = "This folder has no JPEG or PNG images.";
                return;
            }

            WorkStatus.Text = $"Scanning 0 of {_items.Count:N0} images…";
            _scanTimer.Start();
            await Parallel.ForEachAsync(_items, new ParallelOptions
            {
                CancellationToken = work.Token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
            }, ScanOneAsync);
            if (_isClosed) return;
            DrainScanUpdates();
            WorkStatus.Text = $"Scanned {_scanned:N0} images  ·  Lossless export";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (_isClosed) return;
            DrainScanUpdates();
            foreach (var item in _items.Where(item => item.State == PhotoState.Waiting)) item.SetUnscanned();
            UpdateInspector();
            WorkStatus.Text = $"Scan stopped  ·  {_scanned:N0} of {_items.Count:N0} images scanned";
        }
        catch (Exception ex)
        {
            if (!_isClosed) WorkStatus.Text = $"Couldn’t scan this folder. {ex.Message}";
        }
        finally
        {
            _scanTimer.Stop();
            EndWork();
        }
    }

    private async ValueTask ScanOneAsync(PhotoItem item, CancellationToken token)
    {
        try { _scanUpdates.Enqueue((item, await PhotoFiles.DetectAsync(item.Path, token), null)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { _scanUpdates.Enqueue((item, null, $"Couldn’t read this image. {ex.Message}")); }
    }

    private void DrainScanUpdates()
    {
        bool updated = false;
        bool selectedUpdated = false;
        while (_scanUpdates.TryDequeue(out var change))
        {
            if (change.Result is { } result) change.Item.ApplyDetection(result);
            else change.Item.SetError(change.Error ?? "Couldn’t scan this image.");
            selectedUpdated |= ReferenceEquals(change.Item, _selected);
            updated = true;
            _scanned++;
        }
        if (!updated) return;
        WorkProgress.Value = _scanned;
        WorkStatus.Text = $"Scanning {_scanned:N0} of {_items.Count:N0} images…";
        if (FilterBox.SelectedIndex != 0) RefreshGallery();
        if (selectedUpdated) UpdateInspector();
        UpdateMetrics();
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (_outputFolder is not { } output) return;
        var ready = _items.Where(item => item.State == PhotoState.Ready && item.Crops.Count > 0).ToArray();
        if (ready.Length == 0) return;
        using var work = new CancellationTokenSource();
        _exporting = true;
        BeginWork(work, "Exporting crops…", ready.Length);
        int completed = 0;
        int saved = 0;
        int failures = 0;
        try
        {
            await Task.Run(() => Directory.CreateDirectory(output), work.Token);
            foreach (var item in ready)
            {
                if (work.IsCancellationRequested || _isClosed) break;
                var result = await Task.Run(() => ExportOne(item, output, work.Token));
                if (_isClosed) return;
                foreach (var (index, path) in result.Outputs) item.RegisterExport(index, path);
                saved += result.Outputs.Count;
                if (item.Outputs.Count == item.Crops.Count) item.FinishExport();
                else if (result.Error is not null)
                {
                    item.FailExport(result.Error);
                    failures++;
                }
                completed++;
                WorkProgress.Value = completed;
                WorkStatus.Text = $"Exporting  ·  {completed:N0} of {ready.Length:N0} source images  ·  {saved:N0} crops saved";
                if (completed % 12 == 0 || ReferenceEquals(_selected, item)) UpdateAfterEdit();
            }
            WorkStatus.Text = work.IsCancellationRequested ? $"Export stopped  ·  {saved:N0} crops saved"
                : failures > 0 ? $"{saved:N0} crops saved  ·  {failures:N0} source images failed"
                : $"{saved:N0} {(saved == 1 ? "crop" : "crops")} saved  ·  {_outputFolder}";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (!_isClosed) WorkStatus.Text = $"Export stopped  ·  {saved:N0} crops saved";
        }
        catch (Exception ex)
        {
            if (!_isClosed) WorkStatus.Text = $"Couldn’t export crops. {ex.Message}";
        }
        finally
        {
            _exporting = false;
            EndWork();
            if (!_isClosed) UpdateAfterEdit();
        }
    }

    private static (List<(int Index, string Path)> Outputs, string? Error) ExportOne(PhotoItem item, string folder, CancellationToken token)
    {
        var outputs = new List<(int Index, string Path)>();
        try
        {
            using var source = new LosslessExport(item.Path);
            for (int index = 0; index < item.Crops.Count; index++)
            {
                if (item.Outputs.ContainsKey(index)) continue;
                outputs.Add((index, source.Save(item.Crops[index], folder, index + 1, token)));
            }
            return (outputs, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (outputs, null); }
        catch (Exception ex) { return (outputs, ex.Message); }
    }

    private void BeginWork(CancellationTokenSource work, string message, int total)
    {
        _work = work;
        WorkStatus.Text = message;
        WorkProgress.Maximum = total;
        WorkProgress.Value = 0;
        WorkProgress.Visibility = CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        UpdateActions();
        UpdateInspector();
    }

    private void EndWork()
    {
        _work = null;
        if (_isClosed) return;
        WorkProgress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        UpdateActions();
        UpdateOutputButton();
        UpdateInspector();
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        _work?.Cancel();
    }

    private async void ShowOutputClick(object sender, RoutedEventArgs e)
    {
        if (_outputFolder is not { } path) return;
        try { await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(path)); }
        catch (Exception ex) { WorkStatus.Text = $"Couldn’t open the output folder. {ex.Message}"; }
    }

    private void UpdateOutputButton()
    {
        ShowOutputButton.IsEnabled = _outputFolder is not null && Directory.Exists(_outputFolder);
        ToolTipService.SetToolTip(OutputButton, _outputFolder ?? "Choose an export destination");
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { if (_initialized) RefreshGallery(); }
    private void FilterChanged(object sender, SelectionChangedEventArgs e) { if (_initialized) RefreshGallery(); }

    private void RefreshGallery(bool keepSelection = true)
    {
        var filter = FilterBox.SelectedIndex;
        string search = SearchBox.Text.Trim();
        var selected = keepSelection ? _selected : null;
        List<PhotoItem> visible = filter <= 0 && search.Length == 0 ? _items : _items.Where(item =>
            (filter switch
            {
                1 => item.State == PhotoState.Ready,
                2 => item.State == PhotoState.Review,
                3 => item.State == PhotoState.Saved,
                4 => item.State == PhotoState.Error,
                5 => item.State == PhotoState.Waiting,
                _ => true
            }) && item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

        if (!ReferenceEquals(Gallery.ItemsSource, visible) && (!keepSelection || !_visible.SequenceEqual(visible)))
        {
            _visible = visible;
            _refreshing = true;
            Gallery.ItemsSource = visible;
            Gallery.SelectedItem = selected is not null && visible.Contains(selected) ? selected : visible.FirstOrDefault();
            _refreshing = false;
            Select(Gallery.SelectedItem as PhotoItem);
        }
        GalleryCount.Text = _sourceFolder is null ? "" : $"{_visible.Count:N0} of {_items.Count:N0}";
        GalleryEmpty.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyOpenButton.Visibility = _sourceFolder is null || _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_sourceFolder is not null)
        {
            EmptyTitle.Text = _items.Count == 0 ? "No supported images" : "No matching images";
            EmptyDescription.Text = _items.Count == 0 ? "Choose a folder containing JPEG or PNG images." : "Try another search or filter.";
        }
        UpdateNavigation();
    }

    private void UpdateMetrics()
    {
        int ready = 0;
        int review = 0;
        int saved = 0;
        foreach (var item in _items)
        {
            if (item.State == PhotoState.Ready) ready++;
            if (item.State is PhotoState.Review or PhotoState.Error) review++;
            saved += item.Outputs.Count;
        }
        ImageTotal.Text = _items.Count.ToString("N0");
        ReadyTotal.Text = ready.ToString("N0");
        ReviewTotal.Text = review.ToString("N0");
        SavedTotal.Text = saved.ToString("N0");
        UpdateActions();
    }

    private void UpdateActions()
    {
        bool idle = _work is null && !_picking;
        OpenButton.IsEnabled = EmptyOpenButton.IsEnabled = OutputButton.IsEnabled = idle;
        int crops = _items.Where(item => item.State == PhotoState.Ready).Sum(item => item.Crops.Count - item.Outputs.Count);
        ExportButton.IsEnabled = idle && crops > 0;
        ExportLabel.Text = crops > 0 ? $"Export ready ({crops:N0})" : "Export ready";
    }

    private void GallerySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing) Select(Gallery.SelectedItem as PhotoItem);
    }

    private void Select(PhotoItem? item)
    {
        if (!ReferenceEquals(_selected, item))
        {
            _selected = item;
            StopDrawing();
            _cropSelection = -1;
            CropBox.SelectedIndex = -1;
            CroppedToggle.IsChecked = false;
            InspectorPreview.Item = item;
        }
        UpdateInspector();
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        int index = _selected is null ? -1 : _visible.IndexOf(_selected);
        PreviousButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index >= 0 && index + 1 < _visible.Count;
    }

    private void PreviousClick(object sender, RoutedEventArgs e) => Navigate(-1);
    private void NextClick(object sender, RoutedEventArgs e) => Navigate(1);

    private void Navigate(int delta)
    {
        if (_selected is null) return;
        int index = _visible.IndexOf(_selected) + delta;
        if (index < 0 || index >= _visible.Count) return;
        Gallery.SelectedItem = _visible[index];
        Gallery.ScrollIntoView(_visible[index]);
    }

    private void UpdateInspector(int? preferred = null)
    {
        if (!_initialized) return;
        InspectorEmpty.Visibility = _selected is null ? Visibility.Visible : Visibility.Collapsed;
        InspectorBody.Visibility = _selected is null ? Visibility.Collapsed : Visibility.Visible;
        if (_selected is not { } item) return;

        _updatingInspector = true;
        InspectorName.Text = item.Name;
        InspectorDimensions.Text = $"{item.Dimensions} px  ·  {item.CropCount}";
        CropBox.ItemsSource = item.Crops.Select((_, index) => $"Crop {index + 1}").ToArray();
        int index = preferred ?? _cropSelection;
        _cropSelection = item.Crops.Count == 0 ? -1 : Math.Clamp(index, 0, item.Crops.Count - 1);
        CropBox.SelectedIndex = _cropSelection;
        bool hasCrops = item.Crops.Count > 0;
        if (!hasCrops) CroppedToggle.IsChecked = false;
        CroppedToggle.Content = CroppedToggle.IsChecked == true ? "Show source" : "Show crop";
        CropBox.IsEnabled = CroppedToggle.IsEnabled = hasCrops;
        bool editable = item.CanEdit && !_exporting;
        AddButton.Content = hasCrops ? "Add" : "Draw crop";
        DrawButton.IsEnabled = RemoveButton.IsEnabled = editable && hasCrops;
        AddButton.IsEnabled = ResetButton.IsEnabled = editable;
        ApproveButton.IsEnabled = editable && hasCrops && item.State == PhotoState.Review;
        UpdateInspectorMessage(item);
        InspectorPreview.Show(_cropSelection, CroppedToggle.IsChecked == true);
        _updatingInspector = false;
    }

    private int _cropSelection = -1;

    private void UpdateInspectorMessage(PhotoItem item)
    {
        string dimensions = _cropSelection >= 0 && _cropSelection < item.Crops.Count
            ? $"{item.Crops[_cropSelection].Width:N0} × {item.Crops[_cropSelection].Height:N0} px  ·  " : "";
        InspectorMessage.Text = _drawIndex.HasValue ? "Drag across the photo to draw the crop box." : dimensions + item.Message;
    }

    private void CropSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingInspector) return;
        _cropSelection = CropBox.SelectedIndex;
        if (_drawIndex.HasValue) { StopDrawing(); UpdateInspector(); }
        if (_selected is { } item) UpdateInspectorMessage(item);
        InspectorPreview.Show(_cropSelection, CroppedToggle.IsChecked == true);
    }

    private void CropModeChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingInspector || !_initialized) return;
        if (CroppedToggle.IsChecked == true && _drawIndex.HasValue) { StopDrawing(); UpdateInspector(); }
        InspectorPreview.Show(_cropSelection, CroppedToggle.IsChecked == true);
        CroppedToggle.Content = CroppedToggle.IsChecked == true ? "Show source" : "Show crop";
    }

    private void DrawClick(object sender, RoutedEventArgs e) => StartDrawing(_cropSelection);
    private void AddClick(object sender, RoutedEventArgs e) => StartDrawing(-1);

    private void StartDrawing(int index)
    {
        CroppedToggle.IsChecked = false;
        _drawIndex = index;
        InspectorPreview.SetDrawing(true);
        UpdateInspector();
    }

    private void StopDrawing()
    {
        _drawIndex = null;
        InspectorPreview.SetDrawing(false);
    }

    private void OnCropDrawn(CropRect crop)
    {
        if (_selected is not { } item || _drawIndex is not { } index || _exporting) return;
        StopDrawing();
        item.Edit(index, crop);
        UpdateAfterEdit(index < 0 ? item.Crops.Count - 1 : index);
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        StopDrawing();
        _selected?.Edit(_cropSelection, null);
        UpdateAfterEdit();
    }

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        StopDrawing();
        _selected?.Restore();
        UpdateAfterEdit();
    }

    private void ApproveClick(object sender, RoutedEventArgs e)
    {
        StopDrawing();
        _selected?.Approve();
        UpdateAfterEdit();
    }

    private void UpdateAfterEdit(int? preferred = null)
    {
        if (FilterBox.SelectedIndex != 0) RefreshGallery();
        UpdateInspector(preferred);
        UpdateMetrics();
    }
}
