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

using System;
using LibreMetaverse;
using LibreMetaverse.StructuredData;
using Radegast.Veles.Controls;
using Radegast.Veles.Plugins;
using Radegast.Veles.PluginApi;
using Radegast.Veles.ViewModels;

namespace Radegast.Veles.Core;

/// <summary>
/// Decides what gets read out through a screen reader and when - mirroring Legacy's PR #213
/// filtering (skip your own lines, format by kind) - then hands the final text to whichever
/// <see cref="IScreenReaderBackend"/> a plugin has registered. Plugins never see raw chat/IM
/// events for this purpose; they only implement how to speak a string already decided on here.
/// </summary>
public sealed class ScreenReaderAnnouncer : IDisposable
{
    private readonly RadegastInstanceAvalonia _instance;
    private readonly PluginManager _pluginManager;
    private readonly TextBoxEcho _textBoxEcho;

    public ScreenReaderAnnouncer(RadegastInstanceAvalonia instance, PluginManager pluginManager)
    {
        _instance = instance;
        _pluginManager = pluginManager;
        _instance.NotificationReceived += Instance_NotificationReceived;
        // Each one interrupts the last, so holding an arrow key down doesn't build a queue.
        _textBoxEcho = new TextBoxEcho(() => IsEnabled("accessibility_announce_text_editing"),
            text => Deliver(text, AnnouncementKind.TextEditing, AnnouncementPriority.Urgent));
    }

    /// <summary>Call after a line has passed all display filtering and is about to be shown
    /// in nearby chat (this also covers <see cref="RadegastInstance.ShowNotificationInChat"/>
    /// text, which already flows into nearby chat before reaching here).</summary>
    public void AnnounceChatLine(ChatLine line)
    {
        if (!ShouldConsider(line)) return;
        if (!IsEnabled("accessibility_announce_chat")) return;

        Dispatch(line.DisplayText, AnnouncementKind.Chat, AnnouncementPriority.Normal);
    }

    /// <summary>Call after a line has passed all display filtering and is about to be shown
    /// in an IM session.</summary>
    public void AnnounceIm(ChatLine line, IMSession session)
    {
        if (!ShouldConsider(line)) return;

        bool isGroupOrConference = session.SessionType is IMSessionType.Group or IMSessionType.Conference;
        if (!IsEnabled(isGroupOrConference ? "accessibility_announce_group_ims" : "accessibility_announce_ims"))
            return;

        // line.Text for a non-emote IM already starts with ": " (ParseMessagePose) - adding
        // another ": " here produced "IM: : message". And building the emote case by hand
        // dropped the sender's name entirely, since it's embedded in line.DisplayText, not
        // line.Text. Use DisplayText (From+Text, correctly joined either way) for the emote
        // case, and let Text's own leading ": " serve as the only separator otherwise.
        string label = isGroupOrConference ? session.Label : "IM";
        string text = line.Type == ChatLineType.Emote
            ? $"{label}: {line.DisplayText}"
            : $"{line.From}, {label}{line.Text}";
        Dispatch(text, isGroupOrConference ? AnnouncementKind.GroupIM : AnnouncementKind.PersonalIM,
            AnnouncementPriority.Normal);
    }

    private void Instance_NotificationReceived(object? sender, NotificationViewModel vm)
    {
        // Every NotificationReceived raise site today originates from the simulator, never
        // from something the user opened themselves, so there is nothing to exclude yet. Left
        // as a named check (always true) so a future NotificationViewModel.IsUserInitiated flag
        // has an obvious place to plug in, rather than needing this filter invented from scratch.
        if (!IsUserInitiated(vm)) Announce(vm);
    }

    private static bool IsUserInitiated(NotificationViewModel vm) => false;

    private void Announce(NotificationViewModel vm)
    {
        if (!IsEnabled("accessibility_announce_notifications")) return;
        Dispatch(vm.AnnouncementText, AnnouncementKind.Notification, AnnouncementPriority.Urgent);
    }

    private bool ShouldConsider(ChatLine line)
    {
        if (line.Type is ChatLineType.Self or ChatLineType.History or ChatLineType.DateSeparator) return false;
        if (line.AgentID == _instance.Client.Self.AgentID) return false;
        return true;
    }

    private bool IsEnabled(string perKindSettingKey)
    {
        if (!GetBoolSetting("accessibility_announce_to_screen_reader", false)) return false;
        return GetBoolSetting(perKindSettingKey, true);
    }

    private bool GetBoolSetting(string key, bool defaultValue)
    {
        var osd = _instance.GlobalSettings[key];
        return osd.Type != OSDType.Unknown ? osd.AsBoolean() : defaultValue;
    }

    private void Dispatch(string text, AnnouncementKind kind, AnnouncementPriority priority)
    {
        // Links are read the way the chat shows them (Legacy's #213 did the same with SpeakableText).
        Deliver(ChatLinkHelper.ToSpeakableText(text, _instance), kind, priority);
    }

    private void Deliver(string text, AnnouncementKind kind, AnnouncementPriority priority)
    {
        var backend = _pluginManager.ActiveScreenReaderBackend;
        if (backend == null) return;

        try { backend.Announce(text, kind, priority); }
        catch (Exception ex) { Logger.Debug($"Screen-reader backend '{backend.Name}' threw while announcing.", ex); }
    }

    public void Dispose()
    {
        _instance.NotificationReceived -= Instance_NotificationReceived;
        _textBoxEcho.Dispose();
    }
}
