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
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreMetaverse;
using LibreMetaverse.Assets;
using Radegast.Veles.Core;

namespace Radegast.Veles.ViewModels;

/// <summary>
/// One file row shown while a backup runs — an inventory item that was (or is being) saved
/// to disk, separate from the CSV manifest which lists every item regardless of type.
/// </summary>
public sealed partial class InventoryBackupRow : ObservableObject
{
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    [ObservableProperty] private string _itemName = string.Empty;
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    [ObservableProperty] private string _filePath = string.Empty;
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    [ObservableProperty] private string _status = string.Empty;

    /// <summary>One coherent string for the whole row's UIA Name, bound onto the ListBoxItem
    /// CONTAINER in InventoryBackupWindow.axaml's ItemContainerTheme (same fix shape as
    /// #217/#236).</summary>
    public string AccessibleName => string.IsNullOrEmpty(FilePath)
        ? $"{ItemName}, {Status}"
        : $"{ItemName}, {FilePath}, {Status}";
}

/// <summary>
/// Walks an inventory folder, writes a CSV manifest of every item found, and saves the asset
/// body of full-permission notecards, scripts and textures to disk. Ported from Legacy's
/// InventoryBackup form (issue tracked under the Veles-vs-Legacy feature survey) - traversal,
/// permission gating, file-extension choice and the asset-cache-disable-for-scripts quirk are
/// all kept intentionally identical; only the UI-thread marshaling changes, since Avalonia's
/// command dispatch already returns continuations to the UI thread without Legacy's explicit
/// BeginInvoke calls.
/// </summary>
public sealed partial class InventoryBackupViewModel : ObservableObject, IDisposable
{
    private readonly RadegastInstanceAvalonia _instance;
    private readonly InventoryNode _rootNode;
    private CancellationTokenSource? _cts;
    private int _itemsTraversed;

    public string FolderName { get; }

    public InventoryBackupViewModel(RadegastInstanceAvalonia instance, UUID rootFolderId, string folderName)
    {
        _instance = instance;
        FolderName = folderName;

        var store = _instance.Client.Inventory.Store!;
        _rootNode = store.RootNode;
        if (store.Contains(rootFolderId) && store.GetNodeFor(rootFolderId).Data is InventoryFolder)
            _rootNode = store.GetNodeFor(rootFolderId);
    }

    [ObservableProperty] private string _destinationFolder = string.Empty;
    [ObservableProperty] private bool _backupNotecards = true;
    [ObservableProperty] private bool _backupScripts = true;
    [ObservableProperty] private bool _backupImages = true;
    [ObservableProperty] private bool _writeManifest = true;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusText = "Select a destination folder to begin.";
    [ObservableProperty] private int _itemsSaved;

    public ObservableCollection<InventoryBackupRow> Rows { get; } = [];

