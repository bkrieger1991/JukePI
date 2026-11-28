using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using JukePI.Pi.UI.ViewModels;

namespace JukePI.Pi.UI.Views;

public partial class PlayerView : UserControl
{
    private MainViewModel? _vm;

    public PlayerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        ScrubHitBox.SizeChanged += (_, _) => UpdateScrubVisual();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnViewModelPropertyChanged;

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            UpdateScrubVisual();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ProgressFraction))
            UpdateScrubVisual();
    }

    private void UpdateScrubVisual()
    {
        if (_vm is null) return;
        var totalWidth = ScrubHitBox.Bounds.Width;
        if (totalWidth <= 0) return;

        var fraction = Math.Clamp(_vm.ProgressFraction, 0.0, 1.0);
        var x = Math.Round(totalWidth * fraction);
        ScrubFillBar.Width = x;
        ScrubThumb.Margin = new Thickness(Math.Clamp(x - 9, -9, totalWidth - 9), 0, 0, 0);
    }

    private double PointerToFraction(PointerEventArgs e)
    {
        var width = ScrubHitBox.Bounds.Width;
        if (width <= 0) return 0.0;
        var pos = e.GetPosition(ScrubHitBox);
        return Math.Clamp(pos.X / width, 0.0, 1.0);
    }

    private void OnScrubPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null) return;
        e.Pointer.Capture(ScrubHitBox);
        _vm.BeginScrub(PointerToFraction(e));
        UpdateScrubVisual();
        e.Handled = true;
    }

    private void OnScrubPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm is null || !_vm.IsScrubbing) return;
        _vm.UpdateScrubFraction(PointerToFraction(e));
        UpdateScrubVisual();
        e.Handled = true;
    }

    private void OnScrubPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_vm is null || !_vm.IsScrubbing) return;
        _vm.CommitScrub(PointerToFraction(e));
        if (ReferenceEquals(e.Pointer.Captured, ScrubHitBox))
            e.Pointer.Capture(null);
        UpdateScrubVisual();
        e.Handled = true;
    }

    private void OnScrubPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_vm is { IsScrubbing: true })
            _vm.CommitScrub(_vm.ProgressFraction);
    }
}
