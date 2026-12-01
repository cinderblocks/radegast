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

using Avalonia.Controls;
using Avalonia.Layout;
using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// Code-only Avalonia settings pane shown in the Preferences window. The chat/IM/notification
/// on-off toggles live on Veles's own built-in Accessibility tab (they apply regardless of
/// which backend plugin is installed); this tab only exposes this specific backend's status
/// and a manual test button, since "does this actually reach my screen reader" can't be
/// verified any other way.
/// </summary>
internal sealed class ScreenReaderSettingsControl : UserControl
{
    public ScreenReaderSettingsControl(IPluginContext ctx, RefractorScreenReaderBackend backend)
    {
        // Read IsAvailable first - it's what actually resolves the backend; Name/IsScreenReader
        // only report whatever that resolution already settled on.
        bool available = backend.IsAvailable;
        string statusMessage = !available
            ? "No speech or screen reader backend is available on this system."
            : backend.IsScreenReader
                ? $"{backend.Name} (screen reader): available"
                : $"{backend.Name} (system speech, no screen reader detected): available";

        var statusText = new TextBlock
        {
            Text = statusMessage,
            Margin = new Avalonia.Thickness(0, 0, 0, 8),
        };

        var testButton = new Button { Content = "Send test announcement" };
        testButton.Click += (_, _) =>
            backend.Announce("This is a test announcement from Veles.",
                AnnouncementKind.Notification, AnnouncementPriority.Normal);

        Content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            Margin = new Avalonia.Thickness(8),
            Children = { statusText, testButton },
        };
    }
}
