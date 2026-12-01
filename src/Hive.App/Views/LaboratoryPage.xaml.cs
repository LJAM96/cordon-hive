using System.Collections.Specialized;
using System.ComponentModel;
using Cordon.Shared.Windows;
using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.Domain.Laboratory;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace Hive.App.Views;

public sealed partial class LaboratoryPage : Page
{
    public LaboratoryViewModel ViewModel => App.LaboratoryViewModel;

    private readonly Dictionary<Guid, Border> _markerElements = [];
    private PlacementItemViewModel? _draggingPlacement;
    private uint _draggingPointerId;

    public LaboratoryPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
        Loaded += LaboratoryPage_Loaded;
        Unloaded += LaboratoryPage_Unloaded;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
        RenderGridLines();
        RebuildMarkers();
    }

    private void LaboratoryPage_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.Placements.CollectionChanged += Placements_CollectionChanged;
        RenderGridLines();
        RebuildMarkers();
        _ = UpdateBackgroundImageAsync(ViewModel.BackgroundImageBytes);
    }

    private void LaboratoryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.Placements.CollectionChanged -= Placements_CollectionChanged;
        DetachPlacementHandlers();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LaboratoryViewModel.Zoom):
            case nameof(LaboratoryViewModel.CanvasWidth):
            case nameof(LaboratoryViewModel.CanvasHeight):
            case nameof(LaboratoryViewModel.GridSize):
            case nameof(LaboratoryViewModel.ShowGridLines):
                RenderGridLines();
                RepositionAllMarkers();
                break;
            case nameof(LaboratoryViewModel.SelectedPlacement):
                UpdateSelectedMarkerHighlight();
                break;
            case nameof(LaboratoryViewModel.BackgroundImageBytes):
                _ = UpdateBackgroundImageAsync(ViewModel.BackgroundImageBytes);
                break;
            case nameof(LaboratoryViewModel.ShowResourcesOverlay):
            case nameof(LaboratoryViewModel.ShowOperationsOverlay):
                RebuildMarkers();
                break;
        }
    }

    private async void CancelEditModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasUnsavedChanges)
        {
            var confirmed = await WorkstationDialogHelper.ConfirmActionDialogAsync(
                XamlRoot,
                "Discard Unsaved Layout Changes",
                "You have pending marker edits that have not been saved. Discard changes and return to View Mode?",
                "Discard Changes");
            if (!confirmed)
            {
                return;
            }
        }

        await ViewModel.CancelEditModeAsync();
    }

    private void MapViewportScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrlDown)
        {
            return;
        }

        var delta = e.GetCurrentPoint(MapWorkspaceGrid).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            ViewModel.Zoom = LaboratoryMapGeometry.ClampZoom(ViewModel.Zoom + (delta > 0 ? 0.15 : -0.15));
            e.Handled = true;
        }
    }

    private void Placements_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildMarkers();
    }

    private void PlacementItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PlacementItemViewModel placement &&
            e.PropertyName is nameof(PlacementItemViewModel.NormalizedX)
                or nameof(PlacementItemViewModel.NormalizedY)
                or nameof(PlacementItemViewModel.RotationDegrees)
                or nameof(PlacementItemViewModel.PlacementLabel))
        {
            if (_markerElements.TryGetValue(placement.PlacementId, out var element))
            {
                PositionMarkerElement(element, placement);
                AutomationProperties.SetName(element, placement.AccessibilityName);
            }
        }
    }

    private void DetachPlacementHandlers()
    {
        foreach (var placement in ViewModel.Placements)
        {
            placement.PropertyChanged -= PlacementItem_PropertyChanged;
        }
    }

    private async Task UpdateBackgroundImageAsync(byte[]? imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            BackgroundMapImage.Source = null;
            return;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(imageBytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
            }

            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            BackgroundMapImage.Source = bitmap;
        }
        catch
        {
            BackgroundMapImage.Source = null;
        }
    }

    private void RenderGridLines()
    {
        GridLinesCanvas.Children.Clear();
        if (!ViewModel.ShowGridLines)
        {
            return;
        }

        var zoom = LaboratoryMapGeometry.ClampZoom(ViewModel.Zoom);
        var width = ViewModel.ScaledCanvasWidth;
        var height = ViewModel.ScaledCanvasHeight;
        var step = Math.Max(4.0, ViewModel.GridSize * zoom);
        var strokeBrush = new SolidColorBrush(Color.FromArgb(42, 128, 128, 128));

        for (var x = step; x < width; x += step)
        {
            GridLinesCanvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x,
                Y2 = height,
                Stroke = strokeBrush,
                StrokeThickness = 1
            });
        }

        for (var y = step; y < height; y += step)
        {
            GridLinesCanvas.Children.Add(new Line
            {
                X1 = 0,
                Y1 = y,
                X2 = width,
                Y2 = y,
                Stroke = strokeBrush,
                StrokeThickness = 1
            });
        }
    }

    private void RebuildMarkers()
    {
        DetachPlacementHandlers();
        MarkersCanvas.Children.Clear();
        _markerElements.Clear();

        foreach (var placement in ViewModel.Placements)
        {
            placement.PropertyChanged += PlacementItem_PropertyChanged;
            var marker = CreateMarkerElement(placement);
            _markerElements[placement.PlacementId] = marker;
            MarkersCanvas.Children.Add(marker);
            PositionMarkerElement(marker, placement);
        }

        UpdateSelectedMarkerHighlight();
    }

    private void RepositionAllMarkers()
    {
        foreach (var placement in ViewModel.Placements)
        {
            if (_markerElements.TryGetValue(placement.PlacementId, out var element))
            {
                PositionMarkerElement(element, placement);
            }
        }
    }

    private Border CreateMarkerElement(PlacementItemViewModel placement)
    {
        var (bgColor, borderColor) = ResolveMarkerColors(placement);

        var icon = new FontIcon
        {
            Glyph = placement.StatusGlyph,
            FontSize = 14,
            Foreground = new SolidColorBrush(borderColor),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleText = new TextBlock
        {
            Text = placement.AssetNumber,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White)
        };

        var badgeText = new TextBlock
        {
            Text = placement.BadgeTagText,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 240, 240, 240))
        };

        var overlayText = new TextBlock
        {
            Text = placement.OverlayBadgeText,
            FontSize = 9,
            Visibility = placement.HasOverlayVisibility,
            Foreground = new SolidColorBrush(Color.FromArgb(235, 220, 245, 255))
        };

        var textStack = new StackPanel { Spacing = 1 };
        textStack.Children.Add(titleText);
        textStack.Children.Add(badgeText);
        textStack.Children.Add(overlayText);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };
        row.Children.Add(icon);
        row.Children.Add(textStack);

        var marker = new Border
        {
            Background = new SolidColorBrush(bgColor),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            MinWidth = 88,
            IsTabStop = true,
            Tag = placement
        };
        marker.Child = row;

        AutomationProperties.SetName(marker, placement.AccessibilityName);
        var tooltipOverlay = string.IsNullOrWhiteSpace(placement.OverlayBadgeText) ? string.Empty : $"\n{placement.OverlayBadgeText}";
        ToolTipService.SetToolTip(
            marker,
            $"{placement.DisplayTitle}\n{placement.LiveStateSummaryText}{tooltipOverlay}\n{placement.StaleBadgeText}\n{placement.CoordinatesText}");

        marker.PointerPressed += Marker_PointerPressed;
        marker.PointerMoved += Marker_PointerMoved;
        marker.PointerReleased += Marker_PointerReleased;
        marker.PointerCaptureLost += Marker_PointerCaptureLost;
        marker.GotFocus += (_, _) => ViewModel.SelectedPlacement = placement;

        return marker;
    }

    private void PositionMarkerElement(Border element, PlacementItemViewModel placement)
    {
        var (x, y) = LaboratoryMapGeometry.NormalizedToCanvas(
            placement.NormalizedX,
            placement.NormalizedY,
            ViewModel.ScaledCanvasWidth,
            ViewModel.ScaledCanvasHeight);

        Canvas.SetLeft(element, Math.Max(0, x - 44));
        Canvas.SetTop(element, Math.Max(0, y - 18));

        if (Math.Abs(placement.RotationDegrees) > 0.01)
        {
            element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            element.RenderTransform = new RotateTransform { Angle = placement.RotationDegrees };
        }
        else
        {
            element.RenderTransform = null;
        }
    }

    private void UpdateSelectedMarkerHighlight()
    {
        var selectedId = ViewModel.SelectedPlacement?.PlacementId;
        foreach (var (id, element) in _markerElements)
        {
            var isSelected = selectedId == id;
            element.BorderThickness = new Thickness(isSelected ? 3 : 2);
            Canvas.SetZIndex(element, isSelected ? 10 : 1);
        }
    }

    private void Marker_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: PlacementItemViewModel placement } marker)
        {
            return;
        }

        ViewModel.SelectedPlacement = placement;
        marker.Focus(FocusState.Pointer);

        if (!ViewModel.IsEditingActive)
        {
            return;
        }

        var point = e.GetCurrentPoint(MarkersCanvas);
        if (point.Properties.IsLeftButtonPressed)
        {
            _draggingPlacement = placement;
            _draggingPointerId = e.Pointer.PointerId;
            marker.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void Marker_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingPlacement is null || e.Pointer.PointerId != _draggingPointerId)
        {
            return;
        }

        var pos = e.GetCurrentPoint(MarkersCanvas).Position;
        ViewModel.MovePlacementToCanvasPosition(_draggingPlacement, pos.X, pos.Y, applySnap: false);
        e.Handled = true;
    }

    private void Marker_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingPlacement is null || e.Pointer.PointerId != _draggingPointerId)
        {
            return;
        }

        var pos = e.GetCurrentPoint(MarkersCanvas).Position;
        ViewModel.MovePlacementToCanvasPosition(_draggingPlacement, pos.X, pos.Y, applySnap: true);
        if (sender is Border marker)
        {
            marker.ReleasePointerCapture(e.Pointer);
        }

        _draggingPlacement = null;
        _draggingPointerId = 0;
        e.Handled = true;
    }

    private void Marker_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _draggingPlacement = null;
        _draggingPointerId = 0;
    }

    private void MapWorkspaceGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!ViewModel.IsEditingActive || ViewModel.SelectedPlacement is null)
        {
            return;
        }

        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        switch (e.Key)
        {
            case VirtualKey.Left:
                ViewModel.NudgeSelectedByDirection(-1, 0, shiftDown);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                ViewModel.NudgeSelectedByDirection(1, 0, shiftDown);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                ViewModel.NudgeSelectedByDirection(0, -1, shiftDown);
                e.Handled = true;
                break;
            case VirtualKey.Down:
                ViewModel.NudgeSelectedByDirection(0, 1, shiftDown);
                e.Handled = true;
                break;
        }
    }

    private async void UploadBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null)
        {
            return;
        }

        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.Thumbnail,
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");

            var hwnd = WindowNative.GetWindowHandle(window);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var bytes = await File.ReadAllBytesAsync(file.Path);
            var ext = System.IO.Path.GetExtension(file.Name).ToLowerInvariant();
            var contentType = ext == ".png" ? "image/png" : "image/jpeg";

            var validation = FloorPlanImageValidator.Validate(contentType, bytes);
            if (!validation.IsValid)
            {
                ViewModel.ReportUiError(
                    "Invalid Floor Plan Background",
                    validation.RejectionReason ?? "Selected file is not a valid PNG or JPEG floor plan image.");
                return;
            }

            await ViewModel.UploadBackgroundAsync(file.Name, bytes, validation.NormalizedContentType);
        }
        catch (Exception ex)
        {
            ViewModel.ReportUiError("Background Upload Failed", $"Unable to read selected image file: {ex.Message}");
        }
    }

    private static (Color Background, Color Border) ResolveMarkerColors(PlacementItemViewModel placement)
    {
        if (placement.HealthSeverity.Equals("Critical", StringComparison.OrdinalIgnoreCase) ||
            placement.HealthSeverity.Equals("Error", StringComparison.OrdinalIgnoreCase))
        {
            return (Color.FromArgb(235, 132, 24, 34), Color.FromArgb(255, 255, 112, 122));
        }

        if (placement.ConnectivityState.Equals("Offline", StringComparison.OrdinalIgnoreCase))
        {
            return (Color.FromArgb(235, 72, 72, 78), Color.FromArgb(255, 185, 185, 195));
        }

        if (placement.IsStale ||
            placement.ConnectivityState.Equals("Stale", StringComparison.OrdinalIgnoreCase) ||
            placement.HealthSeverity.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
            placement.ProtectionState.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
            placement.ProtectionState.Equals("Unprotected", StringComparison.OrdinalIgnoreCase))
        {
            return (Color.FromArgb(235, 130, 88, 12), Color.FromArgb(255, 255, 198, 72));
        }

        if (placement.ConnectivityState.Equals("Online", StringComparison.OrdinalIgnoreCase))
        {
            return (Color.FromArgb(235, 18, 98, 52), Color.FromArgb(255, 92, 224, 148));
        }

        return (Color.FromArgb(235, 36, 74, 118), Color.FromArgb(255, 120, 186, 255));
    }
}
