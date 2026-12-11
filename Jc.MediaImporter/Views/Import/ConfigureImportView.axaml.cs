using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using Jc.MediaImporter.ViewModels.Import;

namespace Jc.MediaImporter.Views.Import;

public partial class ConfigureImportView : UserControl
{
    private bool _isUpdatingSelectAll;

    public ConfigureImportView()
    {
        InitializeComponent();
    }

    protected void UpdateSelectAll()
    {
        var selectAll = this.FindControl<CommandBarToggleButton>("SelectAll");
        if (selectAll is null || DataContext is not ConfigureImportViewModel vm)
        {
            return;
        }

        var totalItems = vm.Photos.Count + vm.Videos.Count;
        var allSelected = totalItems > 0 &&
                          vm.SelectedPhotosCount == vm.Photos.Count &&
                          vm.SelectedVideosCount == vm.Videos.Count;

        _isUpdatingSelectAll = true;
        try
        {
            selectAll.IsChecked = allSelected;
            selectAll.Label = allSelected ? "Deselect All" : "Select All";
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
    }

    private void Photos_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSelectAll();
    }

    private void Photos_OnDataContextChanged(object? sender, EventArgs e)
    {
        UpdateSelectAll();
    }

    private void Videos_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSelectAll();
    }

    private void Videos_OnDataContextChanged(object? sender, EventArgs e)
    {
        UpdateSelectAll();
    }

    private void SelectAll_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingSelectAll || sender is not CommandBarToggleButton selectAll ||
            DataContext is not ConfigureImportViewModel vm)
        {
            return;
        }

        _isUpdatingSelectAll = true;
        try
        {
            if (selectAll.IsChecked == true)
            {
                vm.SelectAll();
                selectAll.Label = "Deselect All";
            }
            else
            {
                vm.DeselectAll();
                selectAll.Label = "Select All";
            }
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
    }
}