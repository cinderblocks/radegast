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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreMetaverse;
using LibreMetaverse.Assets;
using LibreMetaverse.Marketplace;
using Radegast.Veles.Core;
using InvClipboard = Radegast.Veles.Core.InventoryClipboard;
using InvClipboardMode = Radegast.Veles.Core.InventoryClipboardMode;

namespace Radegast.Veles.ViewModels;

public partial class InventoryViewModel : ClientAwareViewModelBase
{
    private Inventory Inventory => Client.Inventory.Store!;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _traversalCts;
    private readonly ConcurrentDictionary<UUID, int> _foldersNeedingUpdate = new();
    private const int MaxFolderFetchAttempts = 4;
    private const int FolderRetryDelayMs = 2000;

    // Debounce inventory tree refresh: collect dirty folders and flush once per burst.
    private readonly ConcurrentDictionary<UUID, byte> _pendingItemFolders = new();
    private Timer? _itemReceivedBatchTimer;
    private readonly object _itemBatchLock = new();

    // Suppress "Received item" notifications for a short window after teleport.
    // The server always pushes COF/outfit updates post-teleport that look like new items.
    private volatile int _teleportSuppressUntilTicks; // Environment.TickCount value
    private Dictionary<UUID, InvTreeNode> _nodeCache = new();

    /// <summary>This account's cut/copy clipboard.</summary>
    public InvClipboard ItemClipboard => _instance.ItemClipboard;
    private Dictionary<UUID, string> _wornSlots = [];
    private readonly ConcurrentDictionary<uint, UUID> _attachmentObjects = new();

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _statusText = "Inventory";

    [ObservableProperty]
    private InvTreeNode? _selectedNode;

    [ObservableProperty]
    private string _itemName = string.Empty;

    [ObservableProperty]
    private string _itemDescription = string.Empty;

    [ObservableProperty]
    private string _itemType = string.Empty;

    [ObservableProperty]
    private string _itemCreator = string.Empty;

    [ObservableProperty]
    private bool _itemNoModify;

    [ObservableProperty]
    private bool _itemNoCopy;

    [ObservableProperty]
    private bool _itemNoTransfer;

    public ObservableCollection<InvTreeNode> RootNodes { get; } = [];
    public ObservableCollection<InventorySearchResult> SearchResults { get; } = [];

    /// <summary>Looks up the raw <see cref="InventoryBase"/> for a node UUID, or null if not found.</summary>
    public InventoryBase? TryGetInventoryBase(UUID id)
    {
        Inventory.TryGetValue(id, out InventoryBase? result);
        return result;
    }

    /// <summary>Returns the cached <see cref="InvTreeNode"/> for a given UUID, or null.</summary>
    public InvTreeNode? TryGetNode(UUID id)
    {
        _nodeCache.TryGetValue(id, out var node);
        return node;
    }

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private bool _hasActiveEditor;

    [ObservableProperty]
    private bool _hasActiveFilter;

    [ObservableProperty]
    private bool _hasSearchResults;

    // ── Action button visibility (bound to IsVisible in AXAML) ───────────────
    // Each reflects whether the action is meaningful for the currently selected item.

    /// <summary>True when the selected item can be worn or attached (wearable or object).</summary>
    [ObservableProperty] private bool _showWearActions;

    /// <summary>True when the selected item is a clothing layer that can be added on top (not bodypart/physics).</summary>
    [ObservableProperty] private bool _showWearAddAction;

    /// <summary>True when the selected item is a worn attachment that can be touched.</summary>
    [ObservableProperty] private bool _showTouchAction;

    /// <summary>True when the selected item is a landmark (SLURL copy / show on map).</summary>
    [ObservableProperty] private bool _showLandmarkActions;

    /// <summary>True when the selected object item is in the Trash and can be restored to the world.</summary>
    [ObservableProperty] private bool _showRestoreToWorld;

    /// <summary>True when the Delete action should be shown (hidden for worn links in COF).</summary>
    [ObservableProperty] private bool _showDeleteAction;

    // Suppresses "Received:" notifications while inventory is loading at login
    private bool _inventoryLoaded;

