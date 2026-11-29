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

using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// One way of actually getting text to a screen reader. <see cref="NativeScreenReaderBackend"/>
/// tries its strategies in priority order, one per platform today (<see cref="UiaNotificationStrategy"/>
/// on Windows, <see cref="VoiceOverAnnouncementStrategy"/> on macOS), but this split leaves room
/// for e.g. a future direct NVDA Controller Client strategy without touching the public
/// <c>IScreenReaderBackend</c> contract.
/// </summary>
internal interface IAnnounceStrategy
{
    string Name { get; }
    bool IsAvailable { get; }
    void Announce(string text, AnnouncementPriority priority);
}
