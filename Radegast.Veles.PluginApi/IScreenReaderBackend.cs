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

namespace Radegast.Veles.PluginApi;

/// <summary>What kind of event an announcement came from. <see cref="TextEditing"/> is what the caret
/// landed on in a text box: best spoken only, since a braille display is showing the text box.</summary>
public enum AnnouncementKind { Chat, PersonalIM, GroupIM, ConferenceIM, Notification, TextEditing }

/// <summary>How urgently an announcement should be delivered.</summary>
public enum AnnouncementPriority { Normal, Urgent }

/// <summary>
/// A screen-reader (or other assistive-technology) integration that a plugin can register
/// via <see cref="IPluginContext.RegisterScreenReaderBackend"/>. Veles decides what to
/// announce and when (filtering/formatting chat, IMs and notifications); a backend only
/// decides how to actually deliver the resulting text.
/// </summary>
public interface IScreenReaderBackend
{
    /// <summary>Display name shown in Preferences and plugin diagnostics.</summary>
    string Name { get; }

    /// <summary>
    /// Whether this backend can currently deliver an announcement. Re-checked before every
    /// announcement - must reflect current reality (e.g. "is NVDA running right now"), not a
    /// value cached when the backend was registered.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>When more than one backend is registered and available, the highest wins.</summary>
    int Priority { get; }

    /// <summary>
    /// Deliver an announcement. Called on the UI thread is not guaranteed; implementations
    /// that need it must dispatch themselves. Must not throw - the caller logs and ignores any
    /// exception that escapes, so a failing backend never breaks the chat/IM/notification path
    /// that triggered it.
    /// </summary>
    void Announce(string text, AnnouncementKind kind, AnnouncementPriority priority);
}
