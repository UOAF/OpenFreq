using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OpenFreqClient.Services.Interfaces;
using OpenFreqClient.ViewModels;
using OpenFreqClient.Views.Util;

namespace OpenFreqClient.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _viewModel;

    // For confirmation dialog if BMS mode set and connected
    private bool _forceClose;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _viewModel = DataContext as MainWindowViewModel;
    }

    private async void HeightmapButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var storage = StorageProvider;
        var filepickerOptions = new FilePickerOpenOptions
        {
            Title = "Open Heightmap File",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("BMS NT HeightMap") { Patterns = new[] { "HeightMap.raw" } }
            ]
        };

        var file = await storage.OpenFilePickerAsync(filepickerOptions);
        if (file.Count > 0)
        {
            _viewModel?.Settings.HeightmapPath = file[0].Path.LocalPath;
        }
    }

    private void AddressHistoryBox_GotFocus(object? sender, FocusChangedEventArgs e)
    {
        // AutoCompleteBox only opens its dropdown while typing; open it on focus so
        // the address history is reachable by click alone.
        if (sender is AutoCompleteBox { ItemsSource: not null } box)
            box.IsDropDownOpen = true;
    }

    // FUGLY text changed guards here, need to force the port to an int
    private void DigitsOnly_TextChanged(object? sender, TextChangedEventArgs e)
    {
        // Strip anything that is not 0-9, whether typed or pasted.
        if (sender is not TextBox { Text: { } text } box) return;
        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        if (digits == text) return;
        var caret = box.CaretIndex - (text.Length - digits.Length);
        box.Text = digits;
        box.CaretIndex = Math.Clamp(caret, 0, digits.Length);
    }

    private void PortBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        // Empty text cannot convert to int; show the current port again.
        if (sender is TextBox { Text: null or "" } box && _viewModel != null)
            box.Text = _viewModel.Settings.OpenFreqLinkPort.ToString();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _viewModel?.Settings.UpdateWindowSettings();

        if (!_forceClose &&
            _viewModel?.Settings.ConnectionMode == IOpenFreqService.Mode.BMS &&
            _viewModel.OpenFreqConnected)
        {
            e.Cancel = true;
            _ = ConfirmExitAsync();
        }
    }

    private async Task ConfirmExitAsync()
    {
        var confirmed = await ConfirmationDialogService.ShowAsync(
            "Exit OpenFreq",
            "Connected in BMS mode. Exit anyway?",
            "Cancel",
            "Exit");

        if (confirmed)
        {
            _forceClose = true;
            Close();
        }
    }
}
