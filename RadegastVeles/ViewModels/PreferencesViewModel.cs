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
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using LibreMetaverse;
using LibreMetaverse.Messages.Linden;
using LibreMetaverse.StructuredData;
using Radegast.Media;
using Radegast.Veles.Core;
using Radegast.Veles.Rendering;

namespace Radegast.Veles.ViewModels;

public partial class PreferencesViewModel : ObservableObject, IDisposable
{
    private readonly RadegastInstanceAvalonia _instance;
    private readonly MediaViewModel _media;
    private readonly VoiceViewModel? _voice;
    private Settings GlobalSettings => _instance.GlobalSettings;

    // Advanced – Low Memory Mode (disables Scene Viewer + minimaps, tightens cache presets below)
    [ObservableProperty]
    private bool _lowMemoryModeEnabled;

    // General – Asset cache (LibreMetaverse built-in, all asset types)
    [ObservableProperty]
    private bool _assetCacheEnabled = true;

    [ObservableProperty]
    private int _assetCacheMaxSizeMb = 1024;

    [ObservableProperty]
    private int _imageDecodeConcurrency = 2;

    [ObservableProperty]
    private int _decodeReservedRamMb = (int)GridTextureHelper.DefaultDecodeReservedMb;

    [ObservableProperty]
    private double _decodePerDecodeMb = GridTextureHelper.DefaultDecodePerDecodeMb;

    [ObservableProperty]
    private int _skBitmapCacheCap = GridTextureHelper.RecommendSkBitmapCacheCap();

    /// <summary>
    /// Live value of <see cref="GridTextureHelper.MaxConcurrentDecodes"/> after the last tuning call.
    /// Refreshed whenever <see cref="DecodeReservedRamMb"/> or <see cref="DecodePerDecodeMb"/> change.
    /// </summary>
    public int MaxConcurrentDecodes => GridTextureHelper.MaxConcurrentDecodes;

    partial void OnDecodeReservedRamMbChanged(int value) => OnPropertyChanged(nameof(MaxConcurrentDecodes));
    partial void OnDecodePerDecodeMbChanged(double value) => OnPropertyChanged(nameof(MaxConcurrentDecodes));

    /// <summary>
    /// Re-runs <see cref="GridTextureHelper.TuneDecodeGateForAvailableRam"/> with default arguments
    /// and pulls the auto-detected values back into the slider properties so the UI reflects them.
    /// </summary>
    [RelayCommand]
    private void ResetDecodeGateToAuto()
    {
        GridTextureHelper.TuneDecodeGateForAvailableRam();
        DecodeReservedRamMb = (int)GridTextureHelper.DefaultDecodeReservedMb;
        DecodePerDecodeMb   = GridTextureHelper.DefaultDecodePerDecodeMb;
        SkBitmapCacheCap    = GridTextureHelper.RecommendSkBitmapCacheCap();
        GridTextureHelper.SkBitmapCacheCap = SkBitmapCacheCap;
        OnPropertyChanged(nameof(MaxConcurrentDecodes));
        Apply();
    }

