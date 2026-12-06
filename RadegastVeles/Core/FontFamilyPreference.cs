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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Radegast.Veles.Core;

/// <summary>
/// Maps the persisted "ui_font_family" setting to a merged ResourceDictionary holding a single
/// "UiFontFamily" resource. Each top-level Window's own XAML root element carries a literal
/// FontFamily="{DynamicResource UiFontFamily}" attribute (mirroring ChatFontSize's FontSize
/// binding on MainWindow's root) - swapping the dictionary re-fonts every open window live.
///
/// This is NOT done via an App-level `Style Selector="Window"` Setter, despite that being the
/// pattern DensityPreference's tokens use successfully in each view's own XAML - a Style's
/// DynamicResource Setter turned out not to re-propagate FontFamily down through an
/// ALREADY-OPEN window's already-realized descendant content when the resource changes (verified
/// empirically: a brand-new window picked up the change fine, but calling Apply() again while a
/// window was already showing left its chat text in the old font, even though Window.FontFamily
/// itself updated correctly). A literal attribute directly on each Window element doesn't have
/// that problem - same mechanism as Density's direct per-view {DynamicResource} usage, which
/// does live-update correctly.
///
/// Reuses DensityPreference's fix for the "a ResourceDictionary can only have one owner" bug:
/// build a fresh dictionary every call rather than reusing a cached instance.
/// </summary>
public static class FontFamilyPreference
{
    public const string Default = "Default";
    public const string SansSerif = "Sans Serif";
    public const string Serif = "Serif";
    public const string Monospace = "Monospace";

    private static ResourceDictionary? _merged;

    public static void Apply(Application app, string? value)
    {
        var dictionary = new ResourceDictionary { ["UiFontFamily"] = Resolve(value) };
        if (_merged != null) app.Resources.MergedDictionaries.Remove(_merged);
        app.Resources.MergedDictionaries.Add(dictionary);
        _merged = dictionary;
    }

    private static FontFamily Resolve(string? value) => value switch
    {
        SansSerif => new FontFamily("Segoe UI,Helvetica Neue,Arial,sans-serif"),
        Serif => new FontFamily("Georgia,Times New Roman,serif"),
        Monospace => new FontFamily("Consolas,Menlo,Courier New,monospace"),
        _ => FontManager.Current.DefaultFontFamily, // "Default" or unset
    };
}