    [RelayCommand]
    private async Task StartBackupAsync(string destinationFolder)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(destinationFolder)) return;

        DestinationFolder = destinationFolder;
        Rows.Clear();
        ItemsSaved = 0;
        _itemsTraversed = 0;
        IsRunning = true;
        StatusText = "Fetching items...";

        StreamWriter? csv = null;
        if (WriteManifest)
        {
            try
            {
                csv = new StreamWriter(Path.Combine(destinationFolder, "inventory.csv"), false);
                WriteCsvLine(csv, "Type", "Path", "Name", "Description", "Created", "Creator", "Last Owner");
            }
            catch (Exception ex)
            {
                Logger.Debug("Could not create inventory.csv manifest.", ex);
                csv = null;
            }
        }

        _cts = new CancellationTokenSource();
        try
        {
            await TraverseAsync(_rootNode, string.Empty, destinationFolder, csv, _cts.Token);
            StatusText = $"Done ({ItemsSaved} items saved).";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Backup cancelled.";
        }
        finally
        {
            csv?.Dispose();
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void CancelBackup() => _cts?.Cancel();

    private async Task TraverseAsync(InventoryNode node, string relativePath, string destRoot,
        StreamWriter? csv, CancellationToken ct)
    {
        foreach (var n in new System.Collections.Generic.List<InventoryNode>(node.Nodes.Values))
        {
            ct.ThrowIfCancellationRequested();
            _itemsTraversed++;
            if (_itemsTraversed % 13 == 0)
                StatusText = $"Traversed {_itemsTraversed} nodes...";

            if (n.Data is InventoryFolder folder)
            {
                WriteCsvLine(csv, "Folder", relativePath, folder.Name, "", "", "", "");
                var childRelative = Path.Combine(relativePath, RadegastInstance.SafeFileName(folder.Name));
                await TraverseAsync(n, childRelative, destRoot, csv, ct).ConfigureAwait(true);
                continue;
            }

            var item = (InventoryItem)n.Data!;
            string creator = item.CreatorID == UUID.Zero
                ? string.Empty : await _instance.Names.GetAsync(item.CreatorID, ct).ConfigureAwait(true);
            string lastOwner = item.LastOwnerID == UUID.Zero
                ? string.Empty : await _instance.Names.GetAsync(item.LastOwnerID, ct).ConfigureAwait(true);
            string typeName = item.InventoryType == InventoryType.Wearable
                ? ((WearableType)item.Flags).ToString()
                : item.AssetType.ToString();
            string created = item.CreationDate.ToString("yyyy-MM-dd HH:mm:ss");
            WriteCsvLine(csv, typeName, relativePath, item.Name, item.Description, created, creator, lastOwner);

            bool wanted = (item.AssetType == AssetType.LSLText && BackupScripts)
                       || (item.AssetType == AssetType.Notecard && BackupNotecards)
                       || (item.AssetType == AssetType.Texture && BackupImages);
            if (!wanted) continue;

            const PermissionMask fullPerm = PermissionMask.Modify | PermissionMask.Copy | PermissionMask.Transfer;
            if ((item.Permissions.OwnerMask & fullPerm) != fullPerm) continue;

            string safeName = RadegastInstance.SafeFileName(item.Name);
            string fileRelative = Path.Combine(relativePath, safeName);
            string extension = item.AssetType switch
            {
                AssetType.LSLText => ".lsl",
                AssetType.Notecard => ".txt",
                AssetType.Texture => ".jp2",
                _ => ".bin"
            };
            string fullPath = Path.Combine(destRoot, fileRelative) + extension;

            var row = new InventoryBackupRow
            {
                ItemName = item.Name, FilePath = fileRelative + extension, Status = "Fetching asset"
            };
            Rows.Add(row);

            ct.ThrowIfCancellationRequested();

            using var assetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            assetCts.CancelAfter(TimeSpan.FromSeconds(30));

            // Scripts can come back from the cache stale/truncated - force a fresh fetch.
            bool disabledCache = item.AssetType == AssetType.LSLText;
            Asset? receivedAsset = null;
            try
            {
                if (disabledCache) _instance.Client.Settings.AssetCache.Enabled = false;

                receivedAsset = item.AssetType == AssetType.Texture
                    ? await _instance.Client.Assets.RequestImageAsync(
                        item.AssetUUID, ImageType.Normal, assetCts.Token).ConfigureAwait(true)
                    : await _instance.Client.Assets.RequestInventoryAssetAsync(
                        item, true, UUID.Random(), assetCts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (disabledCache) _instance.Client.Settings.AssetCache.Enabled = true;
            }

            ct.ThrowIfCancellationRequested();

            if (receivedAsset == null)
            {
                row.Status = "Failed to fetch asset";
                continue;
            }

            row.Status = "Saving...";
            try
            {
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                switch (receivedAsset)
                {
                    case AssetNotecard note when note.Decode():
                        await File.WriteAllTextAsync(fullPath, note.BodyText, Encoding.UTF8, ct)
                            .ConfigureAwait(true);
                        break;
                    case AssetScriptText script when script.Decode():
                        await File.WriteAllTextAsync(fullPath, script.Source, Encoding.UTF8, ct)
                            .ConfigureAwait(true);
                        break;
                    case AssetTexture texture:
                        // The already-encoded JPEG2000 bytes as received - no decode/re-encode needed.
                        await File.WriteAllBytesAsync(fullPath, texture.AssetData, ct).ConfigureAwait(true);
                        break;
                    case AssetNotecard or AssetScriptText:
                        Logger.Warn($"Failed to decode asset for '{item.Name}' - {receivedAsset.AssetID}",
                            _instance.Client);
                        row.Status = "Failed to decode asset";
                        continue;
                }

                if (item.CreationDate > new DateTime(1970, 1, 2))
                {
                    File.SetCreationTimeUtc(fullPath, item.CreationDate);
                    File.SetLastWriteTimeUtc(fullPath, item.CreationDate);
                }

                ItemsSaved++;
                row.FilePath = fullPath; // was the relative path while fetching; show the real location now
                row.Status = "Saved";
                StatusText = $"Saved {ItemsSaved} items";
            }
            catch (OperationCanceledException)
            {
                row.Status = "Operation cancelled.";
                throw;
            }
            catch (Exception ex)
            {
                row.Status = $"Failed to save {Path.GetFileName(fullPath)}: {ex.Message}";
            }
        }
    }

    private static void WriteCsvLine(StreamWriter? csv, params object[] args)
    {
        if (csv == null) return;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string s = args[i].ToString()!.Replace("\"", "\"\"");
                csv.Write("\"{0}\"", s);
                if (i != args.Length - 1) csv.Write(",");
            }
            csv.WriteLine();
        }
        catch (Exception ex)
        {
            Logger.Debug("Failed to write an inventory.csv manifest line.", ex);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