    partial void OnSearchTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            HasSearchResults = false;
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
    }

    [ObservableProperty]
    private InventorySortMode _currentSort = InventorySortMode.ByName;

    partial void OnCurrentSortChanged(InventorySortMode value)
    {
        Dispatcher.UIThread.Post(() => _ = RebuildTreeAsync());
    }

    [RelayCommand]
    private void SetSort(InventorySortMode mode) => CurrentSort = mode;

    public InventoryViewModel(RadegastInstanceAvalonia instance) : base(instance)
    {
        _wornSlots = BuildWornSlots();
        RegisterClientEvents(Client);

        // Build initial tree from whatever is in the store
        BuildTree();

        // Start background traversal to fetch all folder contents (follows legacy pattern)
        StartInventoryTraversal();
    }

    public override void Dispose()
    {
        _traversalCts?.Cancel();
        _traversalCts?.Dispose();
        lock (_itemBatchLock)
        {
            _itemReceivedBatchTimer?.Dispose();
            _itemReceivedBatchTimer = null;
        }
        base.Dispose();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
    }

    protected override void RegisterClientEvents(GridClient client)
    {
        client.Inventory.FolderUpdated += Inventory_FolderUpdated;
        client.Inventory.ItemReceived += Inventory_ItemReceived;
        client.Inventory.Store?.InventoryObjectAdded += Inventory_ObjectAdded;
        client.Inventory.Store?.InventoryObjectRemoved += Inventory_ObjectRemoved;
        client.Self.TeleportProgress += Self_TeleportProgress;
        client.Appearance.AppearanceSet += Appearance_AppearanceSet;
        client.Appearance.AgentWearablesReply += Appearance_AgentWearablesReply;
        client.Objects.ObjectUpdate += Objects_ObjectUpdate;
        client.Objects.KillObjects += Objects_KillObjects;
    }

    protected override void UnregisterClientEvents(GridClient client)
    {
        client.Inventory.FolderUpdated -= Inventory_FolderUpdated;
        client.Inventory.ItemReceived -= Inventory_ItemReceived;
        client.Inventory.Store?.InventoryObjectAdded -= Inventory_ObjectAdded;
        client.Inventory.Store?.InventoryObjectRemoved -= Inventory_ObjectRemoved;
        client.Self.TeleportProgress -= Self_TeleportProgress;
        client.Appearance.AppearanceSet -= Appearance_AppearanceSet;
        client.Appearance.AgentWearablesReply -= Appearance_AgentWearablesReply;
        client.Objects.ObjectUpdate -= Objects_ObjectUpdate;
        client.Objects.KillObjects -= Objects_KillObjects;
    }

    protected override void OnClientChanged(GridClient oldClient, GridClient newClient)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _ = RebuildTreeAsync();
            StartInventoryTraversal();
        });
    }

    #region Tree Building

    private void BuildTree()
    {
        _nodeCache.Clear();
        RootNodes.Clear();
        var root = Inventory.RootFolder;
        if (root == null)
        {
            StatusText = "Inventory not loaded";
            return;
        }

        var rootNode = CreateNode(root);
        rootNode.IsExpanded = true;
        RootNodes.Add(rootNode);

        // Add Library root immediately below My Inventory
        AddLibraryNode();

        int itemCount = CountTreeItems();
        StatusText = $"Inventory ({itemCount} items)";
    }

    private void AddLibraryNode()
    {
        var libRootNode = Inventory.LibraryRootNode;
        if (libRootNode?.Data is InventoryFolder libFolder)
        {
            var libNode = CreateNode(libFolder, isLibrary: true);
            libNode.IsExpanded = false;
            RootNodes.Add(libNode);
        }
    }

    /// <summary>Items in the user's own inventory tree, excluding folders and the library.</summary>
    private int CountTreeItems()
    {
        int count = 0;
        foreach (var node in _nodeCache.Values)
        {
            if (!node.IsFolder && !node.IsLibrary) count++;
        }
        return count;
    }

    /// <summary>Rebuilds only the library branch, keeping which of its folders were expanded.</summary>
    private void RebuildLibraryNode()
    {
        if (_changedDuringRebuild != null) _rebuildLibraryAfterSwap = true;

        var expandedIds = new HashSet<UUID>();
        for (int i = RootNodes.Count - 1; i >= 0; i--)
        {
            var node = RootNodes[i];
            if (!node.IsLibrary) continue;

            CollectExpanded(node, expandedIds);
            _nodeCache.Remove(node.ItemId);
            RemoveChildrenFromCache(node);
            RootNodes.RemoveAt(i);
        }

        AddLibraryNode();

        foreach (var id in expandedIds)
        {
            if (_nodeCache.TryGetValue(id, out var n))
                n.IsExpanded = true;
        }
    }

    private static void CollectExpanded(InvTreeNode node, HashSet<UUID> expandedIds)
    {
        if (node.IsExpanded) expandedIds.Add(node.ItemId);
        foreach (var child in node.Children)
            CollectExpanded(child, expandedIds);
    }

    private InvTreeNode CreateNode(InventoryBase item, bool isLibrary = false) =>
        CreateNode(item, isLibrary, _nodeCache, _wornSlots, CurrentSort);

    /// <summary>
    /// Builds the node for an item and, for a folder, everything below it, registering each
    /// node in <paramref name="cache"/>. Touches no view model state, so it can run off the
    /// UI thread against a cache that is not yet in use.
    /// </summary>
    private InvTreeNode CreateNode(InventoryBase item, bool isLibrary,
        Dictionary<UUID, InvTreeNode> cache, Dictionary<UUID, string> wornSlots, InventorySortMode sort)
    {
        var asInvItem = item as InventoryItem;
        bool isLink = asInvItem?.IsLink() == true;
        UUID linkedId = isLink ? asInvItem!.AssetUUID : UUID.Zero;
        bool isWorn = wornSlots.ContainsKey(item.UUID)
                   || (isLink && wornSlots.ContainsKey(linkedId));
        string wornSlot = wornSlots.TryGetValue(item.UUID, out var ws) ? ws
                        : (isLink && wornSlots.TryGetValue(linkedId, out var ls)) ? ls
                        : string.Empty;

        var folderKind = item is InventoryFolder f ? f.PreferredType : FolderType.None;
        var marketplaceRole = item is InventoryFolder
            ? MarketplaceFolderClassifier.GetRole(item.UUID, Inventory)
            : MarketplaceFolderRole.None;

        var node = new InvTreeNode
        {
            Name = item.Name ?? "(unnamed)",
            ItemId = item.UUID,
            IsFolder = item is InventoryFolder,
            FolderKind = folderKind,
            MarketplaceRole = marketplaceRole,
            IsLibrary = isLibrary,
            TypeName = GetInventoryTypeName(item),
            IsWorn = isWorn,
            WornSlot = wornSlot,
            IsLink = isLink,
            LinkTargetId = linkedId
        };

        cache[item.UUID] = node;

        if (item is InventoryFolder folder)
        {
            var contents = Inventory.GetContents(folder.UUID);
            foreach (var child in SortContents(contents, sort))
            {
                var childNode = CreateNode(child, isLibrary, cache, wornSlots, sort);
                childNode.Parent = node;
                node.Children.Add(childNode);
            }
        }

        return node;
    }

    public static string GetInventoryTypeName(InventoryBase item)
    {
        return item switch
        {
            InventoryFolder    => "Folder",
            InventoryNotecard  => "Notecard",
            InventoryTexture   => "Texture",
            InventoryLSL       => "Script",
            InventoryWearable w => w.WearableType.ToString(),
            InventoryAttachment => "Attachment",
            InventoryObject    => "Object",
            InventorySound     => "Sound",
            InventoryAnimation => "Animation",
            InventoryGesture   => "Gesture",
            InventoryLandmark  => "Landmark",
            InventoryCallingCard => "Calling Card",
            InventorySnapshot  => "Snapshot",
            InventoryMaterial  => "Material",
            InventorySettings  => "Settings",
            _                  => "Item"
        };
    }

    // Convenience alias used by ItemPropertiesViewModel
    public static string GetTypeName(InventoryItem item) => GetInventoryTypeName(item);

    #endregion

    #region Selection

    private InvTreeNode? _trackedNode;

    partial void OnSelectedNodeChanged(InvTreeNode? value)
    {
        // Unsubscribe from the previously tracked node's property changes.
        if (_trackedNode != null)
            _trackedNode.PropertyChanged -= SelectedNode_PropertyChanged;
        _trackedNode = value;
        if (value != null)
            value.PropertyChanged += SelectedNode_PropertyChanged;

        if (value == null)
        {
            ItemName = string.Empty;
            ItemDescription = string.Empty;
            ItemType = string.Empty;
            ItemCreator = string.Empty;
            ItemNoModify   = false;
            ItemNoCopy     = false;
            ItemNoTransfer = false;
            ShowWearActions    = false;
            ShowWearAddAction  = false;
            ShowTouchAction    = false;
            ShowLandmarkActions = false;
            ShowRestoreToWorld = false;
            ShowDeleteAction   = false;
            return;
        }

        ItemName = value.Name;
        ItemType = value.TypeName;

        // Look up the actual item from the inventory store
        Inventory.TryGetValue<InventoryItem>(value.ItemId, out var invItem);

        if (invItem != null)
        {
            ItemDescription = invItem.Description ?? string.Empty;
            ItemCreator = _instance.Names.Get(invItem.CreatorID);

            ItemNoModify   = (invItem.Permissions.OwnerMask & PermissionMask.Modify)   == 0;
            ItemNoCopy     = (invItem.Permissions.OwnerMask & PermissionMask.Copy)     == 0;
            ItemNoTransfer = (invItem.Permissions.OwnerMask & PermissionMask.Transfer) == 0;
        }
        else
        {
            ItemDescription = string.Empty;
            ItemCreator = string.Empty;
            ItemNoModify   = false;
            ItemNoCopy     = false;
            ItemNoTransfer = false;
        }

        // Action button visibility
        bool isWearable = invItem is InventoryWearable;
        bool isObject   = invItem is InventoryObject or InventoryAttachment;
        bool isLandmark = invItem is InventoryLandmark;
        bool isInCof    = !value.IsFolder && invItem != null && IsCofItem(value);
        bool isInTrash  = !value.IsFolder && IsInsideTrash(value);

        // Hide Wear/WearAdd for items whose parent is COF — matches SL viewer isCOFFolder() guard
        ShowWearActions   = !value.IsFolder && (isWearable || isObject) && !isInCof;
        ShowWearAddAction = !value.IsFolder && !isInCof && (
            isObject ||
            (isWearable && invItem is InventoryWearable w &&
             w.AssetType != AssetType.Bodypart && w.WearableType != WearableType.Physics));
        ShowTouchAction    = !value.IsFolder && isObject && value.IsWorn;
        ShowLandmarkActions = !value.IsFolder && isLandmark;
        // Restore to World: only for object items sitting in the Trash
        ShowRestoreToWorld = isInTrash && isObject;
        // Hide Delete for worn links in COF (SL viewer: "Don't allow delete as a direct option from COF folder")
        ShowDeleteAction   = !(isInCof && value.IsLink && value.IsWorn);

        OpenItemCommand.NotifyCanExecuteChanged();

        if (CanOpenItem())
            OpenItem();
    }

    private void SelectedNode_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // IsWorn toggling changes whether Touch is relevant.
        if (e.PropertyName is nameof(InvTreeNode.IsWorn) && SelectedNode != null)
        {
            Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var item);
            bool isObject = item is InventoryObject or InventoryAttachment;
            ShowTouchAction = !SelectedNode.IsFolder && isObject && SelectedNode.IsWorn;
        }
    }

    #endregion

    #region Commands

    [RelayCommand]
    private void RefreshInventory()
    {
        // Mark all folders as needing update so traversal re-fetches
        if (Inventory.RootNode != null)
        {
            MarkAllNeedsUpdate(Inventory.RootNode);
        }
        _ = RebuildTreeAsync();
        StartInventoryTraversal();
        _instance.ShowNotificationInChat("Refreshing inventory...");
    }

    [RelayCommand]
    private async Task SearchInventory()
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return;
        HasActiveFilter = false;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        IsSearching = true;
        SearchResults.Clear();
        var searchLower = SearchText.ToLowerInvariant();

        try
        {
            var results = await Task.Run(() =>
            {
                var found = new List<InventorySearchResult>();
                SearchNode(Inventory.RootNode, searchLower, found, token);
                return found;
            }, token);

            if (token.IsCancellationRequested) return;

            foreach (var result in results)
            {
                SearchResults.Add(result);
            }

            StatusText = $"Found {SearchResults.Count} items matching '{SearchText}'";
            HasSearchResults = SearchResults.Count > 0;
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsSearching = false;
        }
    }

    private void SearchNode(InventoryNode? node, string searchLower, List<InventorySearchResult> results, CancellationToken token)
    {
        if (node == null || token.IsCancellationRequested) return;

        if (node.Data is InventoryItem item)
        {
            bool nameMatch = item.Name?.ToLowerInvariant().Contains(searchLower) == true;
            bool descMatch = item.Description?.ToLowerInvariant().Contains(searchLower) == true;

            if (nameMatch || descMatch)
            {
                results.Add(new InventorySearchResult(
                    item.UUID,
                    item.Name ?? "(unnamed)",
                    GetInventoryTypeName(item),
                    item.ParentUUID));
            }
        }

        if (node.Nodes == null) return;

        List<InventoryNode> children;
        try
        {
            children = node.Nodes.Values.ToList();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            SearchNode(child, searchLower, results, token);
        }
    }

    [RelayCommand]
    private void WearItem()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;

        if (invItem is InventoryWearable || invItem is InventoryObject)
        {
            if (_instance.COF != null)
            {
                // Matches SL "Wear" semantics:
                //   Wearables (all types including layerable clothing) → replace=true:
                //     replaces the existing item(s) of the same wearable type.
                //     Bodyparts and Physics are replace-only by definition.
                //   Attachments (InventoryObject) → replace=false:
                //     additive by default, matching SL's InventoryAddAttachmentBehavior=false.
                //     Use WearAtPoint to explicitly replace at a given point.
                bool replace = invItem is not InventoryObject;
                _ = _instance.COF.AddToOutfitAsync(invItem, replace, CancellationToken.None);
                VelesNotificationService.Show("Outfit", $"Wearing {invItem.Name}...");
            }
            else
            {
                VelesNotificationService.Show("Outfit", "Outfit manager not available yet.");
            }
        }
    }

    /// <summary>
    /// Adds a clothing layer on top of existing layers without replacing them, or adds an
    /// attachment additively. Matches SL's "Wear Add" (wear_add) action.
    /// No-op for bodyparts and Physics which cannot be layered.
    /// </summary>
    [RelayCommand]
    private void WearAddItem()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;

        if (invItem is InventoryWearable wearable)
        {
            // Bodyparts and Physics cannot be layered — use Wear (replace) instead.
            if (wearable.AssetType == AssetType.Bodypart || wearable.WearableType == WearableType.Physics)
                return;
        }
        else if (invItem is not InventoryObject)
        {
            return;
        }

        if (_instance.COF != null)
        {
            _ = _instance.COF.AddToOutfitAsync(invItem, false, CancellationToken.None);
            VelesNotificationService.Show("Outfit", $"Adding {invItem.Name}...");
        }
        else
        {
            VelesNotificationService.Show("Outfit", "Outfit manager not available yet.");
        }
    }

    [RelayCommand]
    private void GiveItem()
    {
        if (SelectedNode == null) return;
        if (!Inventory.TryGetValue(SelectedNode.ItemId, out InventoryBase? invItem)) return;

        _instance.ShowAvatarPicker("Give Item To", entry =>
        {
            if (invItem is InventoryFolder folder)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Client.Inventory.GiveFolderAsync(folder.UUID, folder.Name, entry.Id, true);
                        _instance.ShowNotificationInChat($"Offered folder '{folder.Name}' to {entry.Name}.");
                    }
                    catch (Exception ex)
                    {
                        _instance.ShowNotificationInChat($"Failed to give '{folder.Name}': {ex.Message}");
                    }
                });
            }
            else if (invItem is InventoryItem item)
            {
                Client.Inventory.GiveItem(item.UUID, item.Name, item.AssetType, entry.Id, true);
                _instance.ShowNotificationInChat($"Offered '{item.Name}' to {entry.Name}.");
            }
        });
    }

    [RelayCommand]
    private async Task DeleteItem()
    {
        if (SelectedNode == null) return;
        if (SelectedNode.IsFolder && (IsProtectedFolder(SelectedNode) || IsRootSystemFolder(SelectedNode)))
        {
            _instance.ShowNotificationInChat($"Cannot delete the '{SelectedNode.Name}' system folder.");
            return;
        }

        if (!SelectedNode.IsFolder && SelectedNode.IsWorn)
        {
            _instance.ShowNotificationInChat($"Cannot delete '{SelectedNode.Name}' while it is being worn.");
            return;
        }

        Inventory.TryGetValue(SelectedNode.ItemId, out InventoryBase? invItem);

        if (invItem != null)
        {
            var trashId = Client.Inventory.FindFolderForType(FolderType.Trash);
            var node = SelectedNode;
            try
            {
                if (invItem is InventoryFolder)
                    await Client.Inventory.MoveFolderAsync(invItem.UUID, trashId);
                else
                    await Client.Inventory.MoveItemAsync(invItem.UUID, trashId, invItem.Name);

                _instance.ShowNotificationInChat($"Moved {invItem.Name} to trash.");

                // Remove from current parent and refresh trash
                node.Parent?.Children.Remove(node);
                RefreshFolderNode(trashId);
            }
            catch (Exception ex)
            {
                _instance.ShowNotificationInChat($"Failed to delete {invItem.Name}: {ex.Message}");
            }
        }
    }

    [RelayCommand]
    private void ExpandFolder()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;

        // Request folder contents from server
        _ = Client.Inventory.RequestFolderContentsAsync(
            SelectedNode.ItemId, Client.Self.AgentID,
            true, true, InventorySortOrder.ByDate);
    }

    [RelayCommand]
    private void ExpandAll()
    {
        foreach (var node in _nodeCache.Values)
            if (node.IsFolder) node.IsExpanded = true;
    }

    [RelayCommand]
    private void CollapseAll()
    {
        foreach (var node in _nodeCache.Values)
            node.IsExpanded = false;
        if (RootNodes.Count > 0)
            RootNodes[0].IsExpanded = true;
    }

    public event EventHandler<InventoryEditorRequestedEventArgs>? EditorRequested;

    [RelayCommand(CanExecute = nameof(CanOpenItem))]
    private void OpenItem()
    {
        if (SelectedNode == null) return;

        // Folder: show folder detail panel
        if (SelectedNode.IsFolder)
        {
            if (!Inventory.TryGetValue<InventoryFolder>(SelectedNode.ItemId, out var folderItem)) return;
            var folderVm = new FolderViewModel(_instance, folderItem, SelectedNode);
            HasActiveEditor = true;
            EditorRequested?.Invoke(this, new InventoryEditorRequestedEventArgs(folderItem, folderVm));
            return;
        }

        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;

        ObservableObject editorVm;
        if (invItem is InventoryLSL lslItem)
            editorVm = new ScriptEditorViewModel(_instance, lslItem);
        else if (invItem is InventoryNotecard ncItem)
            editorVm = new NotecardViewModel(_instance, ncItem);
        else if (invItem is InventoryTexture texItem)
            editorVm = new TextureViewerViewModel(_instance, texItem);
        else if (invItem is InventorySnapshot snapItem)
            editorVm = new TextureViewerViewModel(_instance, snapItem);
        else if (invItem is InventoryLandmark lmItem)
            editorVm = new LandmarkViewModel(_instance, lmItem);
        else if (invItem is InventoryCallingCard cardItem)
            editorVm = new CallingCardViewModel(_instance, cardItem);
        else if (invItem is InventorySound sndItem)
            editorVm = new SoundViewModel(_instance, sndItem);
        else if (invItem is InventoryGesture gestItem)
            editorVm = new GestureViewModel(_instance, gestItem);
        else if (invItem is InventoryAnimation animItem)
            editorVm = new AnimationViewModel(_instance, animItem);
        else if (invItem is InventoryWearable wearItem)
            editorVm = new WearableViewModel(_instance, wearItem);
        else if (invItem is InventoryObject || invItem is InventoryAttachment)
            editorVm = new ObjectViewModel(_instance, invItem);
        else if (invItem is InventoryMaterial matItem)
            editorVm = new MaterialViewModel(_instance, matItem);
        else if (invItem is InventorySettings settItem)
            editorVm = new SettingsViewModel(_instance, settItem);
        else
            return;

        HasActiveEditor = true;
        EditorRequested?.Invoke(this, new InventoryEditorRequestedEventArgs(invItem, editorVm));
    }

    private bool CanOpenItem()
    {
        if (SelectedNode == null) return false;
        if (SelectedNode.IsFolder) return true;   // Show folder panel
        return SelectedNode.TypeName is "Script" or "Notecard" or
               "Texture" or "Snapshot" or "Landmark" or "Calling Card" or
               "Sound" or "Gesture" or "Animation" or "Object" or "Attachment" or
               "Material" or "Settings" ||
               IsWearableTypeName(SelectedNode.TypeName);
    }

    private static bool IsWearableTypeName(string typeName) => typeName is
        "Shape" or "Skin" or "Hair" or "Eyes" or "Shirt" or "Pants" or
        "Shoes" or "Socks" or "Jacket" or "Gloves" or "Undershirt" or
        "Underpants" or "Skirt" or "Alpha" or "Tattoo" or "Physics" or "Universal";

    // ── Double-click default action ──────────────────────────────────────────

    public void ExecuteDefaultAction()
    {
        if (SelectedNode == null) return;

        if (SelectedNode.IsFolder)
        {
            SelectedNode.IsExpanded = !SelectedNode.IsExpanded;
            return;
        }

        // Library items: open viewable types, rez objects — no wear/attach
        if (SelectedNode.IsLibrary)
        {
            if (SelectedNode.TypeName == "Object")
                RezObject();
            else if (CanOpenItem())
                OpenItem();
            return;
        }

        switch (SelectedNode.TypeName)
        {
            case "Landmark":
                TeleportToLandmark();
                break;
            case "Object":
            case "Attachment":
                // Matches SL LLObjectBridge::openItem(): attach if unworn, detach if worn.
                if (SelectedNode.IsWorn)
                    RemoveFromOutfit();
                else
                    WearItem();
                break;
            case "Material":
            case "Settings":
                if (CanOpenItem()) OpenItem();
                break;
            case "Gesture":
            case "Animation":
            case "Notecard":
            case "Script":
            case "Texture":
            case "Snapshot":
            case "Sound":
            case "Calling Card":
                if (CanOpenItem()) OpenItem();
                break;
            default:
                // Wearables: wear on double-click, remove if already worn
                if (IsWearableTypeName(SelectedNode.TypeName))
                {
                    if (SelectedNode.IsWorn)
                        RemoveFromOutfit();
                    else
                        WearItem();
                }
                break;
        }
    }

    public bool TrySelectNode(UUID itemId)
    {
        if (_nodeCache.TryGetValue(itemId, out var node))
        {
            SelectedNode = node;
            return true;
        }
        return false;
    }

    // ── Rename ───────────────────────────────────────────────────────────────

    /// Called from code-behind after the rename dialog is confirmed.
    public async Task CommitRenameAsync(string newName)
    {
        if (SelectedNode == null) return;
        newName = newName.Trim();
        if (string.IsNullOrEmpty(newName)) return;

        var node = SelectedNode;
        if (node.IsFolder)
        {
            if (!Inventory.TryGetValue<InventoryFolder>(node.ItemId, out var folder)) return;
            node.Name = newName;
            // Pass FolderType.None to avoid AIS rejecting a type change (400 Bad Request)
            Client.Inventory.UpdateFolderProperties(folder.UUID, folder.ParentUUID, newName, FolderType.None);
        }
        else
        {
            if (!Inventory.TryGetValue<InventoryItem>(node.ItemId, out var item)) return;
            item.Name = newName;
            node.Name = newName;
            await Client.Inventory.MoveItemAsync(item.UUID, item.ParentUUID, newName);
        }

        ItemName = newName;
    }

    // ── Landmark ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private void TeleportToLandmark()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryLandmark>(SelectedNode.ItemId, out var lm)) return;
        Client.Self.RequestTeleport(lm.AssetUUID);
        _instance.ShowNotificationInChat($"Teleporting to {lm.Name}...");
    }

    /// <summary>
    /// Copies a secondlife:// SLURL for this landmark to the clipboard.
    /// Requires the landmark asset to be downloaded and the region handle resolved.
    /// </summary>
    [RelayCommand]
    private void CopyLandmarkSlurl()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryLandmark>(SelectedNode.ItemId, out var lm)) return;

        _ = Task.Run(async () =>
        {
            var asset = await Client.Assets.RequestAssetAsync(lm!.AssetUUID, AssetType.Landmark, true);
            if (asset is not AssetLandmark decoded) return;
            decoded.Decode();

            Client.Grid.RegionHandleReply += HandleSlurlRegionReply;
            Client.Grid.RequestRegionHandle(decoded.RegionID);

            void HandleSlurlRegionReply(object? sender, RegionHandleReplyEventArgs e)
            {
                if (e.RegionID != decoded.RegionID) return;
                Client.Grid.RegionHandleReply -= HandleSlurlRegionReply;

                string regionName = "Unknown";
                if (Client.Grid.RegionsByHandleReadOnly.TryGetValue(e.RegionHandle, out var region))
                    regionName = region.Name;

                var pos = decoded.Position;
                var slurl = $"secondlife://{Uri.EscapeDataString(regionName)}/{(int)pos.X}/{(int)pos.Y}/{(int)pos.Z}";

                Dispatcher.UIThread.Post(async () =>
                {
                    if (TopLevel != null)
                        await TopLevel.SetTextAsync(slurl);
                    _instance.ShowNotificationInChat($"SLURL copied: {slurl}");
                });
            }
        });
    }

    /// <summary>Shows the selected landmark on the World Map tab.</summary>
    [RelayCommand]
    private void ShowLandmarkOnMap()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryLandmark>(SelectedNode.ItemId, out var lm)) return;
        _instance.ShowLandmarkOnMap(lm.Name, lm.AssetUUID);
    }

    // ── Gestures ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private void PlayGesture()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryGesture>(SelectedNode.ItemId, out var gesture)) return;
        _ = Client.Self.PlayGestureAsync(gesture.AssetUUID);
    }

    [RelayCommand]
    private void ToggleGesture()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryGesture>(SelectedNode.ItemId, out var gesture)) return;

        var node = SelectedNode;
        if (node.IsWorn)
        {
            Client.Self.DeactivateGesture(gesture.UUID);
            node.IsWorn   = false;
            node.WornSlot = string.Empty;
            _wornSlots.Remove(gesture.UUID);
        }
        else
        {
            Client.Self.ActivateGesture(gesture.UUID, gesture.AssetUUID);
            node.IsWorn   = true;
            node.WornSlot = "Active";
            _wornSlots[gesture.UUID] = "Active";
        }
        // Refresh after a short delay to sync with server response
        _ = Task.Delay(500).ContinueWith(t => RefreshAllWornState());
    }

    // ── Create items ─────────────────────────────────────────────────────────

    [RelayCommand]
    private void CreateFolder()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryFolder>(SelectedNode.ItemId, out var folder)
            || !CanCreateInFolder(folder.PreferredType))
        {
            _instance.ShowNotificationInChat("Cannot create items in this folder.");
            return;
        }
        Client.Inventory.CreateFolder(SelectedNode.ItemId, "New Folder");
    }

    [RelayCommand]
    private void CreateNotecard()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryFolder>(SelectedNode.ItemId, out var folder)
            || !CanCreateInFolder(folder.PreferredType))
        {
            _instance.ShowNotificationInChat("Cannot create items in this folder.");
            return;
        }
        var folderId = SelectedNode.ItemId;
        _ = Task.Run(async () =>
            await Client.Inventory.CreateItemAsync(
                folderId, "New Notecard", string.Empty,
                AssetType.Notecard, UUID.Random(), InventoryType.Notecard,
                PermissionMask.All));
    }

    [RelayCommand]
    private void CreateScript()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryFolder>(SelectedNode.ItemId, out var folder)
            || !CanCreateInFolder(folder.PreferredType))
        {
            _instance.ShowNotificationInChat("Cannot create items in this folder.");
            return;
        }
        var folderId = SelectedNode.ItemId;
        _ = Task.Run(async () =>
            await Client.Inventory.CreateItemAsync(
                folderId, "New Script", string.Empty,
                AssetType.LSLText, UUID.Random(), InventoryType.LSL,
                PermissionMask.All));
    }

    // ── Trash ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Asks the user to confirm a destructive action: title, message, confirm button text.
    /// Set by the view. While unset, actions that need confirmation do not run.
    /// </summary>
    public Func<string, string, string, Task<bool>>? ConfirmAsync { get; set; }

    [RelayCommand]
    private async Task EmptyTrash()
    {
        if (ConfirmAsync == null) return;
        if (!await ConfirmAsync(
                "Empty Trash",
                "Permanently delete everything in the Trash? This cannot be undone.",
                "Empty Trash"))
            return;

        var trashId = Client.Inventory.FindFolderForType(FolderType.Trash);
        await Client.Inventory.EmptyTrashAsync();
        if (_nodeCache.TryGetValue(trashId, out var trashNode))
        {
            RemoveChildrenFromCache(trashNode);
            trashNode.Children.Clear();
        }
        _instance.ShowNotificationInChat("Trash emptied.");
    }

    [RelayCommand]
    private async Task EmptyFolder()
    {
        var folder = SelectedNode;
        if (folder == null || !folder.IsFolder) return;
        if (IsProtectedFolder(folder))
        {
            _instance.ShowNotificationInChat($"Cannot empty the '{folder.Name}' system folder.");
            return;
        }
        var children = folder.Children.ToList();
        var trashId = Client.Inventory.FindFolderForType(FolderType.Trash);
        foreach (var child in children)
        {
            Inventory.TryGetValue(child.ItemId, out InventoryBase? inv);
            if (inv == null) continue;
            try
            {
                if (child.IsFolder)
                    await Client.Inventory.MoveFolderAsync(child.ItemId, trashId);
                else
                    await Client.Inventory.MoveItemAsync(child.ItemId, trashId, inv.Name);
            }
            catch (Exception ex)
            {
                _instance.ShowNotificationInChat($"Failed to move {inv.Name}: {ex.Message}");
            }
        }
        foreach (var child in children)
        {
            _nodeCache.Remove(child.ItemId);
            folder.Children.Remove(child);
        }
        RefreshFolderNode(trashId);
        _instance.ShowNotificationInChat($"Emptied folder {folder.Name}.");
    }

    [RelayCommand]
    private async Task RestoreFromTrash()
    {
        if (SelectedNode == null) return;
        var lostFoundId = Client.Inventory.FindFolderForType(FolderType.LostAndFound);
        var node = SelectedNode;
        try
        {
            if (node.IsFolder)
                await Client.Inventory.MoveFolderAsync(node.ItemId, lostFoundId);
            else
            {
                if (!Inventory.TryGetValue<InventoryItem>(node.ItemId, out var item)) return;
                await Client.Inventory.MoveItemAsync(node.ItemId, lostFoundId, item.Name);
            }
            node.Parent?.Children.Remove(node);
            RefreshFolderNode(lostFoundId);
            _instance.ShowNotificationInChat($"Restored {node.Name} to Lost and Found.");
        }
        catch (Exception ex)
        {
            _instance.ShowNotificationInChat($"Failed to restore {node.Name}: {ex.Message}");
        }
    }

    // ── Clipboard ────────────────────────────────────────────────────────────

    [RelayCommand]
    private void CutItem()
    {
        if (SelectedNode == null) return;
        if (SelectedNode.IsFolder && (IsProtectedFolder(SelectedNode) || IsRootSystemFolder(SelectedNode)))
        {
            _instance.ShowNotificationInChat($"Cannot cut the '{SelectedNode.Name}' system folder.");
            return;
        }
        ItemClipboard.Cut(SelectedNode.ItemId, SelectedNode.Name, SelectedNode.IsFolder);
        VelesNotificationService.Show("Inventory", $"Cut: {SelectedNode.Name}");
    }

    [RelayCommand]
    private void CopyItem()
    {
        if (SelectedNode == null) return;
        if (!SelectedNode.IsFolder && !CanCopyItem(SelectedNode))
        {
            _instance.ShowNotificationInChat($"'{SelectedNode.Name}' cannot be copied (no-copy permissions).");
            return;
        }
        ItemClipboard.Copy(SelectedNode.ItemId, SelectedNode.Name, SelectedNode.IsFolder);
        VelesNotificationService.Show("Inventory", $"Copied: {SelectedNode.Name}");
    }

    [RelayCommand]
    private void CopyToInventory()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var libItem)) return;

        // Find the default folder for this asset type in the user's inventory
        var destFolderId = Client.Inventory.FindFolderForType(libItem.AssetType);
        if (destFolderId == UUID.Zero)
            destFolderId = Client.Inventory.FindFolderForType(AssetType.Unknown);

        _ = Task.Run(async () =>
        {
            var copied = await Client.Inventory.RequestCopyItemAsync(
                libItem.UUID, destFolderId, libItem.Name, Client.Self.AgentID);
            if (copied != null)
                _instance.ShowNotificationInChat($"Copied '{libItem.Name}' to inventory.");
            else
                _instance.ShowNotificationInChat($"Failed to copy '{libItem.Name}' to inventory.");
        });
    }

    [RelayCommand]
    private async Task PasteItem()
    {
        if (!ItemClipboard.HasContent) return;

        // Destination: selected folder, or parent of selected item
        var destNode = SelectedNode;
        if (destNode == null) return;
        if (!destNode.IsFolder) destNode = destNode.Parent;
        if (destNode == null) return;

        if (!CanAcceptInFolder(destNode, ItemClipboard.ItemId, ItemClipboard.IsFolder))
        {
            _instance.ShowNotificationInChat($"Cannot paste '{ItemClipboard.ItemName}' into '{destNode.Name}'.");
            return;
        }

        if (!Inventory.TryGetValue<InventoryFolder>(destNode.ItemId, out var destFolder)) return;

        if (ItemClipboard.Mode == InvClipboardMode.Cut)
        {
            var movedId   = ItemClipboard.ItemId;
            var movedName = ItemClipboard.ItemName;   // capture before Clear()
            var isFolder  = ItemClipboard.IsFolder;
            ItemClipboard.Clear();

            try
            {
                if (isFolder)
                    await Client.Inventory.MoveFolderAsync(movedId, destFolder.UUID);
                else
                    await Client.Inventory.MoveItemAsync(movedId, destFolder.UUID, movedName);

                // Update visual tree after success; defer Remove and Add into one dispatch
                // so Avalonia doesn't clamp the scroll offset between the two collection changes.
                var srcNode = FindNodeById(RootNodes, movedId);
                if (srcNode != null)
                {
                    var oldParent = srcNode.Parent;
                    var destNode2 = FindNodeById(RootNodes, destFolder.UUID);
                    srcNode.Parent = destNode2;
                    Dispatcher.UIThread.Post(() =>
                    {
                        oldParent?.Children.Remove(srcNode);
                        if (destNode2 != null)
                            destNode2.Children.Add(srcNode);
                    });
                }
                else
                {
                    RefreshFolderNode(destFolder.UUID);
                }
                _instance.ShowNotificationInChat($"Moved {movedName} to {destFolder.Name}");
            }
            catch (Exception ex)
            {
                _instance.ShowNotificationInChat($"Failed to move {movedName}: {ex.Message}");
            }
        }
        else if (ItemClipboard.Mode == InvClipboardMode.Copy)
        {
            if (ItemClipboard.IsFolder)
            {
                var srcFolderId = ItemClipboard.ItemId;
                var srcFolderName = ItemClipboard.ItemName;
                var destFolderId = destFolder.UUID;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await CopyFolderRecursiveAsync(srcFolderId, destFolderId, srcFolderName);
                        _instance.ShowNotificationInChat($"Copied folder '{srcFolderName}'.");
                    }
                    catch (Exception ex)
                    {
                        _instance.ShowNotificationInChat($"Failed to copy folder '{srcFolderName}': {ex.Message}");
                    }
                });
            }
            else
            {
                var copiedId   = ItemClipboard.ItemId;
                var copiedName = ItemClipboard.ItemName;
                _ = Task.Run(async () =>
                    await Client.Inventory.RequestCopyItemAsync(
                        copiedId, destFolder.UUID,
                        copiedName, Client.Self.AgentID));
            }
        }
    }

    /// <summary>
    /// Copies a folder server-side. The inventory protocol has no folder-copy operation, so this
    /// creates a new folder at the destination and recursively copies each child item/subfolder
    /// into it via RequestCopyItemAsync (matches Legacy Radegast's PerformClipboardOperation, extended
    /// to recurse into subfolders).
    /// </summary>
    private async Task CopyFolderRecursiveAsync(UUID sourceFolderId, UUID destParentId, string folderName)
    {
        var newFolderId = Client.Inventory.CreateFolder(destParentId, folderName, FolderType.None);
        await WaitForFolderOnServerAsync(destParentId, newFolderId).ConfigureAwait(false);

        if (!Inventory.TryGetValue<InventoryFolder>(sourceFolderId, out var sourceFolder)) return;

        foreach (var child in Inventory.GetContents(sourceFolder))
        {
            if (child is InventoryFolder childFolder)
                await CopyFolderRecursiveAsync(childFolder.UUID, newFolderId, childFolder.Name);
            else
                await Client.Inventory.RequestCopyItemAsync(child.UUID, newFolderId, child.Name, child.OwnerID);
        }
    }

    private const int NewFolderConfirmAttempts   = 10;
    private const int NewFolderConfirmIntervalMs = 400;

    /// <summary>
    /// Creating a folder gets no reply from the server, so this asks for the parent's contents
    /// until the new folder is listed. Returns false if it never appeared; callers carry on
    /// regardless, as a grid without the inventory capability cannot confirm at all.
    /// </summary>
    private async Task<bool> WaitForFolderOnServerAsync(UUID parentId, UUID folderId)
    {
        for (int attempt = 0; attempt < NewFolderConfirmAttempts; attempt++)
        {
            await Task.Delay(NewFolderConfirmIntervalMs).ConfigureAwait(false);
            try
            {
                var contents = await Client.Inventory.RequestFolderContentsAsync(
                    parentId, Client.Self.AgentID, true, true, InventorySortOrder.ByName).ConfigureAwait(false);
                if (contents.Any(c => c.UUID == folderId)) return true;
            }
            catch (Exception ex)
            {
                Logger.Debug($"Could not check whether new folder {folderId} exists yet.", ex, Client);
            }
        }

        Logger.Warn($"The grid did not list new folder {folderId} within " +
                    $"{NewFolderConfirmAttempts * NewFolderConfirmIntervalMs / 1000} seconds; continuing anyway.", Client);
        return false;
    }

    [RelayCommand]
    private void PasteLinkItem()
    {
        if (!ItemClipboard.HasContent || ItemClipboard.IsFolder) return;

        var destNode = SelectedNode;
        if (destNode == null) return;
        if (!destNode.IsFolder) destNode = destNode.Parent;
        if (destNode == null) return;

        if (!CanAcceptInFolder(destNode, ItemClipboard.ItemId, false, asLink: true))
        {
            _instance.ShowNotificationInChat($"Cannot create a link in '{destNode.Name}'.");
            return;
        }

        if (!Inventory.TryGetValue<InventoryFolder>(destNode.ItemId, out var destFolder)) return;
        if (!Inventory.TryGetValue<InventoryItem>(ItemClipboard.ItemId, out var srcItem)) return;

        _ = Task.Run(async () =>
        {
            var created = await Client.Inventory.CreateLinkAsync(
                destFolder.UUID, srcItem.UUID, srcItem.Name, string.Empty,
                srcItem.InventoryType, UUID.Random());
            if (created != null)
                _instance.ShowNotificationInChat($"Link to {srcItem.Name} created.");
        });
    }

    // ── Copy Asset UUID ───────────────────────────────────────────────────────

    [RelayCommand]
    private async Task CopyAssetUUID()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        var clipboard = TopLevel;
        if (clipboard == null) return;

        var assetId = UUID.Zero;
        if (TryGetInventoryBase(SelectedNode.ItemId) is InventoryItem item)
        {
            if (item.IsLink())
            {
                // For a link, AssetUUID holds the target inventory item UUID — resolve it.
                if (TryGetInventoryBase(item.ResolvedItemID) is InventoryItem target)
                    assetId = target.AssetUUID;
            }
            else
            {
                assetId = item.AssetUUID;
            }
        }

        if (assetId == UUID.Zero) return;
        await clipboard.SetTextAsync(assetId.ToString());
        _instance.ShowNotificationInChat($"Asset UUID copied: {assetId}");
    }

    // TopLevel reference set by the code-behind so we can access the system clipboard
    public IClipboard? TopLevel { get; set; }

    // ── Rez Object ───────────────────────────────────────────────────────────

    [RelayCommand]
    private void RezObject()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;
        if (invItem.AssetType != AssetType.Object) return;

        var sim = Client.Network.CurrentSim;
        if (sim == null) return;
        var pos = Client.Self.SimPosition + Client.Self.Movement.Camera.AtAxis * 2.0f;
        Client.Inventory.RequestRezFromInventory(sim, Quaternion.Identity, pos, invItem);
        _instance.ShowNotificationInChat($"Rezzing {invItem.Name}...");
    }

    // ── Restore to World ─────────────────────────────────────────────────────

    /// <summary>
    /// Rez a trashed object back to the world at its last known position.
    /// Sends the <c>RezRestoreToWorld</c> packet — mirrors SL viewer <c>LLItemBridge::restoreToWorld()</c>.
    /// </summary>
    [RelayCommand]
    private void RestoreToWorld()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;
        if (invItem.AssetType != AssetType.Object) return;

        var sim = Client.Network.CurrentSim;
        if (sim == null) return;
        Client.Inventory.RequestRestoreRezFromInventory(sim, invItem, UUID.Random());
        _instance.ShowNotificationInChat($"Restoring {invItem.Name} to world...");
    }

    // ── Create Link ───────────────────────────────────────────────────────────

    [RelayCommand]
    private void CreateLink()
    {
        if (SelectedNode == null || SelectedNode.IsFolder || SelectedNode.IsLink) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var srcItem)) return;

        // Create link in same folder as the source item
        _ = Task.Run(async () =>
        {
            var created = await Client.Inventory.CreateLinkAsync(
                srcItem.ParentUUID, srcItem.UUID, srcItem.Name, string.Empty,
                srcItem.InventoryType, UUID.Random());
            if (created != null)
                _instance.ShowNotificationInChat($"Link to {srcItem.Name} created.");
        });
    }

    // ── Move to folder (drag-drop target) ────────────────────────────────────

    /// <summary>Moves or copies <paramref name="node"/> into <paramref name="targetFolderNode"/>.</summary>
    public async Task MoveNodeToFolder(InvTreeNode node, InvTreeNode targetFolderNode)
    {
        if (!targetFolderNode.IsFolder) return;
        // Prevent moving a folder into itself or one of its own subfolders
        if (node.IsFolder && IsAncestorOrSelf(node, targetFolderNode))
        {
            _instance.ShowNotificationInChat($"Cannot move '{node.Name}' into its own subfolder.");
            return;
        }
        if (node.IsFolder && (IsProtectedFolder(node) || IsRootSystemFolder(node)))
        {
            _instance.ShowNotificationInChat($"Cannot move the '{node.Name}' system folder.");
            return;
        }
        if (!CanAcceptInFolder(targetFolderNode, node.ItemId, node.IsFolder))
        {
            _instance.ShowNotificationInChat($"Cannot move '{node.Name}' to '{targetFolderNode.Name}'.");
            return;
        }
        if (!Inventory.TryGetValue<InventoryFolder>(targetFolderNode.ItemId, out var destFolder)) return;

        try
        {
            if (node.IsFolder)
            {
                await Client.Inventory.MoveFolderAsync(node.ItemId, destFolder.UUID);
            }
            else
            {
                if (!Inventory.TryGetValue<InventoryItem>(node.ItemId, out var item)) return;
                await Client.Inventory.MoveItemAsync(node.ItemId, destFolder.UUID, item.Name);
            }
        }
        catch (Exception ex)
        {
            _instance.ShowNotificationInChat($"Failed to move {node.Name}: {ex.Message}");
            return;
        }

        // Update the visual tree only after successful server operation
        var oldParent = node.Parent;
        if (oldParent != null)
            Dispatcher.UIThread.Post(() => oldParent.Children.Remove(node));

        node.Parent = targetFolderNode;
        Dispatcher.UIThread.Post(() => targetFolderNode.Children.Add(node));
    }

    // ── Properties ───────────────────────────────────────────────────────────

    public event EventHandler<ItemPropertiesRequestedEventArgs>? PropertiesRequested;

    [RelayCommand]
    private void ShowProperties()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;
        PropertiesRequested?.Invoke(this, new ItemPropertiesRequestedEventArgs(invItem));
    }

    // ── Backup ───────────────────────────────────────────────────────────────

    public event EventHandler<InventoryBackupRequestedEventArgs>? BackupRequested;

    [RelayCommand]
    private void BackupFolder()
    {
        if (SelectedNode is not { IsFolder: true } node) return;
        BackupRequested?.Invoke(this, new InventoryBackupRequestedEventArgs(node.ItemId, node.Name));
    }

    // ── Take off / outfit folder ops ─────────────────────────────────────────

    [RelayCommand]
    private void RemoveFromOutfit()
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;
        if (_instance.COF != null)
        {
            _ = _instance.COF.RemoveFromOutfitAsync(invItem, CancellationToken.None);
            VelesNotificationService.Show("Outfit", $"Removing {invItem.Name}...");
        }
    }

    /// <summary>
    /// Sends a touch/click event to a currently worn attachment, matching SL's
    /// "touch" action on LLObjectBridge. Only works when the attachment is worn
    /// and its prim is tracked in _attachmentObjects.
    /// </summary>
    [RelayCommand]
    private async Task TouchAttachment()
    {
        if (SelectedNode == null || SelectedNode.IsFolder || !SelectedNode.IsWorn) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;

        var sim = Client.Network.CurrentSim;
        if (sim == null) return;

        // Reverse-lookup: find the local prim ID for this inventory item.
        uint localId = 0;
        foreach (var kv in _attachmentObjects)
        {
            if (kv.Value == invItem.ResolvedItemID || kv.Value == invItem.UUID)
            {
                localId = kv.Key;
                break;
            }
        }

        if (localId == 0)
        {
            _instance.ShowNotificationInChat($"Cannot touch {invItem.Name}: attachment prim not found.");
            return;
        }

        await Client.Objects.ClickObjectAsync(sim, localId);
    }

    [RelayCommand]
    private async Task WearAtPoint(AttachmentPoint point)
    {
        if (SelectedNode == null || SelectedNode.IsFolder) return;
        if (!Inventory.TryGetValue<InventoryItem>(SelectedNode.ItemId, out var invItem)) return;
        if (_instance.COF == null) return;

        await _instance.COF.AttachAsync(invItem, point, true, CancellationToken.None).ConfigureAwait(false);
        VelesNotificationService.Show("Outfit", $"Wearing {invItem.Name} at {point}...");
    }

    [RelayCommand]
    private void WearFolder()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (IsProtectedFolder(SelectedNode))
        {
            _instance.ShowNotificationInChat($"Cannot wear the '{SelectedNode.Name}' folder.");
            return;
        }
        if (_instance.COF == null) return;
        if (!FolderCanBeWorn(SelectedNode))
        {
            _instance.ShowNotificationInChat($"'{SelectedNode.Name}' contains no wearable items.");
            return;
        }
        var items = GetFolderWearableItems(SelectedNode.ItemId);
        if (items.Count == 0) return;
        _ = _instance.COF.AddToOutfitAsync(items, false, CancellationToken.None);
        VelesNotificationService.Show("Outfit", $"Adding {SelectedNode.Name} to outfit...");
    }

    [RelayCommand]
    private void ReplaceOutfit()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (IsProtectedFolder(SelectedNode))
        {
            _instance.ShowNotificationInChat($"Cannot wear the '{SelectedNode.Name}' folder.");
            return;
        }
        if (_instance.COF == null) return;
        if (!FolderCanBeWorn(SelectedNode))
        {
            _instance.ShowNotificationInChat($"'{SelectedNode.Name}' contains no wearable items.");
            return;
        }
        _ = _instance.COF.ReplaceOutfitAsync(SelectedNode.ItemId, CancellationToken.None);
        VelesNotificationService.Show("Outfit", $"Replacing outfit with {SelectedNode.Name}...");
    }

    [RelayCommand]
    private void RemoveFolderFromOutfit()
    {
        if (SelectedNode == null || !SelectedNode.IsFolder) return;
        if (_instance.COF == null) return;
        if (!FolderCanBeTakenOff(SelectedNode))
        {
            _instance.ShowNotificationInChat($"Nothing from '{SelectedNode.Name}' is currently worn.");
            return;
        }
        var items = GetFolderWearableItems(SelectedNode.ItemId);
        if (items.Count == 0) return;
        _ = _instance.COF.RemoveFromOutfitAsync(items, CancellationToken.None);
        VelesNotificationService.Show("Outfit", $"Removing {SelectedNode.Name} from outfit...");
    }

    /// <summary>Recursively collects all wearable and attachable items from a folder and its subfolders.</summary>
    private List<InventoryItem> GetFolderWearableItems(UUID folderId)
    {
        var result = new List<InventoryItem>();
        CollectWearableItems(folderId, result);
        return result;
    }

    private void CollectWearableItems(UUID folderId, List<InventoryItem> result)
    {
        var contents = Inventory.GetContents(folderId);
        foreach (var c in contents)
        {
            if (c is InventoryFolder sub)
                CollectWearableItems(sub.UUID, result);
            else if (c is InventoryItem item && IsWearableOrAttachableItem(item))
                result.Add(item);
        }
    }

    private static bool IsWearableOrAttachableItem(InventoryItem item) =>
        item is InventoryWearable or InventoryObject or InventoryAttachment;

    // ── Save outfit ───────────────────────────────────────────────────────────

    /// <summary>Raised when the user invokes "Save Current Outfit..." from a context menu.</summary>
    public event EventHandler? SaveCurrentOutfitRequested;

    [RelayCommand]
    private void RequestSaveCurrentOutfit()
    {
        SaveCurrentOutfitRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Saves the current outfit as a new named folder under My Outfits,
    /// populating it with links to each currently worn item.
    /// </summary>
    public async Task SaveCurrentOutfitAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var cof = _instance.COF;
        if (cof == null)
        {
            VelesNotificationService.Show("Outfit", "Outfit manager not available.");
            return;
        }
        var myOutfitsId = Client.Inventory.FindFolderForType(FolderType.MyOutfits);
        if (myOutfitsId == UUID.Zero)
        {
            VelesNotificationService.Show("Outfit", "My Outfits folder not found.");
            return;
        }
        var newFolderId = Client.Inventory.CreateFolder(myOutfitsId, name, FolderType.Outfit);
        if (newFolderId == UUID.Zero)
        {
            VelesNotificationService.Show("Outfit", "Failed to create outfit folder.");
            return;
        }
        await WaitForFolderOnServerAsync(myOutfitsId, newFolderId).ConfigureAwait(false);
        var links = await cof.GetCurrentOutfitLinksAsync().ConfigureAwait(false);
        foreach (var link in links)
        {
            var actual = cof.ResolveInventoryLink(link);
            if (actual == null) continue;
            await Client.Inventory.CreateLinkAsync(
                newFolderId, actual.UUID, actual.Name,
                string.Empty, actual.InventoryType, UUID.Random(),
                CancellationToken.None
            ).ConfigureAwait(false);
        }
        VelesNotificationService.Show("Outfit", $"Saved '{name}' to My Outfits.");
    }

    // ── Special folder helpers ────────────────────────────────────────────────

    public bool IsTrashFolder(InvTreeNode node)
    {
        if (!node.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryFolder>(node.ItemId, out var folder)) return false;
        return folder.PreferredType == FolderType.Trash;
    }

    /// <summary>
    /// Returns true when the item's direct parent is the Current Outfit Folder.
    /// Mirrors SL viewer's <c>isCOFFolder()</c> / <c>getIsInCOF()</c> check.
    /// </summary>
    public bool IsCofItem(InvTreeNode node)
    {
        if (node.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryItem>(node.ItemId, out var item)) return false;
        var cofId = Client.Inventory.FindFolderForType(FolderType.CurrentOutfit);
        return cofId != UUID.Zero && item.ParentUUID == cofId;
    }

    public bool IsInsideTrash(InvTreeNode node)
    {
        var trashId = Client.Inventory.FindFolderForType(FolderType.Trash);
        if (trashId == UUID.Zero) return false;
        if (node.ItemId == trashId) return false; // The Trash folder itself is not "inside" trash
        var current = node.Parent;
        while (current != null)
        {
            if (current.ItemId == trashId) return true;
            current = current.Parent;
        }
        return false;
    }

    public bool IsSystemFolder(InvTreeNode node)
    {
        if (!node.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryFolder>(node.ItemId, out var folder)) return false;
        return folder.PreferredType != FolderType.None;
    }

    /// <summary>
    /// Returns true for system-typed folders that are direct children of the root inventory
    /// (e.g. Calling Cards, Clothing, Body Parts, Landmarks).
    /// These folders cannot be cut, moved, or deleted — mirroring the SL viewer's
    /// <c>isMovable()</c> check that blocks root-level system folders from being relocated.
    /// </summary>
    public bool IsRootSystemFolder(InvTreeNode node)
    {
        if (!node.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryFolder>(node.ItemId, out var folder)) return false;
        if (folder.PreferredType == FolderType.None) return false;
        var rootId = Client.Inventory.FindFolderForType(FolderType.Root);
        return rootId != UUID.Zero && folder.ParentUUID == rootId;
    }

    /// <summary>
    /// Returns true if the folder is not protected and contains at least one wearable or attachable item.
    /// Used to decide whether to show "Add to Outfit" / "Replace Outfit" in the context menu.
    /// </summary>
    public bool FolderCanBeWorn(InvTreeNode node)
    {
        if (!node.IsFolder || IsProtectedFolder(node)) return false;
        return NodeHasWearableDescendant(node);
    }

    /// <summary>Returns true if the folder contains at least one currently worn or attached item.</summary>
    public bool FolderCanBeTakenOff(InvTreeNode node)
    {
        if (!node.IsFolder) return false;
        return NodeHasWornDescendant(node);
    }

    private static bool NodeHasWearableDescendant(InvTreeNode node)
    {
        foreach (var child in node.Children)
        {
            if (!child.IsFolder && IsWearableOrAttachableTypeName(child.TypeName)) return true;
            if (child.IsFolder && NodeHasWearableDescendant(child)) return true;
        }
        return false;
    }

    private static bool NodeHasWornDescendant(InvTreeNode node)
    {
        foreach (var child in node.Children)
        {
            if (!child.IsFolder && child.IsWorn) return true;
            if (child.IsFolder && NodeHasWornDescendant(child)) return true;
        }
        return false;
    }

    private static bool IsWearableOrAttachableTypeName(string typeName) => typeName is
        "Shape" or "Skin" or "Hair" or "Eyes" or "Shirt" or "Pants" or
        "Shoes" or "Socks" or "Jacket" or "Gloves" or "Undershirt" or
        "Underpants" or "Skirt" or "Alpha" or "Tattoo" or "Physics" or
        "Universal" or "Object";

    /// <summary>
    /// Returns true if <paramref name="potentialAncestor"/> is an ancestor of (or the same node as)
    /// <paramref name="node"/> by walking up the parent chain.
    /// Used to block moving a folder into its own subtree.
    /// </summary>
    public static bool IsAncestorOrSelf(InvTreeNode potentialAncestor, InvTreeNode node)
    {
        var current = node;
        while (current != null)
        {
            if (current.ItemId == potentialAncestor.ItemId) return true;
            current = current.Parent;
        }
        return false;
    }

    /// <summary>
    /// Returns true for the canonical system folders that cannot be deleted, cut, or moved.
    /// Matches the SL viewer's <c>LLFolderType::lookupIsProtectedType</c> set.
    /// </summary>
    public bool IsProtectedFolder(InvTreeNode node)
    {
        if (!node.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryFolder>(node.ItemId, out var folder)) return false;
        return folder.PreferredType is
            FolderType.Root or FolderType.Trash or FolderType.LostAndFound or
            FolderType.Favorites or FolderType.CurrentOutfit or FolderType.MyOutfits or
            FolderType.Inbox or FolderType.Outbox or FolderType.BasicRoot or
            FolderType.MarketplaceListings;
    }

    /// <summary>Returns true if the owner has Copy permission on this item.</summary>
    public bool CanCopyItem(InvTreeNode node)
    {
        if (node.IsFolder || node.IsLibrary) return false;
        if (!Inventory.TryGetValue<InventoryItem>(node.ItemId, out var item)) return true;
        return (item.Permissions.OwnerMask & PermissionMask.Copy) != 0;
    }

    /// <summary>
    /// Returns true if <paramref name="targetFolderNode"/> can accept a paste or drag-drop
    /// of the given source. Mirrors the SL viewer's per-folder-type restrictions.
    /// </summary>
    /// <param name="asLink">True when the operation creates a new link rather than moving the source item (i.e. Paste as Link).</param>
    public bool CanAcceptInFolder(InvTreeNode targetFolderNode, UUID sourceId, bool sourceIsFolder, bool asLink = false)
    {
        if (!targetFolderNode.IsFolder) return false;
        if (!Inventory.TryGetValue<InventoryFolder>(targetFolderNode.ItemId, out var folder)) return false;

        switch (folder.PreferredType)
        {
            case FolderType.Favorites:
                // Favorites accepts landmark items and sub-folders (for organisation).
                if (sourceIsFolder) return true;
                if (!Inventory.TryGetValue(sourceId, out InventoryBase? src)) return false;
                if (src is InventoryLandmark) return true;
                if (src is InventoryItem li && li.IsLink())
                    return Inventory.TryGetValue<InventoryLandmark>(li.AssetUUID, out _);
                return false;

            case FolderType.CurrentOutfit:
                // COF is managed by the outfit system; only links may be placed here.
                if (asLink) return true;
                if (sourceIsFolder) return false;
                if (!Inventory.TryGetValue(sourceId, out InventoryBase? cofSrc)) return false;
                return cofSrc is InventoryItem cofItem && cofItem.IsLink();

            case FolderType.Inbox:
                // Read-only; managed entirely by the server.
                return false;

            default:
                return true;
        }
    }

    /// <summary>Returns false for folders that do not accept new user-created content.</summary>
    private static bool CanCreateInFolder(FolderType type) =>
        type is not (FolderType.Trash or FolderType.CurrentOutfit or FolderType.Inbox);

    #endregion

    #region Network Events

    private void Inventory_FolderUpdated(object? sender, FolderUpdatedEventArgs e)
    {
        if (e.Success)
        {
            _foldersNeedingUpdate.TryRemove(e.FolderID, out _);
        }
        else
        {
            // The folder stays queued; the load loop requests it again and counts the attempts.
            return;
        }

        Dispatcher.UIThread.Post(() => RefreshFolderNode(e.FolderID));

        // When the COF folder changes (e.g. after an attachment is removed), the
        // worn-state cache must be rebuilt so context menus show "Wear" not "Take Off".
        var cofId = _instance.COF?.COF?.UUID ?? UUID.Zero;
        if (cofId != UUID.Zero && e.FolderID == cofId)
            RefreshAllWornState();

        // Defer CountItems (full tree traversal) via the same batch timer used by
        // ItemReceived so that a burst of folder updates only causes one recount.
        _pendingItemFolders.TryAdd(e.FolderID, 0);
        lock (_itemBatchLock)
        {
            if (_itemReceivedBatchTimer == null)
                _itemReceivedBatchTimer = new Timer(OnItemBatchTimerFired, null,
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
            else
                _itemReceivedBatchTimer.Change(
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
        }
    }

    private void Self_TeleportProgress(object? sender, TeleportEventArgs e)
    {
        if (e.Status == TeleportStatus.Finished || e.Status == TeleportStatus.Failed)
        {
            // Suppress inventory notifications for 8 seconds after teleport.
            // The server always pushes outfit/COF updates post-TP that look like new items.
            _teleportSuppressUntilTicks = Environment.TickCount + 8000;
        }
    }

    #endregion

    private const string InventoryFetchCapability = "FetchInventoryDescendents2";
    private const int InventoryCapabilityTimeoutMs = 30_000;

    private void StartInventoryTraversal()
    {
        _traversalCts?.Cancel();
        _traversalCts?.Dispose();
        _traversalCts = new CancellationTokenSource();
        var cts = _traversalCts;

        _ = Task.Run(async () =>
        {
            // Restore from disk cache first (same as legacy Radegast)
            var cacheFile = _instance.InventoryCacheFileName;
            if (!string.IsNullOrEmpty(cacheFile) && File.Exists(cacheFile))
            {
                try { Inventory.RestoreFromDisk(cacheFile); }
                catch (Exception ex)
                {
                    Logger.Warn($"Could not read the inventory cache at {cacheFile}; loading the whole inventory from the grid.", ex, Client);
                }
                Dispatcher.UIThread.Post(() => _ = RebuildTreeAsync());
            }

            try
            {
                await FetchAllFolders(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                    _instance.ShowNotificationInChat($"Inventory traversal error: {ex.Message}"));
            }
        });
    }

    private async Task FetchAllFolders(CancellationToken token)
    {
        var rootNode = Inventory.RootNode;
        if (rootNode == null) return;

        _foldersNeedingUpdate.Clear();
        TraverseAndQueueFolders(rootNode);

        var attempts = new Dictionary<UUID, int>();
        var abandoned = new HashSet<UUID>();

        while (!_foldersNeedingUpdate.IsEmpty)
        {
            token.ThrowIfCancellationRequested();

            // Without the capability every request in the pass fails at once and leaves its
            // folder queued, so the pass would repeat without pause.
            if (!await CapabilityWait.WaitForAsync(Client, InventoryFetchCapability, InventoryCapabilityTimeoutMs, token)
                    .ConfigureAwait(false))
            {
                Logger.Warn($"Inventory was not loaded: the region did not offer {InventoryFetchCapability} " +
                            $"within {InventoryCapabilityTimeoutMs / 1000} seconds.", Client);
                Dispatcher.UIThread.Post(() =>
                    StatusText = "Inventory could not be loaded from this region. Use Refresh to try again.");
                return;
            }

            var folderKeys = new List<UUID>();
            bool retrying = false;
            foreach (var folderId in _foldersNeedingUpdate.Keys)
            {
                attempts.TryGetValue(folderId, out var made);
                if (made >= MaxFolderFetchAttempts)
                {
                    _foldersNeedingUpdate.TryRemove(folderId, out _);
                    abandoned.Add(folderId);
                    continue;
                }
                if (made > 0) retrying = true;
                attempts[folderId] = made + 1;
                folderKeys.Add(folderId);
            }
            if (folderKeys.Count == 0) continue;

            if (retrying)
                await Task.Delay(FolderRetryDelayMs, token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
                StatusText = $"Loading inventory... {folderKeys.Count} folders remaining");

            var tasks = folderKeys.Select(folderId =>
                Client.Inventory.RequestFolderContentsAsync(
                    folderId, Client.Self.AgentID,
                    true, true, InventorySortOrder.ByDate, token));

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // A folder that failed stays queued and is requested again on the next pass.
                Logger.Debug("An inventory folder request failed.", ex, Client);
            }

            // Re-traverse to find any newly-discovered folders that need updating
            TraverseAndQueueFolders(rootNode);
            foreach (var folderId in abandoned)
                _foldersNeedingUpdate.TryRemove(folderId, out _);

            // Individual folder updates are already handled by Inventory_FolderUpdated → RefreshFolderNode
            // No need for a full RebuildTree here; it would collapse user-expanded folders
        }

        Dispatcher.UIThread.Post(async () =>
        {
            await RebuildTreeAsync();
            int itemCount = CountTreeItems();
            StatusText = abandoned.Count == 0
                ? $"Inventory ({itemCount} items)"
                : $"Inventory ({itemCount} items, {abandoned.Count} folders could not be loaded)";
            _inventoryLoaded = true;
        });

        if (abandoned.Count > 0)
            Logger.Warn($"{abandoned.Count} inventory folders could not be loaded after " +
                        $"{MaxFolderFetchAttempts} attempts each: {string.Join(", ", abandoned.Take(10))}", Client);

        // Save to disk cache (background, non-blocking)
        var cacheFile = _instance.InventoryCacheFileName;
        if (!string.IsNullOrEmpty(cacheFile))
            _ = Task.Run(() =>
            {
                try { Inventory.SaveToDisk(cacheFile); }
                catch (Exception ex) { Logger.Warn($"Could not save the inventory cache to {cacheFile}.", ex, Client); }
            });

        // Fetch library in the background after main inventory is ready
        _ = FetchLibraryFolders(token);
    }

    private async Task FetchLibraryFolders(CancellationToken token)
    {
        var libFolder = Inventory.LibraryFolder;
        if (libFolder == null) return;

        // Derive the library owner UUID from the skeleton sub-folders. The library root
        // itself has no OwnerID, but its direct children do (requires LibreMetaverse 2.6.2+).
        // When ownerID != Client.Self.AgentID, FolderContentsAsync routes via FetchLibDescendents2.
        List<InventoryBase> skeletonChildren;
        try { skeletonChildren = Inventory.GetContents(libFolder.UUID); }
        catch (Exception ex)
        {
            Logger.Warn($"Could not read library skeleton from store: {ex.Message}", Client);
            return;
        }

        var libraryOwnerID = skeletonChildren
            .OfType<InventoryFolder>()
            .Select(f => f.OwnerID)
            .FirstOrDefault(id => id != UUID.Zero);

        if (libraryOwnerID == UUID.Zero)
        {
            Logger.Warn("Could not determine library owner UUID; library items will not load", Client);
            return;
        }

        // Collect all library folders from the skeleton tree (all depths).
        var allLibFolders = new List<InventoryFolder> { libFolder };
        CollectLibraryFolders(Inventory.LibraryRootNode, allLibFolders);

        Dispatcher.UIThread.Post(() =>
            StatusText = $"Loading library... {allLibFolders.Count} folders");

        var tasks = allLibFolders.Select(f =>
            Client.Inventory.FolderContentsAsync(
                f.UUID, libraryOwnerID, true, true, InventorySortOrder.ByName, token));

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Warn("Loading the library inventory failed; it may be incomplete.", ex, Client);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RebuildLibraryNode();
            StatusText = $"Inventory ({CountTreeItems()} items)";
        });
    }

    private static void CollectLibraryFolders(InventoryNode? node, List<InventoryFolder> result)
    {
        if (node?.Nodes == null) return;
        List<InventoryNode> children;
        try { children = node.Nodes.Values.ToList(); }
        catch (InvalidOperationException) { return; }
        foreach (var child in children)
        {
            if (child.Data is InventoryFolder f) result.Add(f);
            CollectLibraryFolders(child, result);
        }
    }

    private void TraverseAndQueueFolders(InventoryNode node)
    {
        if (node.NeedsUpdate && node.Data is InventoryFolder)
        {
            _foldersNeedingUpdate.TryAdd(node.Data.UUID, 0);
        }

        if (node.Nodes == null) return;

        List<InventoryNode> children;
        try
        {
            children = node.Nodes.Values.ToList();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (var child in children)
        {
            TraverseAndQueueFolders(child);
        }
    }

    private static void MarkAllNeedsUpdate(InventoryNode node)
    {
        node.NeedsUpdate = true;

        if (node.Nodes == null) return;

        List<InventoryNode> children;
        try
        {
            children = node.Nodes.Values.ToList();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (var child in children)
        {
            MarkAllNeedsUpdate(child);
        }
    }

    private InvTreeNode? FindNodeById(ObservableCollection<InvTreeNode> nodes, UUID id)
    {
        foreach (var node in nodes)
        {
            if (node.ItemId == id) return node;
            if (node.Children.Count > 0)
            {
                var found = FindNodeById(node.Children, id);
                if (found != null) return found;
            }
        }
        return null;
    }

    private void RefreshFolderNode(UUID folderId)
    {
        _changedDuringRebuild?.Add(folderId);
        if (_nodeCache.TryGetValue(folderId, out var node) && node.IsFolder)
            MergeFolderChildren(node);
    }

    private void MergeFolderChildren(InvTreeNode folder)
    {
        var newContents = SortContents(Inventory.GetContents(folder.ItemId)).ToList();
        var newIds = new HashSet<UUID>(newContents.Select(c => c.UUID));

        // Remove stale children; walk backwards to avoid index shifting.
        for (int i = folder.Children.Count - 1; i >= 0; i--)
        {
            var child = folder.Children[i];
            if (!newIds.Contains(child.ItemId))
            {
                _nodeCache.Remove(child.ItemId);
                RemoveChildrenFromCache(child);
                folder.Children.RemoveAt(i);
            }
        }

        // Build lookup of surviving children so we can reuse their node instances,
        // preserving IsExpanded state and TreeView visual selection.
        var existingById = folder.Children.ToDictionary(c => c.ItemId);

        for (int targetIdx = 0; targetIdx < newContents.Count; targetIdx++)
        {
            var item = newContents[targetIdx];
            if (existingById.TryGetValue(item.UUID, out var existing))
            {
                // Update name in-place if the server sent a new one.
                var newName = item.Name ?? "(unnamed)";
                if (existing.Name != newName)
                {
                    existing.Name = newName;
                    existing.NotifyNameChanged();
                }
                // Move to the correct sorted position if necessary. Most children are already
                // in place, so the search is only made for one that is not.
                if (targetIdx >= folder.Children.Count || !ReferenceEquals(folder.Children[targetIdx], existing))
                {
                    int curIdx = folder.Children.IndexOf(existing);
                    if (curIdx != targetIdx && curIdx >= 0)
                        folder.Children.Move(curIdx, targetIdx);
                }
            }
            else
            {
                var newNode = CreateNode(item, folder.IsLibrary);
                newNode.Parent = folder;
                if (targetIdx < folder.Children.Count)
                    folder.Children.Insert(targetIdx, newNode);
                else
                    folder.Children.Add(newNode);
                existingById[item.UUID] = newNode;
            }
        }
    }

    private void RemoveChildrenFromCache(InvTreeNode parent)
    {
        foreach (var child in parent.Children)
        {
            _nodeCache.Remove(child.ItemId);
            RemoveChildrenFromCache(child);
        }
    }

    private IEnumerable<InventoryBase> SortContents(IEnumerable<InventoryBase> contents) =>
        SortContents(contents, CurrentSort);

    private static IEnumerable<InventoryBase> SortContents(IEnumerable<InventoryBase> contents, InventorySortMode sort)
    {
        return sort switch
        {
            InventorySortMode.ByDate =>
                contents.OrderByDescending(c => c is InventoryFolder)
                        .ThenByDescending(c => (c as InventoryItem)?.CreationDate ?? DateTime.MinValue)
                        .ThenBy(c => c.Name),
            InventorySortMode.ByName or _ =>
                contents.OrderByDescending(c => c is InventoryFolder)
                        .ThenBy(c => c.Name),
        };
    }

    private bool IsInCofFolder(UUID parentId)
    {
        // Prefer the known COF UUID from the OutfitManager — don't fall back to
        // FindFolderForType, which returns RootFolder.UUID when COF isn't registered yet.
        var cofId = _instance.COF?.COF?.UUID;
        if (cofId is { } id && id != UUID.Zero)
            return parentId == id;

        // Fallback: check the parent folder's preferred type directly in the store.
        return Inventory.TryGetValue<InventoryFolder>(parentId, out var folder)
            && folder.PreferredType == FolderType.CurrentOutfit;
    }

    /// <summary>
    /// Returns true if <paramref name="itemId"/> is the asset target of any link currently
    /// in the Current Outfit Folder. Used to suppress "Item Received" toasts for real items
    /// that are re-fetched as a side-effect of COF operations (e.g. ResolveInventoryLink
    /// calling RequestFetchInventoryAsync on the underlying worn item).
    /// </summary>
    private bool IsLinkedFromCof(UUID itemId)
    {
        var cofId = _instance.COF?.COF?.UUID ?? UUID.Zero;
        if (cofId == UUID.Zero)
        {
            if (!Inventory.TryGetValue<InventoryFolder>(
                    Client.Inventory.FindFolderForType(FolderType.CurrentOutfit),
                    out var cofFolder))
                return false;
            cofId = cofFolder.UUID;
        }

        // Walk COF contents and check if any link resolves to this item.
        foreach (var child in Inventory.GetContents(cofId))
        {
            if (child is InventoryItem link && link.IsLink() && link.AssetUUID == itemId)
                return true;
        }
        return false;
    }

    private void Inventory_ItemReceived(object? sender, ItemReceivedEventArgs e)
    {
        var parentId = e.Item.ParentUUID;
        var itemId   = e.Item.UUID;
        var itemName = e.Item.Name;
        bool isLink = e.Item is InventoryItem li && li.IsLink();

        // Evaluate all suppression conditions on the event thread before dispatching.
        bool inSuppressWindow = (Environment.TickCount - _teleportSuppressUntilTicks) < 0;
        // Also suppress during appearance operations (outfit wear/detach causes item re-fetches).
        bool appearanceBusy = inSuppressWindow || Client.Appearance.ManagerBusy;
        // Evaluate IsInCofFolder here on the event thread — the COF UUID and folder type
        // are stable data that don't require the UI thread.
        bool inCof = IsInCofFolder(parentId);
        // Suppress if this item is the *target* of an existing COF link.
        // ResolveInventoryLink fetches the real item (not a link) during outfit operations,
        // which would otherwise show spurious "Item Received" toasts for items being worn.
        bool isWornTarget = !inCof && IsLinkedFromCof(itemId);

        // Show notification on UI thread; tree refresh is debounced below.
        Dispatcher.UIThread.Post(() =>
        {
            if (!isLink && !appearanceBusy && !inCof && !isWornTarget && _inventoryLoaded)
                VelesNotificationService.Show("Item Received", itemName);
        });

        // Collect the dirty folder and (re)start the batch timer.
        // The timer fires 300 ms after the last item in a burst, keeping the
        // UI responsive during bulk operations such as teleport / outfit changes.
        _pendingItemFolders.TryAdd(parentId, 0);
        lock (_itemBatchLock)
        {
            if (_itemReceivedBatchTimer == null)
                _itemReceivedBatchTimer = new Timer(OnItemBatchTimerFired, null,
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
            else
                _itemReceivedBatchTimer.Change(
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
        }
    }

    private void OnItemBatchTimerFired(object? state)
    {
        lock (_itemBatchLock)
        {
            _itemReceivedBatchTimer?.Dispose();
            _itemReceivedBatchTimer = null;
        }

        var folders = _pendingItemFolders.Keys.ToList();
        _pendingItemFolders.Clear();

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var folderId in folders)
                RefreshFolderNode(folderId);

            StatusText = $"Inventory ({CountTreeItems()} items)";
        });
    }

    private void Inventory_ObjectRemoved(object? sender, InventoryObjectRemovedEventArgs e)
    {
        var id = e.Obj.UUID;
        var parentId = e.Obj.ParentUUID;
        Dispatcher.UIThread.Post(() =>
        {
            _changedDuringRebuild?.Add(parentId);
            if (!_nodeCache.TryGetValue(id, out var node)) return;
            _nodeCache.Remove(id);
            RemoveChildrenFromCache(node);
            node.Parent?.Children.Remove(node);
        });
    }

    private void Inventory_ObjectAdded(object? sender, InventoryObjectAddedEventArgs e)
    {
        // Suppress during initial load — FolderUpdated handles that phase.
        if (!_inventoryLoaded) return;
        // Folders are handled by Inventory_FolderUpdated; skip links to avoid COF noise.
        if (e.Obj is InventoryFolder) return;
        if (e.Obj is InventoryItem li && li.IsLink()) return;

        var parentId = e.Obj.ParentUUID;
        if (parentId == UUID.Zero) return;

        _pendingItemFolders.TryAdd(parentId, 0);
        lock (_itemBatchLock)
        {
            if (_itemReceivedBatchTimer == null)
                _itemReceivedBatchTimer = new Timer(OnItemBatchTimerFired, null,
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
            else
                _itemReceivedBatchTimer.Change(
                    TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
        }
    }


    #region Tree Helpers

    // Folders that changed while a rebuild was running. The rebuild reads the inventory
    // store as it goes, so a change behind its position would be missing from the new tree;
    // these folders are refreshed once the new tree is in place. Null when no rebuild is running.
    private HashSet<UUID>? _changedDuringRebuild;
    private bool _rebuildLibraryAfterSwap;
    private int _rebuildGeneration;

    /// <summary>
    /// Rebuilds the whole tree from the inventory store. The nodes are created on a background
    /// thread and swapped in on the UI thread, keeping which folders were expanded.
    /// Must be called on the UI thread.
    /// </summary>
    private async Task RebuildTreeAsync()
    {
        var root = Inventory.RootFolder;
        if (root == null)
        {
            _nodeCache.Clear();
            RootNodes.Clear();
            StatusText = "Inventory not loaded";
            return;
        }

        int generation = ++_rebuildGeneration;
        _wornSlots = BuildWornSlots();
        var wornSlots = new Dictionary<UUID, string>(_wornSlots);
        var sort = CurrentSort;
        var library = Inventory.LibraryRootNode?.Data as InventoryFolder;
        _changedDuringRebuild ??= [];

        Dictionary<UUID, InvTreeNode> cache;
        InvTreeNode rootNode;
        InvTreeNode? libraryNode;
        try
        {
            (cache, rootNode, libraryNode) = await Task.Run(() =>
            {
                var built = new Dictionary<UUID, InvTreeNode>();
                var builtRoot = CreateNode(root, false, built, wornSlots, sort);
                var builtLibrary = library != null ? CreateNode(library, true, built, wornSlots, sort) : null;
                return (built, builtRoot, builtLibrary);
            });
        }
        catch (Exception ex)
        {
            Logger.Warn("Rebuilding the inventory tree failed; the existing tree is kept.", ex, Client);
            if (generation == _rebuildGeneration) _changedDuringRebuild = null;
            return;
        }

        // A later rebuild is on its way and will replace this one.
        if (generation != _rebuildGeneration) return;

        var changed = _changedDuringRebuild ?? [];
        _changedDuringRebuild = null;

        bool anyExpanded = false;
        foreach (var kv in _nodeCache)
        {
            if (!kv.Value.IsExpanded) continue;
            anyExpanded = true;
            if (cache.TryGetValue(kv.Key, out var n))
                n.IsExpanded = true;
        }
        if (!anyExpanded) rootNode.IsExpanded = true;

        _nodeCache = cache;
        RootNodes.Clear();
        RootNodes.Add(rootNode);
        if (libraryNode != null) RootNodes.Add(libraryNode);

        ApplyWornState(_wornSlots);

        if (_rebuildLibraryAfterSwap)
        {
            _rebuildLibraryAfterSwap = false;
            RebuildLibraryNode();
        }
        foreach (var folderId in changed)
            RefreshFolderNode(folderId);

        StatusText = $"Inventory ({CountTreeItems()} items)";
    }

    /// <summary>Sets every node's worn marker from the given slots; a link is worn if its target is.</summary>
    private void ApplyWornState(Dictionary<UUID, string> worn)
    {
        foreach (var kv in _nodeCache)
        {
            if (worn.TryGetValue(kv.Key, out var slot)
                || (kv.Value.IsLink && worn.TryGetValue(kv.Value.LinkTargetId, out slot)))
            {
                kv.Value.IsWorn   = true;
                kv.Value.WornSlot = slot;
            }
            else
            {
                kv.Value.IsWorn   = false;
                kv.Value.WornSlot = string.Empty;
            }
        }
    }

    #endregion

    #region Worn State

    private Dictionary<UUID, string> BuildWornSlots()
    {
        var slots = new Dictionary<UUID, string>();

        try
        {
            foreach (var w in Client.Appearance.GetWearables())
                slots[w.ItemID] = w.WearableType.ToString();
        }
        catch { /* not yet available */ }

        try
        {
            foreach (var kvp in Client.Appearance.GetAttachmentsByItemId())
                slots[kvp.Key] = kvp.Value.ToString();
        }
        catch { /* not yet available */ }

        try
        {
            foreach (var kvp in Client.Self.ActiveGestures)
                slots[kvp.Key] = "Active";
        }
        catch { /* not yet available */ }

        // Supplement with a direct COF scan. GetWearables() silently skips items
        // whose link target wasn't in the inventory store when AppearanceSet fired.
        // By the time RebuildTree runs at the end of traversal, all items are loaded.
        try
        {
            // _instance.COF is OutfitManager (subclass of CurrentOutfitFolder) — its COF property
            // gives us the actual InventoryFolder directly, bypassing FindFolderForType which
            // returns RootFolder.UUID as a fallback when the COF folder isn't found.
            var cofFolder = _instance.COF?.COF;
            var cofId = cofFolder?.UUID
                ?? Client.Inventory.FindFolderForType(FolderType.CurrentOutfit);

            var rootId = Inventory.RootFolder?.UUID ?? UUID.Zero;
            if (cofId != UUID.Zero && cofId != rootId)
            {
                foreach (var item in Inventory.GetContents(cofId).OfType<InventoryItem>())
                {
                    if (!item.IsLink()) continue;
                    var originalId = item.AssetUUID;
                    if (slots.ContainsKey(originalId)) continue;

                    // Only use the COF scan as a fallback for wearables (clothing/bodypart).
                    // For objects/attachments, rely solely on GetAttachmentsByItemId() above —
                    // the COF link may linger briefly after detach and would cause stale "Attached" labels.
                    if (Inventory.TryGetValue<InventoryWearable>(originalId, out var wearable))
                        slots[originalId] = wearable.WearableType.ToString();
                    // (Intentionally no fallback for InventoryObject/InventoryAttachment here)
                }
            }
        }
        catch { /* not yet available */ }

        return slots;
    }

    private void RefreshAllWornState()
    {
        var worn = BuildWornSlots();
        Dispatcher.UIThread.Post(() =>
        {
            _wornSlots = worn;
                foreach (var kv in _nodeCache)
                {
                    if (worn.TryGetValue(kv.Key, out var directSlot))
                    {
                        kv.Value.IsWorn   = true;
                        kv.Value.WornSlot = directSlot;
                    }
                    else if (kv.Value.IsLink
                             && Inventory.TryGetValue<InventoryItem>(kv.Key, out var linkInv)
                             && worn.TryGetValue(linkInv.AssetUUID, out var linkedSlot))
                    {
                        kv.Value.IsWorn   = true;
                        kv.Value.WornSlot = linkedSlot;
                    }
                    else
                    {
                        kv.Value.IsWorn   = false;
                        kv.Value.WornSlot = string.Empty;
                    }
                }
        });
    }

    private void Appearance_AppearanceSet(object? sender, AppearanceSetEventArgs e)
    {
        // Suppress ItemReceived notifications briefly — the server re-sends item data
        // as part of finalizing an outfit change, which would otherwise show spurious toasts.
        _teleportSuppressUntilTicks = Environment.TickCount + 3000;
        RefreshAllWornState();
    }

    private void Appearance_AgentWearablesReply(object? sender, AgentWearablesReplyEventArgs e)
    {
        _teleportSuppressUntilTicks = Environment.TickCount + 3000;
        RefreshAllWornState();
    }

    private void Objects_ObjectUpdate(object? sender, PrimEventArgs e)
    {
        var prim = e.Prim;

        if (Client.Self.LocalID == 0
            || prim.ParentID != Client.Self.LocalID
            || prim.NameValues == null)
        {
            return;
        }

        for (int i = 0; i < prim.NameValues.Length; i++)
        {
            if (prim.NameValues[i].Name != "AttachItemID") continue;

            if (!UUID.TryParse(prim.NameValues[i].Value?.ToString() ?? string.Empty, out var inventoryId))
                break;

            _attachmentObjects[prim.LocalID] = inventoryId;

            Dispatcher.UIThread.Post(() =>
            {
                // Look up the real attachment point name via AppearanceManager
                var attachPoints = Client.Appearance.GetAttachmentsByItemId();
                var pointStr = attachPoints.TryGetValue(inventoryId, out var ap)
                    ? ap.ToString()
                    : prim.PrimData.AttachmentPoint != AttachmentPoint.Default
                        ? prim.PrimData.AttachmentPoint.ToString()
                        : "Attached";

                // Attachments send updates continuously; only a new or changed slot needs applying.
                if (_wornSlots.TryGetValue(inventoryId, out var knownSlot) && knownSlot == pointStr
                    && (!_nodeCache.TryGetValue(inventoryId, out var knownNode) || knownNode.IsWorn))
                    return;

                // Use assignment (not TryAdd) so stale slot labels are always overwritten.
                _wornSlots[inventoryId] = pointStr;
                if (_nodeCache.TryGetValue(inventoryId, out var node))
                {
                    node.IsWorn   = true;
                    node.WornSlot = pointStr;
                }

                // AttachItemID from the server may be a COF link UUID rather than the
                // original item UUID. Resolve one level so the real My Inventory item
                // also gets a worn indicator.
                var effectiveId = inventoryId;
                if (Inventory.TryGetValue<InventoryItem>(inventoryId, out var linkItem) && linkItem.IsLink())
                {
                    effectiveId = linkItem.AssetUUID;
                    _wornSlots[effectiveId] = pointStr;
                    if (_nodeCache.TryGetValue(effectiveId, out var originalNode))
                    {
                        originalNode.IsWorn   = true;
                        originalNode.WornSlot = pointStr;
                    }
                }

                // Mark every other cached link that resolves to the same underlying item
                // (e.g. links in sub-folders that the user has created themselves).
                foreach (var kv in _nodeCache)
                {
                    if (kv.Value.IsLink && kv.Value.LinkTargetId == effectiveId)
                    {
                        _wornSlots[kv.Key] = pointStr;
                        kv.Value.IsWorn   = true;
                        kv.Value.WornSlot = pointStr;
                    }
                }
            });
            break;
        }
    }

    private void Objects_KillObjects(object? sender, KillObjectsEventArgs e)
    {
        // Find which of the killed local IDs were tracked attachments and clear their worn state.
        var killedInventoryIds = new List<UUID>();
        foreach (var localId in e.ObjectLocalIDs)
        {
            if (_attachmentObjects.TryRemove(localId, out var invId))
                killedInventoryIds.Add(invId);
        }

        if (killedInventoryIds.Count == 0) return;

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var inventoryId in killedInventoryIds)
            {
                _wornSlots.Remove(inventoryId);

                if (_nodeCache.TryGetValue(inventoryId, out var node))
                {
                    node.IsWorn   = false;
                    node.WornSlot = string.Empty;
                }

                // Resolve link to original item and clear that too.
                var effectiveId = inventoryId;
                if (Inventory.TryGetValue<InventoryItem>(inventoryId, out var linkItem) && linkItem.IsLink())
                {
                    effectiveId = linkItem.AssetUUID;
                    _wornSlots.Remove(effectiveId);
                    if (_nodeCache.TryGetValue(effectiveId, out var originalNode))
                    {
                        originalNode.IsWorn   = false;
                        originalNode.WornSlot = string.Empty;
                    }
                }

                // Clear any other cached links resolving to the same underlying item.
                foreach (var kv in _nodeCache)
                {
                    if (kv.Value.IsLink && kv.Value.LinkTargetId == effectiveId)
                    {
                        _wornSlots.Remove(kv.Key);
                        kv.Value.IsWorn   = false;
                        kv.Value.WornSlot = string.Empty;
                    }
                }
            }
        });
    }

    #endregion

    #region Filter

    public async Task ApplyFilterAsync(InventoryFilterViewModel filter)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        SearchResults.Clear();
        Func<UUID, string> nameResolver = uuid => _instance.Names.Get(uuid);

        List<InventorySearchResult> results;
        try
        {
            results = await Task.Run(() =>
            {
                var found = new List<InventorySearchResult>();
                FilterNode(Inventory.RootNode, filter, nameResolver, found, token);
                return found;
            }, token);
        }
        catch (OperationCanceledException) { return; }

        if (token.IsCancellationRequested) return;

        foreach (var result in results)
            SearchResults.Add(result);

        HasActiveFilter = true;
        IsSearching     = true;
        StatusText      = $"Filter: {SearchResults.Count} items";
    }

    public void ClearFilter()
    {
        _searchCts?.Cancel();
        SearchResults.Clear();
        HasActiveFilter = false;
        IsSearching     = false;
        int itemCount = CountTreeItems();
        StatusText = $"Inventory ({itemCount} items)";
    }

    private void FilterNode(
        InventoryNode? node,
        InventoryFilterViewModel filter,
        Func<UUID, string> nameResolver,
        List<InventorySearchResult> results,
        CancellationToken token)
    {
        if (node == null || token.IsCancellationRequested) return;

        if (node.Data is InventoryItem item && filter.Matches(item, nameResolver))
        {
            results.Add(new InventorySearchResult(
                item.UUID,
                item.Name ?? "(unnamed)",
                GetInventoryTypeName(item),
                item.ParentUUID));
        }

        if (node.Nodes == null) return;

        List<InventoryNode> children;
        try { children = node.Nodes.Values.ToList(); }
        catch (InvalidOperationException) { return; }

        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            FilterNode(child, filter, nameResolver, results, token);
        }
    }

    #endregion
}

