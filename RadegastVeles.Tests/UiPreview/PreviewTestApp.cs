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
using Avalonia.Headless;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

[assembly: AvaloniaTestApplication(typeof(Radegast.Veles.Tests.UiPreview.PreviewTestApp))]

namespace Radegast.Veles.Tests.UiPreview;

/// <summary>
/// Headless Application for UI preview tests. Deliberately NOT the real Radegast.Veles.App -
/// its OnFrameworkInitializationCompleted shows a real LoginWindow, sets up a tray icon, and does
/// a single-instance named-pipe check, none of which belong here. Re-declares just the handful
/// of custom resources/styles App.axaml defines, since AvaloniaXamlLoader can only load App.axaml
/// for the exact Radegast.Veles.App type, not a stand-in - keep this in sync if App.axaml's
/// Application.Resources or Application.Styles changes meaningfully (missing the Window
/// FontFamily style here is exactly why FontFamilyPreference changes didn't show up in a preview
/// screenshot despite working correctly in the real app - this class simply never applied it).
/// </summary>
public sealed class PreviewTestApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new Style(x => x.OfType<Window>())
        {
            Setters = { new Setter(Window.FontFamilyProperty, new DynamicResourceExtension("UiFontFamily")) }
        });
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
