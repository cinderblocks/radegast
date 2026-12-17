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

namespace Radegast.Veles.Views;

public partial class ScriptDialogOverlay : UserControl
{
    public ScriptDialogOverlay()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Moves keyboard focus onto the notification card itself (Ctrl+Shift+N), reading its full
    /// title/subtitle/message via <c>NotificationRoot</c>'s AutomationProperties.Name, same as
    /// Legacy's Ctrl+Shift+N - then Tab proceeds naturally into its buttons from there.
    /// </summary>
    public void FocusNotification() => NotificationRoot.Focus();
}