#region Data Models

public class InvTreeNode : ObservableObject
{
    public string Name { get; set; } = string.Empty;
    public UUID ItemId { get; set; }
    public bool IsFolder { get; set; }
    public string TypeName { get; set; } = string.Empty;
    public FolderType FolderKind { get; set; } = FolderType.None;
    public MarketplaceFolderRole MarketplaceRole { get; set; } = MarketplaceFolderRole.None;
    public bool IsLibrary { get; set; }
    /// <summary>For a link, the id of the item or folder it points to.</summary>
    public UUID LinkTargetId { get; set; }
    public InvTreeNode? Parent { get; set; }

    public ObservableCollection<InvTreeNode> Children { get; } = [];

    /// <summary>
    /// Fires change notifications for display properties that depend on <see cref="Name"/>.
    /// Call this after setting <see cref="Name"/> directly (it has no SetProperty backing).
    /// </summary>
    public void NotifyNameChanged()
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(DisplayName));
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isWorn;
    public bool IsWorn
    {
        get => _isWorn;
        set
        {
            if (SetProperty(ref _isWorn, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(WornLabel));
            }
        }
    }

    private string _wornSlot = string.Empty;
    public string WornSlot
    {
        get => _wornSlot;
        set
        {
            if (SetProperty(ref _wornSlot, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(WornLabel));
            }
        }
    }

    private bool _isLink;
    public bool IsLink
    {
        get => _isLink;
        set
        {
            if (SetProperty(ref _isLink, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public string DisplayName => IsFolder
        ? $"{FolderIcon} {Name}"
        : IsLink
            ? $"{TypeIcon} {Name} \U0001F517"
            : $"{TypeIcon} {Name}";

    private string FolderIcon
    {
        get
        {
            if (IsLibrary) return "\U0001F4DA";  // 📚 library (always)
            // Marketplace-specific icons take precedence over generic FolderKind
            if (MarketplaceRole == MarketplaceFolderRole.ListingsRoot) return "\U0001F6D2";  // 🛒 listings root
            if (MarketplaceRole == MarketplaceFolderRole.Listing)      return "\U0001F3F7";  // 🏷 listing folder
            return FolderKind switch
            {
                FolderType.Trash              => "\U0001F5D1",  // 🗑 wastebasket
                FolderType.LostAndFound       => "\U0001F4EE",  // 📮 lost+found
                FolderType.CurrentOutfit      => "\U0001F455",  // 👕 t-shirt
                FolderType.MarketplaceVersion => "\U0001F4CB",  // 📋 version folder
                FolderType.MarketplaceStock   => "\U0001F4E6",  // 📦 stock folder
                _                             => "\U0001F4C1",  // 📁 generic folder
            };
        }
    }

    public string WornLabel
    {
        get
        {
            if (!IsWorn || string.IsNullOrEmpty(WornSlot)) return string.Empty;
            if (Enum.TryParse<WearableType>(WornSlot, true, out _))
                return $"\u00b7 Worn on: {WornSlot}";
            return string.Equals(WornSlot, "Attached", StringComparison.OrdinalIgnoreCase)
                ? "\u00b7 Attached"
                : $"\u00b7 Attached to: {WornSlot}";
        }
    }

    public string DisplayText => IsFolder
        ? $"{FolderIcon} {Name}"
        : IsWorn
            ? $"{TypeIcon} {Name} \U0001F4CC {WornSlot}"
            : IsLink
                ? $"{TypeIcon} {Name} \U0001F517"
                : $"{TypeIcon} {Name}";

    private string TypeIcon => TypeName switch
    {
        "Notecard"    => "\U0001F4DD",
        "Script"      => "\U0001F4DC",
        "Texture"     => "\U0001F5BC",
        "Object"      => "\U0001F4E6",
        "Attachment"  => "\U0001F4CE",   // 📎 attachment
        "Sound"       => "\U0001F50A",
        "Animation"   => "\U0001F3AC",
        "Gesture"     => "\U0001F44B",
        "Landmark"    => "\U0001F4CD",
        "Calling Card"=> "\U0001F4C7",
        "Snapshot"    => "\U0001F4F7",
        "Folder"      => "\U0001F4C1",
        "Material"    => "\U0001F48E",   // 💎 PBR material
        "Settings"    => "\U0001F324",   // 🌤 environment settings
        // WearableType names from InventoryWearable.WearableType.ToString()
        "Shape"       => "\U0001F464",   // 👤 body shape
        "Skin"        => "\U0001F642",   // 🙂 face (skin texture)
        "Hair"        => "\U0001F487",   // 💇 hair
        "Eyes"        => "\U0001F441",   // 👁 eyes
        "Shirt"       => "\U0001F455",   // 👕 shirt
        "Pants"       => "\U0001F456",   // 👖 pants
        "Shoes"       => "\U0001F45F",   // 👟 shoes
        "Socks"       => "\U0001F9E6",   // 🧦 socks
        "Jacket"      => "\U0001F9E5",   // 🧥 jacket
        "Gloves"      => "\U0001F9E4",   // 🧤 gloves
        "Undershirt"  => "\U0001F455",   // 👕 undershirt
        "Underpants"  => "\U0001F456",   // 👖 underpants
        "Skirt"       => "\U0001F457",   // 👗 skirt
        "Alpha"       => "\U0001F4A0",   // 💠 alpha layer
        "Tattoo"      => "\u270F",       // ✏ tattoo
        "Physics"     => "\u2699",       // ⚙ physics
        "Universal"   => "\u2728",       // ✨ universal
        _             => "\U0001F4C4"
    };
}

public record InventorySearchResult(
    UUID ItemId,
    string Name,
    string TypeName,
    UUID ParentId)
{
    public string DisplayText => $"{Name} ({TypeName})";
}

#endregion

public class InventoryEditorRequestedEventArgs : EventArgs
{
    public InventoryBase? Item { get; }
    public ObservableObject EditorViewModel { get; }

    public InventoryEditorRequestedEventArgs(InventoryBase? item,
        ObservableObject editorViewModel)
    {
        Item = item;
        EditorViewModel = editorViewModel;
    }
}

public class ItemPropertiesRequestedEventArgs : EventArgs
{
    public InventoryItem Item { get; }
    public ItemPropertiesRequestedEventArgs(InventoryItem item) => Item = item;
}

public class InventoryBackupRequestedEventArgs : EventArgs
{
    public UUID FolderId { get; }
    public string FolderName { get; }
    public InventoryBackupRequestedEventArgs(UUID folderId, string folderName)
    {
        FolderId = folderId;
        FolderName = folderName;
    }
}

public enum InventorySortMode
{
    ByName,
    ByDate,
}
