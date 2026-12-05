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

namespace Radegast.Veles.Core;

/// <summary>
/// Maps the persisted "ui_density" setting ("Normal" / "Compact") to a merged ResourceDictionary
/// of spacing/padding/size tokens that views reference via {DynamicResource}. Swapping which
/// dictionary is merged re-lays-out every open window live, the same way ThemePreference's
/// RequestedThemeVariant re-themes live - see App.axaml.cs (startup) and MainViewModel (live
/// updates). Normal's values match today's hand-picked spacing exactly; Compact tightens them.
/// </summary>
public static class DensityPreference
{
    public const string Normal = "Normal";
    public const string Compact = "Compact";

    private static ResourceDictionary? _merged;

    // A ResourceDictionary can only ever be merged into one host at a time (Avalonia tracks an
    // "owner" on it) - a single cached instance reused across Apply() calls breaks as soon as a
    // second Application instance exists in the same process (e.g. Avalonia.Headless.NUnit's
    // [AvaloniaTest] creates a fresh Application per test), throwing on AddOwner. Building a new
    // dictionary every call keeps each one single-owner for its whole life.
    public static void Apply(Application app, string? value)
    {
        var dictionary = value == Compact ? BuildCompactTokens() : BuildNormalTokens();
        if (_merged != null) app.Resources.MergedDictionaries.Remove(_merged);
        app.Resources.MergedDictionaries.Add(dictionary);
        _merged = dictionary;
    }

    private static ResourceDictionary BuildNormalTokens() => new()
    {
        ["SpacingXXS"] = 2.0,
        ["SpacingXS"] = 4.0,
        ["SpacingS"] = 6.0,
        ["SpacingM"] = 8.0,
        ["SpacingL"] = 10.0,
        ["SpacingXL"] = 12.0,

        ["PanelInset"] = new Thickness(8),
        ["PanelInsetL"] = new Thickness(10),
        ["PanelInsetXL"] = new Thickness(12),
        ["RowInset2"] = new Thickness(2),
        ["RowInset4"] = new Thickness(4),
        ["SideInset4"] = new Thickness(4, 0),
        ["LogInset"] = new Thickness(4, 4, 4, 0),
        ["ListItemMargin"] = new Thickness(0, 4),

        ["GutterRight4"] = new Thickness(0, 0, 4, 0),
        ["GutterRight6"] = new Thickness(0, 0, 6, 0),
        ["GutterRight8"] = new Thickness(0, 0, 8, 0),
        ["GutterRight12"] = new Thickness(0, 0, 12, 0),
        ["GutterLeft3"] = new Thickness(3, 0, 0, 0),
        ["GutterLeft4"] = new Thickness(4, 0, 0, 0),
        ["GutterLeft6"] = new Thickness(6, 0, 0, 0),
        ["GutterLeft8"] = new Thickness(8, 0, 0, 0),
        ["GutterTop4"] = new Thickness(0, 4, 0, 0),
        ["GutterTop6"] = new Thickness(0, 6, 0, 0),
        ["GutterTop8"] = new Thickness(0, 8, 0, 0),
        ["GutterTop12"] = new Thickness(0, 12, 0, 0),
        ["GutterBottom2"] = new Thickness(0, 0, 0, 2),
        ["GutterBottom4"] = new Thickness(0, 0, 0, 4),
        ["GutterBottom6"] = new Thickness(0, 0, 0, 6),
        ["GutterBottom8"] = new Thickness(0, 0, 0, 8),
        ["GutterBottom10"] = new Thickness(0, 0, 0, 10),
        ["GutterBottom12"] = new Thickness(0, 0, 0, 12),
        ["GutterRightBottom4"] = new Thickness(0, 0, 4, 4),
        ["GutterRightBottom6"] = new Thickness(0, 0, 6, 6),
        ["GutterRightBottom8"] = new Thickness(0, 0, 8, 4),
        ["GutterRightBottom8Thin"] = new Thickness(0, 0, 8, 2),
        ["GutterRight16Bottom4"] = new Thickness(0, 0, 16, 4),
        ["GutterTop8Bottom4"] = new Thickness(0, 8, 0, 4),
        ["RowMarginTight"] = new Thickness(0, 2, 0, 0),
        ["ListItemMarginTight"] = new Thickness(0, 2),
        ["DateSepMargin"] = new Thickness(4, 6, 4, 4),
        ["ButtonChipMargin"] = new Thickness(2, 1),

        ["ControlPaddingThin"] = new Thickness(4, 1),
        ["ControlPaddingTiny"] = new Thickness(2, 1),
        ["ControlPaddingSmall"] = new Thickness(6, 2),
        ["ControlPaddingTight"] = new Thickness(4, 2),
        ["ControlPaddingDefault"] = new Thickness(8, 2),
        ["ControlPaddingMedium"] = new Thickness(6, 4),
        ["ControlPaddingWide"] = new Thickness(8, 4),
        ["ControlPaddingWideTall"] = new Thickness(8, 6),
        ["ControlPaddingLarge"] = new Thickness(10, 8),

        ["IconButtonWidth"] = 32.0,
        ["IconButtonHeight"] = 28.0,
    };

