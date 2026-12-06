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
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Material.Icons.Avalonia;

[assembly: AvaloniaTestApplication(typeof(Radegast.Veles.Tests.UiPreview.PreviewTestApp))]

namespace Radegast.Veles.Tests.UiPreview;

/// <summary>
/// Headless Application for UI preview tests. Deliberately NOT the real Radegast.Veles.App -
/// its OnFrameworkInitializationCompleted shows a real LoginWindow, sets up a tray icon, and does
/// a single-instance named-pipe check, none of which belong here. Re-declares just the handful
/// of custom resources/styles App.axaml defines, since AvaloniaXamlLoader can only load App.axaml
/// for the exact Radegast.Veles.App type, not a stand-in - keep this in sync if App.axaml's
/// Application.Resources or Application.Styles changes meaningfully. Missing the
/// MaterialIconStyles here is exactly why MaterialIcon controls first rendered as blank gray
/// boxes in a preview screenshot - no control template without it, even though the
/// Kind/Foreground/etc. properties were all set correctly. (FontFamilyPreference's
/// "UiFontFamily" resource doesn't need anything here - it's consumed via a local
/// FontFamily="{DynamicResource ...}" attribute on each Window's own root element, not an
/// App-level style, precisely because a style-based DynamicResource turned out not to live-update
/// an already-open window's already-realized descendant content - see
/// FontFamilyPreference.cs's doc comment. That's a different concern from MaterialIconStyles,
/// which just supplies a control template every window needs from first render, live-update
/// or not.)
/// </summary>
public sealed class PreviewTestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new MaterialIconStyles(null));
        RequestedThemeVariant = ThemeVariant.Dark;

        Resources["VelesMutedForeground"] = new SolidColorBrush(Color.Parse("#99FFFFFF"));
        Resources["VelesWarningForeground"] = new SolidColorBrush(Colors.OrangeRed);
    }

    /// <summary>Found by name via Avalonia.Headless's AvaloniaTestApplicationAttribute convention
    /// (the same convention RadegastVeles/Program.cs's own BuildAvaloniaApp uses).</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<PreviewTestApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
