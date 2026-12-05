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

using Avalonia.Styling;

namespace Radegast.Veles.Core;

/// <summary>
/// Maps the persisted "ui_theme" setting ("Dark" / "Light" / "System") to an Avalonia
/// ThemeVariant. Shared by App.axaml.cs (startup) and MainViewModel (live updates) so the
/// mapping lives in exactly one place.
/// </summary>
public static class ThemePreference
{
    public const string Dark = "Dark";
    public const string Light = "Light";
    public const string System = "System";

    public static ThemeVariant Resolve(string? value) => value switch
    {
        Light => ThemeVariant.Light,
        Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default, // "System" or unset - follows the OS
    };
}
