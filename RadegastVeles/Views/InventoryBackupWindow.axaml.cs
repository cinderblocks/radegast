/*
 * Radegast Metaverse Client
 * Copyright (c) 2026, Sjofn LLC
 * All rights reserved.
 *
 * Radegast is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Lesser General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LibreMetaverse;
using Radegast.Veles.ViewModels;

namespace Radegast.Veles.Views;

public partial class InventoryBackupWindow : Window
{
    public InventoryBackupWindow()
    {
        InitializeComponent();
    }

    private async void OnSelectFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not InventoryBackupViewModel vm || vm.IsRunning) return;

        var folders = await GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Select backup destination folder", AllowMultiple = false });
        if (folders is not [var folder]) return;

        await vm.StartBackupCommand.ExecuteAsync(folder.Path.LocalPath);
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e) => OpenSelectedRow(sender);

    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OpenSelectedRow(sender);
        e.Handled = true;
    }

    private static void OpenSelectedRow(object? sender)
    {
        if (sender is not ListBox { SelectedItem: InventoryBackupRow row }) return;
        if (row.Status != "Saved") return;

        try
        {
            Process.Start(new ProcessStartInfo(row.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Debug($"Could not open backed-up file: {row.FilePath}", ex);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (DataContext is IDisposable d) d.Dispose();
    }
}