    private static ResourceDictionary BuildCompactTokens() => new()
    {
        ["SpacingXXS"] = 1.0,
        ["SpacingXS"] = 2.0,
        ["SpacingS"] = 4.0,
        ["SpacingM"] = 6.0,
        ["SpacingL"] = 8.0,
        ["SpacingXL"] = 9.0,

        ["PanelInset"] = new Thickness(6),
        ["PanelInsetL"] = new Thickness(7),
        ["PanelInsetXL"] = new Thickness(9),
        ["RowInset2"] = new Thickness(1),
        ["RowInset4"] = new Thickness(2),
        ["SideInset4"] = new Thickness(2, 0),
        ["LogInset"] = new Thickness(2, 2, 2, 0),
        ["ListItemMargin"] = new Thickness(0, 3),

        ["GutterRight4"] = new Thickness(0, 0, 2, 0),
        ["GutterRight6"] = new Thickness(0, 0, 4, 0),
        ["GutterRight8"] = new Thickness(0, 0, 6, 0),
        ["GutterRight12"] = new Thickness(0, 0, 9, 0),
        ["GutterLeft3"] = new Thickness(2, 0, 0, 0),
        ["GutterLeft4"] = new Thickness(2, 0, 0, 0),
        ["GutterLeft6"] = new Thickness(4, 0, 0, 0),
        ["GutterLeft8"] = new Thickness(6, 0, 0, 0),
        ["GutterTop4"] = new Thickness(0, 3, 0, 0),
        ["GutterTop6"] = new Thickness(0, 4, 0, 0),
        ["GutterTop8"] = new Thickness(0, 6, 0, 0),
        ["GutterTop12"] = new Thickness(0, 9, 0, 0),
        ["GutterBottom2"] = new Thickness(0, 0, 0, 1),
        ["GutterBottom4"] = new Thickness(0, 0, 0, 3),
        ["GutterBottom6"] = new Thickness(0, 0, 0, 4),
        ["GutterBottom8"] = new Thickness(0, 0, 0, 6),
        ["GutterBottom10"] = new Thickness(0, 0, 0, 7),
        ["GutterBottom12"] = new Thickness(0, 0, 0, 9),
        ["GutterRightBottom4"] = new Thickness(0, 0, 3, 3),
        ["GutterRightBottom6"] = new Thickness(0, 0, 4, 4),
        ["GutterRightBottom8"] = new Thickness(0, 0, 6, 3),
        ["GutterRightBottom8Thin"] = new Thickness(0, 0, 6, 1),
        ["GutterRight16Bottom4"] = new Thickness(0, 0, 12, 3),
        ["GutterTop8Bottom4"] = new Thickness(0, 6, 0, 3),
        ["RowMarginTight"] = new Thickness(0, 1, 0, 0),
        ["ListItemMarginTight"] = new Thickness(0, 1),
        ["DateSepMargin"] = new Thickness(2, 4, 2, 2),
        ["ButtonChipMargin"] = new Thickness(1, 1),

        ["ControlPaddingThin"] = new Thickness(3, 1),
        ["ControlPaddingTiny"] = new Thickness(1, 1),
        ["ControlPaddingSmall"] = new Thickness(4, 1),
        ["ControlPaddingTight"] = new Thickness(2, 1),
        ["ControlPaddingDefault"] = new Thickness(6, 1),
        ["ControlPaddingMedium"] = new Thickness(4, 3),
        ["ControlPaddingWide"] = new Thickness(6, 3),
        ["ControlPaddingWideTall"] = new Thickness(6, 4),
        ["ControlPaddingLarge"] = new Thickness(7, 5),

        ["IconButtonWidth"] = 28.0,
        ["IconButtonHeight"] = 24.0,
    };
}
