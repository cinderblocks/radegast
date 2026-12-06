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
/// "UiFontFamily" resource that App.axaml's global `Style Selector="Window"` binds to via
/// DynamicResource - swapping it re-fonts every open window live, the same mechanism as
/// DensityPreference (including its fix for the "a ResourceDictionary can only have one owner"
/// bug: build a fresh dictionary every call rather than reusing a cached instance).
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