    // Cache tab — texture disk cache
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextureDiskCacheSizeText))]
    private bool _textureDiskCacheEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextureDiskCacheSizeText))]
    private string _textureDiskCacheDir = string.Empty;

    [ObservableProperty]
    private int _textureDiskCacheMaxFiles = 8192;

    [ObservableProperty]
    private int _texturePixelCacheMaxMb = TextureDiskCache.DefaultMaxPixelCacheMb;

    [ObservableProperty]
    private string _textureDiskCacheStatusText = string.Empty;

    [ObservableProperty]
    private bool _isClearingTextureDiskCache;

    // Cache tab — bitmap memory cache
    [ObservableProperty]
    private int _textureBitmapCacheCapacity = 2500;

    /// <summary>Live entry count read from the LRU cache; refreshed every second by <see cref="_cacheCountTimer"/>.</summary>
    public int TextureBitmapCacheCount => MapTileCache.CacheCount;

    /// <summary>Fill fraction (0.0–1.0) of the bitmap cache: count ÷ capacity.</summary>
    public double TextureBitmapCacheFill =>
        TextureBitmapCacheCapacity > 0
            ? Math.Min(1.0, (double)MapTileCache.CacheCount / TextureBitmapCacheCapacity)
            : 0.0;

    private readonly DispatcherTimer _cacheCountTimer;

    partial void OnTextureBitmapCacheCapacityChanged(int value) =>
        OnPropertyChanged(nameof(TextureBitmapCacheFill));

    /// <summary>
    /// Human-readable summary of current disk cache size and file count, combining both the
    /// raw J2K tier (.j2k) and the decoded-pixel tier (.ktx2) -- see TextureDiskCache's class
    /// doc comment. Both tiers are cleared together by <see cref="ClearTextureDiskCacheAsync"/>,
    /// so the combined total is what "cache size" means to the user here.
    /// </summary>
    public string TextureDiskCacheSizeText
    {
        get
        {
            long bytes = TextureDiskCache.GetCacheSizeBytes() + TextureDiskCache.GetPixelCacheSizeBytes();
            int  count = TextureDiskCache.GetCacheFileCount() + TextureDiskCache.GetPixelCacheFileCount();
            return $"{count:N0} file(s) · {FormatBytes(bytes)}";
        }
    }

    // Cache tab — name cache
    [ObservableProperty]
    private int _nameCacheDisplayNameMaxAgeHours = 48;

    [ObservableProperty]
    private int _nameCacheDisplayModeIndex;

    [ObservableProperty]
    private string _nameCacheStatusText = string.Empty;

    [ObservableProperty]
    private bool _isClearingNameCache;

    public string NameCacheSizeText =>
        $"{_instance.Names.Count:N0} name(s) · {_instance.Names.CacheFilePath}";

    public static IReadOnlyList<string> NameDisplayModeItems { get; } =
    [
        "Legacy name only  (e.g. Jane Resident)",
        "Smart  (Display name if set, else legacy)",
        "Display name only",
        "Display name + username",
    ];

    [RelayCommand]
    private void RefreshNameCacheStats()
    {
        OnPropertyChanged(nameof(NameCacheSizeText));
        NameCacheStatusText = string.Empty;
    }

    [RelayCommand]
    private void ClearNameCache()
    {
        if (IsClearingNameCache) return;
        IsClearingNameCache = true;
        try
        {
            _instance.Names.CleanCache();
            OnPropertyChanged(nameof(NameCacheSizeText));
            NameCacheStatusText = "Name cache cleared.";
        }
        catch (Exception ex)
        {
            NameCacheStatusText = $"Error: {ex.Message}";
        }
        finally
        {
            IsClearingNameCache = false;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024L                => $"{bytes} B",
        < 1024L * 1024         => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024  => $"{bytes / (1024.0 * 1024):F1} MB",
        _                      => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    // Audio
    [ObservableProperty]
    private bool _soundSystemAvailable;

    [ObservableProperty]
    private string _soundSystemStatus = string.Empty;

    [ObservableProperty]
    private int _masterVolume = 100;

    [ObservableProperty]
    private int _streamVolume = 20;

    [ObservableProperty]
    private int _objectVolume = 50;

    [ObservableProperty]
    private int _uiVolume = 50;

    [ObservableProperty]
    private bool _autoPlay;

    [ObservableProperty]
    private bool _keepUrl;

    [ObservableProperty]
    private bool _objectSoundsEnabled = true;

    [ObservableProperty]
    private bool _mediaMetadataNotificationsEnabled;

    // Paths
    [ObservableProperty]
    private bool _chatLoggingEnabled = true;

    [ObservableProperty]
    private string _chatLogDir = string.Empty;

    [ObservableProperty]
    private string _assetCacheDir = string.Empty;

    // Voice
    [ObservableProperty]
    private bool _voiceSystemAvailable;

    [ObservableProperty]
    private bool _voiceEnabled = true;

    [ObservableProperty]
    private bool _voicePushToTalkEnabled = true;

    [ObservableProperty]
    private bool _voiceAutoConnect;

    [ObservableProperty]
    private int _voiceOutputVolume = 80;

    [ObservableProperty]
    private bool _voiceNoiseSuppression = true;

    [ObservableProperty]
    private bool _voiceHighPassFilter = true;

    [ObservableProperty]
    private bool _voiceAgc;

    [ObservableProperty]
    private bool _voiceEchoCancellation;

    /// <summary>Available microphone input device names. Passes through from VoiceViewModel.</summary>
    public ObservableCollection<string> VoiceInputDevices => _voice?.InputDevices ?? _emptyDevices;
    private static readonly ObservableCollection<string> _emptyDevices = [];

    public string VoiceSelectedInputDevice
    {
        get => _voice?.SelectedInputDevice ?? string.Empty;
        set { if (_voice != null) { _voice.SelectedInputDevice = value; OnPropertyChanged(); } }
    }

    /// <summary>Exposes the live VoiceViewModel for real-time bindings (mic level, test command).</summary>
    public VoiceViewModel? Voice => _voice;

    // Graphics
    [ObservableProperty]
    private bool _ssaoEnabled = true;

    /// <summary>Enable CPU-side frustum culling of off-screen faces in all scene viewers. Default true.</summary>
    [ObservableProperty]
    private bool _frustumCullingEnabled = true;

    /// <summary>GPU hardware occlusion-query occlusion culling for scene objects fully hidden
    /// behind other geometry (e.g. inside a closed room). Default true, but only actually runs on
    /// Medium/High-tier hardware and requires FrustumCullingEnabled too -- see
    /// ISceneViewport.OcclusionCullingEnabled's own doc comment.</summary>
    [ObservableProperty]
    private bool _occlusionCullingEnabled = true;

    /// <summary>Screen-space reflections on low-roughness PBR surfaces (metal floors, glossy/wet
    /// materials). Default FALSE, unlike this session's other Vulkan features -- the first
    /// genuinely per-pixel-scaling cost added this session and the first use of GLSL
    /// specialization constants in this codebase, both real novelty worth explicit opt-in
    /// pending real-world visual validation. Only actually runs on Medium/High-tier hardware --
    /// see ISceneViewport.SsrEnabled's own doc comment.</summary>
    [ObservableProperty]
    private bool _ssrEnabled = false;

    /// <summary>Enable planar water reflections in scene viewers. Default false (costs a full scene pre-pass).</summary>
    [ObservableProperty]
    private bool _waterReflectionsEnabled = false;

    /// <summary>Enable real-time mirror reflections on mirror-flagged Reflection Probe objects
    /// ("hero probes" in SL C++ terms). Default false, same posture as SsrEnabled -- a full scene
    /// redraw, and only actually renders when the region also advertises the MirrorsEnabled
    /// simulator feature (checked by SceneViewerViewModel, not here) and on Medium/High-tier
    /// hardware -- see ISceneViewport.MirrorReflectionsEnabled's own doc comment.</summary>
    [ObservableProperty]
    private bool _mirrorReflectionsEnabled = false;

    /// <summary>Atmospheric distance haze (aerial perspective) on terrain and prims. Default true (cheap).</summary>
    [ObservableProperty]
    private bool _atmosphericsEnabled = true;

    /// <summary>Volumetric god rays (screen-space light shafts toward the sun). Default true, but
    /// only renders on High-tier hardware.</summary>
    [ObservableProperty]
    private bool _godRaysEnabled = true;

    /// <summary>
    /// Real-time shadows: a directional shadow map from the sun/moon plus cubemap
    /// shadows from the nearest in-world "Light" prims. Default false — a full extra
    /// scene depth pass plus up to two small cube-face passes every frame is
    /// meaningful extra GPU cost.
    /// </summary>
    [ObservableProperty]
    private bool _shadowsEnabled = false;

    /// <summary>Scene viewer draw distance in metres (16–512). Default 96.</summary>
    [ObservableProperty]
    private float _sceneViewerDrawDistance = 96f;

    /// <summary>
    /// Avatar rendering-complexity threshold in Veles complexity points (0–500, where
    /// 500 means unlimited/always full). Avatars estimated over this render as a
    /// silhouette, or as a particle cloud well over it. Default 120.
    /// </summary>
    [ObservableProperty]
    private float _avatarComplexityThreshold = 120f;

    /// <summary>
    /// Reports every avatar this viewer renders (its Veles-estimated weight and whether
    /// it's been locally tiered down) to the region's AvatarRenderInfo capability, and
    /// fetches the region's aggregate back to warn you if nearby viewers are having
    /// trouble rendering you. Matches stock SL viewer behavior. Default true.
    /// </summary>
    [ObservableProperty]
    private bool _avatarRenderInfoReportingEnabled = true;

    /// <summary>
    /// Show each nearby avatar's Veles complexity cost under its name tag in the 3D
    /// scene viewer, color-coded by render tier (green/yellow/red). Default false to
    /// avoid clutter for users who don't care about the number.
    /// </summary>
    [ObservableProperty]
    private bool _showAvatarComplexityInNameTags = false;

    /// <summary>Animate flexible prims (physics simulation at ~30 Hz). Default false to save CPU.</summary>
    [ObservableProperty]
    private bool _flexiAnimationEnabled = false;

    // Connection
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReconnectTimeEnabled))]
    private bool _autoReconnect;

    [ObservableProperty]
    private int _reconnectTime = 120;

    public bool IsReconnectTimeEnabled => AutoReconnect;

    partial void OnAutoReconnectChanged(bool value) => OnPropertyChanged(nameof(IsReconnectTimeEnabled));

    // Privacy
    [ObservableProperty]
    private bool _disableLookAt;

    // Radar history
    [ObservableProperty]
    private bool _radarHistoryEnabled = true;

    [ObservableProperty]
    private int _radarHistoryMaxEntries = 500;

    // Chat
    [ObservableProperty]
    private bool _muEmotes;

    [ObservableProperty]
    private bool _noTypingAnim;

    [ObservableProperty]
    private bool _sendTypingNotifications = true;

    [ObservableProperty]
    private bool _chatTimestamps = true;

    [ObservableProperty]
    private bool _imTimestamps = true;

    /// <summary>Base font size for chat/IM message text and anything else that doesn't set
    /// its own - matches Avalonia's own FluentTheme default (14) until the user changes it.</summary>
    [ObservableProperty]
    private double _chatFontSize = 14;

    /// <summary>"Dark" / "Light" / "System" - see Radegast.Veles.Core.ThemePreference.</summary>
    [ObservableProperty]
    private string _uiTheme = ThemePreference.Dark;

    public static IReadOnlyList<string> ThemeOptions { get; } =
        [ThemePreference.Dark, ThemePreference.Light, ThemePreference.System];

    /// <summary>"Normal" / "Compact" - see Radegast.Veles.Core.DensityPreference.</summary>
    [ObservableProperty]
    private string _uiDensity = DensityPreference.Normal;

    public static IReadOnlyList<string> DensityOptions { get; } =
        [DensityPreference.Normal, DensityPreference.Compact];

    /// <summary>"Default" / "Sans Serif" / "Serif" / "Monospace" - see Radegast.Veles.Core.FontFamilyPreference.</summary>
    [ObservableProperty]
    private string _uiFontFamily = FontFamilyPreference.Default;

    public static IReadOnlyList<string> FontFamilyOptions { get; } =
        [FontFamilyPreference.Default, FontFamilyPreference.SansSerif, FontFamilyPreference.Serif, FontFamilyPreference.Monospace];

    [ObservableProperty]
    private bool _resolveUris = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResolveUriPlaintextEnabled))]
    private bool _resolveUrisAsPlaintext;

    public bool IsResolveUriPlaintextEnabled => ResolveUris;

    partial void OnResolveUrisChanged(bool value) => OnPropertyChanged(nameof(IsResolveUriPlaintextEnabled));

    [ObservableProperty]
    private bool _avNameLink;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConferenceAllowFromFriendsEnabled))]
    private bool _ignoreConferenceChats;

    [ObservableProperty]
    private bool _allowConferenceChatsFromFriends;

    public bool IsConferenceAllowFromFriendsEnabled => IgnoreConferenceChats;

    partial void OnIgnoreConferenceChatsChanged(bool value) => OnPropertyChanged(nameof(IsConferenceAllowFromFriendsEnabled));

    [ObservableProperty]
    private int _autoResponseTypeIndex; // 0=WhenBusy, 1=WhenFromNonFriend, 2=Always

    [ObservableProperty]
    private string _autoResponseText = string.Empty;

    public static IReadOnlyList<string> AutoResponseTypeItems { get; } =
    [
        "When in Busy/Do Not Disturb mode",
        "When sender is not a friend",
        "Always",
    ];

    [ObservableProperty]
    private int _invAutoAcceptModeIndex; // 0=Ask, 1=AutoAccept, 2=AutoDiscard

    public static IReadOnlyList<string> InvAutoAcceptModeItems { get; } =
    [
        "Ask",
        "Auto Accept",
        "Auto Discard",
    ];

    // Local notifications
    [ObservableProperty]
    private bool _friendsNotificationHighlight = true;

    [ObservableProperty]
    private bool _transactionNotificationChat = true;

    [ObservableProperty]
    private bool _transactionNotificationDialog = true;

    [ObservableProperty]
    private bool _highlightOnChat = true;

    [ObservableProperty]
    private bool _highlightOnIm = true;

    [ObservableProperty]
    private bool _highlightOnGroupIm = true;

    [ObservableProperty]
    private bool _groupImSound = true;

    [ObservableProperty]
    private bool _mentionMeSound = true;

    // Accessibility
    [ObservableProperty]
    private bool _accessibilityAnnounceToScreenReader;

    [ObservableProperty]
    private bool _accessibilityAnnounceChat = true;

    [ObservableProperty]
    private bool _accessibilityAnnounceIms = true;

    [ObservableProperty]
    private bool _accessibilityAnnounceGroupIms = true;

    [ObservableProperty]
    private bool _accessibilityAnnounceNotifications = true;

    [ObservableProperty]
    private bool _accessibilityAnnounceTextEditing = true;

    /// <summary>What the screen-reader backend plugin registry currently reports, for display
    /// only - re-evaluated each time the Preferences window asks, not kept in sync live.</summary>
    public string ScreenReaderBackendStatus
    {
        get
        {
            var backend = _instance.PluginManager.ActiveScreenReaderBackend;
            return backend == null
                ? "No screen-reader backend plugin is loaded."
                : $"Screen reader backend: {backend.Name} — available";
        }
    }

    // RLV
    [ObservableProperty]
    private bool _rlvEnabled;

    [ObservableProperty]
    private bool _rlvDebugCommands;

    // Grids
    public ObservableCollection<Grid> Grids { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBuiltInGrid))]
    [NotifyPropertyChangedFor(nameof(IsFormActive))]
    [NotifyCanExecuteChangedFor(nameof(RemoveGridCommand))]
    private Grid? _selectedGrid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormActive))]
    private bool _isEditingNewGrid;

    [ObservableProperty]
    private string _editGridId = string.Empty;

    [ObservableProperty]
    private string _editGridName = string.Empty;

    [ObservableProperty]
    private string _editGridLoginUri = string.Empty;

    public bool IsBuiltInGrid => SelectedGrid?.ID is "agni" or "aditi";
    public bool IsFormActive => SelectedGrid != null || IsEditingNewGrid;

    partial void OnSelectedGridChanged(Grid? value)
    {
        if (value == null) { IsEditingNewGrid = false; return; }
        EditGridId = value.ID;
        EditGridName = value.Name;
        EditGridLoginUri = value.LoginURI;
        IsEditingNewGrid = false;
    }

    [RelayCommand]
    private void AddNewGrid()
    {
        SelectedGrid = null;
        EditGridId = string.Empty;
        EditGridName = string.Empty;
        EditGridLoginUri = string.Empty;
        IsEditingNewGrid = true;
    }

    [RelayCommand]
    private void SaveGrid()
    {
        if (string.IsNullOrWhiteSpace(EditGridName) || string.IsNullOrWhiteSpace(EditGridLoginUri)) return;

        var id = string.IsNullOrWhiteSpace(EditGridId)
            ? EditGridName.Trim().ToLowerInvariant().Replace(" ", "_")
            : EditGridId.Trim();

        var grid = new Grid(id, EditGridName.Trim(), EditGridLoginUri.Trim());
        _instance.GridManger.RegisterGrid(grid);

        var existing = Grids.FirstOrDefault(g => g.ID == grid.ID);
        if (existing != null)
            Grids[Grids.IndexOf(existing)] = grid;
        else
            Grids.Add(grid);

        SelectedGrid = grid;
        IsEditingNewGrid = false;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveGrid))]
    private void RemoveGrid()
    {
        if (SelectedGrid == null) return;
        _instance.GridManger.Grids.Remove(SelectedGrid);
        Grids.Remove(SelectedGrid);
        SelectedGrid = null;
    }

    private bool CanRemoveGrid() => SelectedGrid != null && !IsBuiltInGrid;

    [RelayCommand]
    private async Task ClearTextureDiskCacheAsync()
    {
        if (IsClearingTextureDiskCache) return;
        IsClearingTextureDiskCache = true;
        TextureDiskCacheStatusText = "Clearing…";
        await Task.Run(() => TextureDiskCache.Clear()).ConfigureAwait(false);
        IsClearingTextureDiskCache = false;
        OnPropertyChanged(nameof(TextureDiskCacheSizeText));
        TextureDiskCacheStatusText = "Cache cleared.";
    }

    /// <summary>Refresh the cache-size display without clearing.</summary>
    [RelayCommand]
    private void RefreshCacheStats() => OnPropertyChanged(nameof(TextureDiskCacheSizeText));

    public int MaxDecodeConcurrency { get; } = Math.Max(4, Environment.ProcessorCount);

    // Audio device and profile passthroughs — changes take effect immediately in MediaViewModel
    public ObservableCollection<AudioDriverInfo> AudioDevices => _media.AudioDevices;
    public ObservableCollection<AudioProfile> AudioProfiles => _media.AudioProfiles;

    public AudioDriverInfo? SelectedAudioDevice
    {
        get => _media.SelectedAudioDevice;
        set { _media.SelectedAudioDevice = value; OnPropertyChanged(); }
    }

    public AudioProfile? SelectedProfile
    {
        get => _media.SelectedProfile;
        set { _media.SelectedProfile = value; OnPropertyChanged(); }
    }

    [RelayCommand]
    private void LoadProfile()
    {
        _media.LoadProfileCommand.Execute(null);
        // Sync volume snapshot back from MediaViewModel
        MasterVolume = _media.MasterVolume;
        StreamVolume = _media.StreamVolume;
        ObjectVolume = _media.ObjectVolume;
        UiVolume = _media.UiVolume;
        ObjectSoundsEnabled = _media.ObjectSoundsEnabled;
    }

    public PreferencesViewModel(RadegastInstanceAvalonia instance, MediaViewModel media, VoiceViewModel? voice = null)
    {
        _instance = instance;
        _media = media;
        _voice = voice;
        Load();
        _media.PropertyChanged += OnMediaPropertyChanged;

        _cacheCountTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) =>
            {
                OnPropertyChanged(nameof(TextureBitmapCacheCount));
                OnPropertyChanged(nameof(TextureBitmapCacheFill));
            });
        _cacheCountTimer.Start();
    }

    public void Dispose()
    {
        _cacheCountTimer.Stop();
        _media.PropertyChanged -= OnMediaPropertyChanged;
    }

    private void OnMediaPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaViewModel.SoundSystemAvailable))
        {
            SoundSystemAvailable = _media.SoundSystemAvailable;
            SoundSystemStatus = _media.SoundSystemStatus;
        }
    }

    private void Load()
    {
        var s = GlobalSettings;

        LowMemoryModeEnabled = _instance.LowMemoryModeEnabled;

        AssetCacheEnabled = s["asset_cache_enabled"].Type != OSDType.Unknown
            ? s["asset_cache_enabled"].AsBoolean() : true;
        AssetCacheMaxSizeMb = s["asset_cache_max_size_mb"].Type != OSDType.Unknown
            ? s["asset_cache_max_size_mb"].AsInteger() : 1024;
        ImageDecodeConcurrency = s["image_decode_concurrency"].Type != OSDType.Unknown
            ? s["image_decode_concurrency"].AsInteger()
            : Math.Max(1, Environment.ProcessorCount / 2);
        DecodeReservedRamMb = s["decode_reserved_ram_mb"].Type != OSDType.Unknown
            ? s["decode_reserved_ram_mb"].AsInteger() : (int)GridTextureHelper.DefaultDecodeReservedMb;
        DecodePerDecodeMb = s["decode_per_decode_mb"].Type != OSDType.Unknown
            ? s["decode_per_decode_mb"].AsReal() : GridTextureHelper.DefaultDecodePerDecodeMb;
        SkBitmapCacheCap = s["sk_bitmap_cache_cap"].Type != OSDType.Unknown
            ? s["sk_bitmap_cache_cap"].AsInteger() : GridTextureHelper.RecommendSkBitmapCacheCap();

        // Apply immediately (Enabled flags aren't part of the Low Memory Mode preset, only sizes)
        _instance.Client.Settings.AssetCache.Enabled = AssetCacheEnabled;

        // Texture disk cache
        TextureDiskCacheEnabled = s["texture_disk_cache_enabled"].Type != OSDType.Unknown
            ? s["texture_disk_cache_enabled"].AsBoolean() : true;
        TextureDiskCacheDir = s["texture_disk_cache_dir"].Type != OSDType.Unknown
            ? s["texture_disk_cache_dir"].AsString() : TextureDiskCache.CacheDir;
        TextureDiskCacheMaxFiles = s["texture_disk_cache_max_files"].Type != OSDType.Unknown
            ? s["texture_disk_cache_max_files"].AsInteger() : 8192;
        TexturePixelCacheMaxMb = s["texture_pixel_cache_max_mb"].Type != OSDType.Unknown
            ? s["texture_pixel_cache_max_mb"].AsInteger() : TextureDiskCache.DefaultMaxPixelCacheMb;

        // Apply disk cache config immediately so downloads benefit from the stored settings.
        TextureDiskCache.Enabled = TextureDiskCacheEnabled;
        if (!string.IsNullOrWhiteSpace(TextureDiskCacheDir))
            TextureDiskCache.CacheDir = TextureDiskCacheDir;

        // Bitmap memory cache
        TextureBitmapCacheCapacity = s["texture_bitmap_cache_capacity"].Type != OSDType.Unknown
            ? s["texture_bitmap_cache_capacity"].AsInteger() : MapTileCache.DefaultCacheCapacity;

        // Pushes SkBitmapCacheCap/AssetCache.MaxSize/TextureBitmapCacheCapacity/TextureDiskCache.MaxCachedFiles/MaxPixelCacheBytes,
        // substituting the Low Memory Mode preset for these values while it's enabled.
        _instance.ApplyCacheSettings(AssetCacheMaxSizeMb, SkBitmapCacheCap, TextureBitmapCacheCapacity, TextureDiskCacheMaxFiles,
            TexturePixelCacheMaxMb);

        SoundSystemAvailable = _media.SoundSystemAvailable;
        SoundSystemStatus = _media.SoundSystemStatus;
        MasterVolume = _media.MasterVolume;
        StreamVolume = _media.StreamVolume;
        ObjectVolume = _media.ObjectVolume;
        UiVolume = _media.UiVolume;
        AutoPlay = _media.AutoPlay;
        KeepUrl = _media.KeepUrl;
        ObjectSoundsEnabled = _media.ObjectSoundsEnabled;
        MediaMetadataNotificationsEnabled = _media.MediaMetadataNotificationsEnabled;

        ChatLogDir = s["chat_log_dir"].AsString();
        ChatLoggingEnabled = s["chat_logging_enabled"].Type != OSDType.Unknown
            ? s["chat_logging_enabled"].AsBoolean() : true;
        AssetCacheDir = s["asset_cache_dir"].Type != OSDType.Unknown
            ? s["asset_cache_dir"].AsString()
            : _instance.Client.Settings.AssetCache.Dir;

        // Grids — apply persisted user grids to the manager, then populate the display list
        if (s["user_grids"] is OSDArray savedUserGrids)
        {
            foreach (var item in savedUserGrids)
            {
                var g = Grid.FromOSD(item);
                if (g != null) _instance.GridManger.RegisterGrid(g);
            }
        }

        Grids.Clear();
        foreach (var g in _instance.GridManger.Grids)
            Grids.Add(g);

        // Voice
        VoiceSystemAvailable = _voice?.IsAvailable ?? false;
        if (_voice != null)
        {
            VoiceEnabled          = _voice.VoiceEnabled;
            VoicePushToTalkEnabled = _voice.PushToTalkEnabled;
            VoiceAutoConnect      = _voice.AutoConnect;
            VoiceOutputVolume     = _voice.OutputVolume;
            VoiceNoiseSuppression = _voice.NoiseSuppressionEnabled;
            VoiceHighPassFilter   = _voice.HighPassFilterEnabled;
            VoiceAgc              = _voice.AgcEnabled;
            VoiceEchoCancellation = _voice.EchoCancellationEnabled;
        }

        // Graphics
        SsaoEnabled = s["ssao_enabled"].Type != OSDType.Unknown
            ? s["ssao_enabled"].AsBoolean() : true;
        FrustumCullingEnabled = s["frustum_culling_enabled"].Type != OSDType.Unknown
            ? s["frustum_culling_enabled"].AsBoolean() : true;
        OcclusionCullingEnabled = s["occlusion_culling_enabled"].Type != OSDType.Unknown
            ? s["occlusion_culling_enabled"].AsBoolean() : true;
        SsrEnabled = s["ssr_enabled"].Type != OSDType.Unknown
            ? s["ssr_enabled"].AsBoolean() : false;
        WaterReflectionsEnabled = s["water_reflections_enabled"].Type != OSDType.Unknown
            ? s["water_reflections_enabled"].AsBoolean() : false;
        MirrorReflectionsEnabled = s["mirror_reflections_enabled"].Type != OSDType.Unknown
            ? s["mirror_reflections_enabled"].AsBoolean() : false;
        AtmosphericsEnabled = s["atmospherics_enabled"].Type != OSDType.Unknown
            ? s["atmospherics_enabled"].AsBoolean() : true;
        GodRaysEnabled = s["god_rays_enabled"].Type != OSDType.Unknown
            ? s["god_rays_enabled"].AsBoolean() : true;
        ShadowsEnabled = s["shadows_enabled"].Type != OSDType.Unknown
            ? s["shadows_enabled"].AsBoolean() : false;
        SceneViewerDrawDistance = s["scene_draw_distance"].Type != OSDType.Unknown
            ? (float)s["scene_draw_distance"].AsReal() : 96f;
        AvatarComplexityThreshold = s["avatar_complexity_threshold"].Type != OSDType.Unknown
            ? (float)s["avatar_complexity_threshold"].AsReal() : 120f;
        AvatarRenderInfoReportingEnabled = s["avatar_render_info_reporting_enabled"].Type != OSDType.Unknown
            ? s["avatar_render_info_reporting_enabled"].AsBoolean() : true;
        ShowAvatarComplexityInNameTags = s["show_avatar_complexity_in_nametags"].Type != OSDType.Unknown
            ? s["show_avatar_complexity_in_nametags"].AsBoolean() : false;
        FlexiAnimationEnabled = s["flexi_animation_enabled"].Type != OSDType.Unknown
            ? s["flexi_animation_enabled"].AsBoolean() : false;
        FlexiPrimAnimator.AnimationEnabled = FlexiAnimationEnabled;

        // RLV
        RlvEnabled = _instance.RLV?.Enabled ?? false;
        RlvDebugCommands = _instance.RLV?.EnabledDebugCommands ?? false;

        // Connection
        AutoReconnect = s["auto_reconnect"].Type != OSDType.Unknown ? s["auto_reconnect"].AsBoolean() : false;
        ReconnectTime = s["reconnect_time"].Type != OSDType.Unknown ? s["reconnect_time"].AsInteger() : 120;

        // Privacy
        DisableLookAt = s["disable_look_at"].Type != OSDType.Unknown ? s["disable_look_at"].AsBoolean() : false;

        // Radar history
        RadarHistoryEnabled = s["radar_history_enabled"].Type != OSDType.Unknown ? s["radar_history_enabled"].AsBoolean() : true;
        RadarHistoryMaxEntries = s["radar_history_max_entries"].Type != OSDType.Unknown ? s["radar_history_max_entries"].AsInteger() : 500;

        // Chat
        MuEmotes = s["mu_emotes"].Type != OSDType.Unknown ? s["mu_emotes"].AsBoolean() : false;
        NoTypingAnim = s["no_typing_anim"].Type != OSDType.Unknown ? s["no_typing_anim"].AsBoolean() : false;
        SendTypingNotifications = s["send_typing_notifications"].Type != OSDType.Unknown ? s["send_typing_notifications"].AsBoolean() : true;
        ChatTimestamps = s["chat_timestamps"].Type != OSDType.Unknown ? s["chat_timestamps"].AsBoolean() : true;
        ImTimestamps = s["im_timestamps"].Type != OSDType.Unknown ? s["im_timestamps"].AsBoolean() : true;
        ChatFontSize = Math.Clamp(
            s["chat_font_size"].Type != OSDType.Unknown ? s["chat_font_size"].AsReal() : 14, 9, 24);
        UiTheme = s["ui_theme"].Type != OSDType.Unknown ? s["ui_theme"].AsString() : ThemePreference.Dark;
        UiDensity = s["ui_density"].Type != OSDType.Unknown ? s["ui_density"].AsString() : DensityPreference.Normal;
        UiFontFamily = s["ui_font_family"].Type != OSDType.Unknown ? s["ui_font_family"].AsString() : FontFamilyPreference.Default;
        ResolveUris = s["resolve_uris"].Type != OSDType.Unknown ? s["resolve_uris"].AsBoolean() : true;
        ResolveUrisAsPlaintext = s["resolve_uris_as_plaintext"].Type != OSDType.Unknown ? s["resolve_uris_as_plaintext"].AsBoolean() : false;
        AvNameLink = s["av_name_link"].Type != OSDType.Unknown ? s["av_name_link"].AsBoolean() : false;
        IgnoreConferenceChats = s["ignore_conference_chats"].Type != OSDType.Unknown ? s["ignore_conference_chats"].AsBoolean() : false;
        AllowConferenceChatsFromFriends = s["allow_conference_chats_from_friends"].Type != OSDType.Unknown ? s["allow_conference_chats_from_friends"].AsBoolean() : false;
        AutoResponseTypeIndex = s["auto_response_type"].Type != OSDType.Unknown ? s["auto_response_type"].AsInteger() : 0;
        AutoResponseText = s["auto_response_text"].Type != OSDType.Unknown ? s["auto_response_text"].AsString()
            : "The Resident you messaged is in 'busy mode' which means they have requested not to be disturbed.  Your message will still be shown in their IM panel for later viewing.";
        InvAutoAcceptModeIndex = s["inv_auto_accept_mode"].Type != OSDType.Unknown ? s["inv_auto_accept_mode"].AsInteger() : 0;

        // Accessibility
        AccessibilityAnnounceToScreenReader = s["accessibility_announce_to_screen_reader"].Type != OSDType.Unknown ? s["accessibility_announce_to_screen_reader"].AsBoolean() : false;
        AccessibilityAnnounceChat = s["accessibility_announce_chat"].Type != OSDType.Unknown ? s["accessibility_announce_chat"].AsBoolean() : true;
        AccessibilityAnnounceIms = s["accessibility_announce_ims"].Type != OSDType.Unknown ? s["accessibility_announce_ims"].AsBoolean() : true;
        AccessibilityAnnounceGroupIms = s["accessibility_announce_group_ims"].Type != OSDType.Unknown ? s["accessibility_announce_group_ims"].AsBoolean() : true;
        AccessibilityAnnounceNotifications = s["accessibility_announce_notifications"].Type != OSDType.Unknown ? s["accessibility_announce_notifications"].AsBoolean() : true;
        AccessibilityAnnounceTextEditing = s["accessibility_announce_text_editing"].Type != OSDType.Unknown ? s["accessibility_announce_text_editing"].AsBoolean() : true;

        // Local notifications
        FriendsNotificationHighlight = s["friends_notification_highlight"].Type != OSDType.Unknown ? s["friends_notification_highlight"].AsBoolean() : true;
        TransactionNotificationChat = s["transaction_notification_chat"].Type != OSDType.Unknown ? s["transaction_notification_chat"].AsBoolean() : true;
        TransactionNotificationDialog = s["transaction_notification_dialog"].Type != OSDType.Unknown ? s["transaction_notification_dialog"].AsBoolean() : true;
        HighlightOnChat = s["highlight_on_chat"].Type != OSDType.Unknown ? s["highlight_on_chat"].AsBoolean() : true;
        HighlightOnIm = s["highlight_on_im"].Type != OSDType.Unknown ? s["highlight_on_im"].AsBoolean() : true;
        HighlightOnGroupIm = s["highlight_on_group_im"].Type != OSDType.Unknown ? s["highlight_on_group_im"].AsBoolean() : true;
        GroupImSound = s["group_im_sound"].Type != OSDType.Unknown ? s["group_im_sound"].AsBoolean() : true;
        MentionMeSound = s["mention_me_sound"].Type != OSDType.Unknown ? s["mention_me_sound"].AsBoolean() : true;

        // Name cache
        NameCacheDisplayNameMaxAgeHours = _instance.Names.DisplayNameMaxAgeHours;
        NameCacheDisplayModeIndex = (int)_instance.Names.Mode;
        OnPropertyChanged(nameof(NameCacheSizeText));
    }

    public void Apply()
    {
        var s = GlobalSettings;

        s["low_memory_mode_enabled"] = OSD.FromBoolean(LowMemoryModeEnabled);
        _instance.SetLowMemoryModeEnabled(LowMemoryModeEnabled);

        s["asset_cache_enabled"]      = OSD.FromBoolean(AssetCacheEnabled);
        s["asset_cache_max_size_mb"]   = OSD.FromInteger(AssetCacheMaxSizeMb);
        s["image_decode_concurrency"]  = OSD.FromInteger(ImageDecodeConcurrency);
        s["decode_reserved_ram_mb"]    = OSD.FromInteger(DecodeReservedRamMb);
        s["decode_per_decode_mb"]      = OSD.FromReal(DecodePerDecodeMb);
        s["sk_bitmap_cache_cap"]       = OSD.FromInteger(SkBitmapCacheCap);
        _instance.Client.Settings.AssetCache.Enabled = AssetCacheEnabled;

        // Re-tune
        GridTextureHelper.TuneDecodeGateForAvailableRam(DecodeReservedRamMb, DecodePerDecodeMb);
        var availableMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0);
        Logger.Log(
            $"J2K decode gate re-tuned via preferences: MaxConcurrentDecodes={GridTextureHelper.MaxConcurrentDecodes} " +
            $"(available RAM: {availableMb:F0} MB, reserved: {DecodeReservedRamMb} MB, per-decode: {DecodePerDecodeMb:F1} MB)",
            LogLevel.Information);

        // Texture disk cache
        s["texture_disk_cache_enabled"]   = OSD.FromBoolean(TextureDiskCacheEnabled);
        s["texture_disk_cache_max_files"] = OSD.FromInteger(TextureDiskCacheMaxFiles);
        s["texture_pixel_cache_max_mb"]   = OSD.FromInteger(TexturePixelCacheMaxMb);
        TextureDiskCache.Enabled = TextureDiskCacheEnabled;
        if (!string.IsNullOrWhiteSpace(TextureDiskCacheDir))
        {
            s["texture_disk_cache_dir"] = OSD.FromString(TextureDiskCacheDir);
            TextureDiskCache.CacheDir   = TextureDiskCacheDir;
        }
        else
        {
            s.Remove("texture_disk_cache_dir");
        }

        // Bitmap memory cache
        s["texture_bitmap_cache_capacity"] = OSD.FromInteger(TextureBitmapCacheCapacity);

        // Pushes SkBitmapCacheCap/AssetCache.MaxSize/TextureBitmapCacheCapacity/TextureDiskCache.MaxCachedFiles/MaxPixelCacheBytes,
        // substituting the Low Memory Mode preset for these values while it's enabled.
        _instance.ApplyCacheSettings(AssetCacheMaxSizeMb, SkBitmapCacheCap, TextureBitmapCacheCapacity, TextureDiskCacheMaxFiles,
            TexturePixelCacheMaxMb);

        // Push audio changes to MediaViewModel; it will persist them to GlobalSettings
        _media.MasterVolume = MasterVolume;
        _media.StreamVolume = StreamVolume;
        _media.ObjectVolume = ObjectVolume;
        _media.UiVolume = UiVolume;
        _media.AutoPlay = AutoPlay;
        _media.KeepUrl = KeepUrl;
        _media.ObjectSoundsEnabled = ObjectSoundsEnabled;
        _media.MediaMetadataNotificationsEnabled = MediaMetadataNotificationsEnabled;

        // Chat log directory
        if (string.IsNullOrWhiteSpace(ChatLogDir))
            s.Remove("chat_log_dir");
        else
            s["chat_log_dir"] = OSD.FromString(ChatLogDir);

        // Chat logging enabled
        s["chat_logging_enabled"] = OSD.FromBoolean(ChatLoggingEnabled);
        _instance.ChatLog.IsEnabled = ChatLoggingEnabled;
        _instance.ChatLog.BaseDirectory = string.IsNullOrWhiteSpace(ChatLogDir) ? null : ChatLogDir;

        // Asset cache directory
        var defaultCacheDir = Path.Combine(_instance.UserDir, "cache");
        if (!string.IsNullOrWhiteSpace(AssetCacheDir))
        {
            _instance.Client.Settings.AssetCache.Dir = AssetCacheDir;
            if (string.Equals(AssetCacheDir, defaultCacheDir, StringComparison.OrdinalIgnoreCase))
                s.Remove("asset_cache_dir");
            else
                s["asset_cache_dir"] = OSD.FromString(AssetCacheDir);
        }

        // Name cache
        _instance.Names.DisplayNameMaxAgeHours = NameCacheDisplayNameMaxAgeHours;
        _instance.Names.Mode = (NameMode)NameCacheDisplayModeIndex;

        // Voice settings — push to VoiceViewModel and save
        if (_voice != null)
        {
            _voice.VoiceEnabled             = VoiceEnabled;
            _voice.PushToTalkEnabled        = VoicePushToTalkEnabled;
            _voice.AutoConnect              = VoiceAutoConnect;
            _voice.OutputVolume             = VoiceOutputVolume;
            _voice.NoiseSuppressionEnabled  = VoiceNoiseSuppression;
            _voice.HighPassFilterEnabled    = VoiceHighPassFilter;
            _voice.AgcEnabled               = VoiceAgc;
            _voice.EchoCancellationEnabled  = VoiceEchoCancellation;
            _voice.SaveSettings();
            _voice.VoiceSynth.SaveSettings();
        }

        // User grids — persist all non-built-in grids
        var userGrids = new OSDArray();
        foreach (var g in _instance.GridManger.Grids)
        {
            if (g.ID is "agni" or "aditi") continue;
            userGrids.Add(new OSDMap
            {
                ["gridnick"]  = OSD.FromString(g.ID),
                ["gridname"]  = OSD.FromString(g.Name),
                ["platform"]  = OSD.FromString(g.Platform),
                ["loginuri"]  = OSD.FromString(g.LoginURI),
                ["loginpage"] = OSD.FromString(g.LoginPage),
                ["helperuri"] = OSD.FromString(g.HelperURI),
                ["website"]   = OSD.FromString(g.Website),
                ["support"]   = OSD.FromString(g.Support),
                ["register"]  = OSD.FromString(g.Register),
                ["password"]  = OSD.FromString(g.PasswordURL),
                ["version"]   = OSD.FromString(g.Version),
            });
        }
        s["user_grids"] = userGrids;

        // Graphics
        s["ssao_enabled"] = OSD.FromBoolean(SsaoEnabled);
        s["frustum_culling_enabled"] = OSD.FromBoolean(FrustumCullingEnabled);
        s["occlusion_culling_enabled"] = OSD.FromBoolean(OcclusionCullingEnabled);
        s["ssr_enabled"] = OSD.FromBoolean(SsrEnabled);
        s["water_reflections_enabled"] = OSD.FromBoolean(WaterReflectionsEnabled);
        s["mirror_reflections_enabled"] = OSD.FromBoolean(MirrorReflectionsEnabled);
        s["atmospherics_enabled"] = OSD.FromBoolean(AtmosphericsEnabled);
        s["god_rays_enabled"] = OSD.FromBoolean(GodRaysEnabled);
        s["shadows_enabled"] = OSD.FromBoolean(ShadowsEnabled);
        s["scene_draw_distance"] = OSD.FromReal(SceneViewerDrawDistance);
        s["avatar_complexity_threshold"] = OSD.FromReal(AvatarComplexityThreshold);
        s["avatar_render_info_reporting_enabled"] = OSD.FromBoolean(AvatarRenderInfoReportingEnabled);
        s["show_avatar_complexity_in_nametags"] = OSD.FromBoolean(ShowAvatarComplexityInNameTags);
        s["flexi_animation_enabled"] = OSD.FromBoolean(FlexiAnimationEnabled);
        FlexiPrimAnimator.AnimationEnabled = FlexiAnimationEnabled;

        // RLV
        if (_instance.RLV != null)
        {
            _instance.RLV.Enabled = RlvEnabled;
            _instance.RLV.EnabledDebugCommands = RlvDebugCommands;
        }

        // Connection
        s["auto_reconnect"] = OSD.FromBoolean(AutoReconnect);
        s["reconnect_time"] = OSD.FromInteger(ReconnectTime);

        // Privacy
        s["disable_look_at"] = OSD.FromBoolean(DisableLookAt);

        // Radar history
        s["radar_history_enabled"]     = OSD.FromBoolean(RadarHistoryEnabled);
        s["radar_history_max_entries"] = OSD.FromInteger(RadarHistoryMaxEntries);

        // Chat
        s["mu_emotes"] = OSD.FromBoolean(MuEmotes);
        s["no_typing_anim"] = OSD.FromBoolean(NoTypingAnim);
        s["send_typing_notifications"] = OSD.FromBoolean(SendTypingNotifications);
        s["chat_timestamps"] = OSD.FromBoolean(ChatTimestamps);
        s["im_timestamps"] = OSD.FromBoolean(ImTimestamps);
        s["chat_font_size"] = OSD.FromReal(ChatFontSize);
        s["ui_theme"] = OSD.FromString(UiTheme);
        s["ui_density"] = OSD.FromString(UiDensity);
        s["ui_font_family"] = OSD.FromString(UiFontFamily);
        s["resolve_uris"] = OSD.FromBoolean(ResolveUris);
        s["resolve_uris_as_plaintext"] = OSD.FromBoolean(ResolveUrisAsPlaintext);
        s["av_name_link"] = OSD.FromBoolean(AvNameLink);
        s["ignore_conference_chats"] = OSD.FromBoolean(IgnoreConferenceChats);
        s["allow_conference_chats_from_friends"] = OSD.FromBoolean(AllowConferenceChatsFromFriends);
        s["auto_response_type"] = OSD.FromInteger(AutoResponseTypeIndex);
        s["auto_response_text"] = OSD.FromString(AutoResponseText);
        s["inv_auto_accept_mode"] = OSD.FromInteger(InvAutoAcceptModeIndex);

        // Accessibility
        s["accessibility_announce_to_screen_reader"] = OSD.FromBoolean(AccessibilityAnnounceToScreenReader);
        s["accessibility_announce_chat"] = OSD.FromBoolean(AccessibilityAnnounceChat);
        s["accessibility_announce_ims"] = OSD.FromBoolean(AccessibilityAnnounceIms);
        s["accessibility_announce_group_ims"] = OSD.FromBoolean(AccessibilityAnnounceGroupIms);
        s["accessibility_announce_notifications"] = OSD.FromBoolean(AccessibilityAnnounceNotifications);
        s["accessibility_announce_text_editing"] = OSD.FromBoolean(AccessibilityAnnounceTextEditing);

        // Local notifications
        s["friends_notification_highlight"] = OSD.FromBoolean(FriendsNotificationHighlight);
        s["transaction_notification_chat"] = OSD.FromBoolean(TransactionNotificationChat);
        s["transaction_notification_dialog"] = OSD.FromBoolean(TransactionNotificationDialog);
        s["highlight_on_chat"] = OSD.FromBoolean(HighlightOnChat);
        s["highlight_on_im"] = OSD.FromBoolean(HighlightOnIm);
        s["highlight_on_group_im"] = OSD.FromBoolean(HighlightOnGroupIm);
        s["group_im_sound"] = OSD.FromBoolean(GroupImSound);
        s["mention_me_sound"] = OSD.FromBoolean(MentionMeSound);
    }

    // --- Notifications ---
    public ObservableCollection<NotificationChannelEntry> NotificationChannels { get; } = [];
    [ObservableProperty] private bool _isLoadingNotificationPrefs;
    [ObservableProperty] private string _notificationPrefsStatus = string.Empty;

    [RelayCommand]
    private Task LoadNotificationPrefsAsync()
    {
        NotificationChannels.Clear();
        NotificationPrefsStatus = "Notification preferences are not supported by this client.";
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task SaveNotificationPrefsAsync()
    {
        NotificationPrefsStatus = "Notification preferences are not supported by this client.";
        return Task.CompletedTask;
    }
}

public partial class NotificationChannelEntry : ObservableObject
{
    public string Name { get; }
    [ObservableProperty] private bool _isEnabled;

    public NotificationChannelEntry(string name, bool isEnabled)
    {
        Name = name;
        _isEnabled = isEnabled;
    }
}
