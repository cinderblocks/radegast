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

using System.Linq;
using LibreMetaverse;
using Radegast.Veles.ViewModels;

namespace Radegast.Veles.Core;

public partial class RadegastInstanceAvalonia
{
    private void Self_ScriptDialog(object? sender, ScriptDialogEventArgs e)
    {
        // Check mute list
        if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.Object && m.ID == e.ObjectID)) return;
        if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.ByName && m.Name == e.ObjectName)) return;

        var vm = NotificationViewModel.ForScriptDialog(
            Client, e.ObjectName, $"{e.FirstName} {e.LastName}",
            e.Message, e.ButtonLabels, e.ObjectID, e.Channel);
        NotificationReceived?.Invoke(this, vm);
        MediaManager.PlayUISound(UISounds.PieAppear);
    }

    private void Self_ScriptQuestion(object? sender, ScriptQuestionEventArgs e)
    {
        // Check mute list by object name
        if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.ByName && m.Name == e.ObjectName)) return;
        if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.Object && m.ID == e.TaskID)) return;

        var vm = NotificationViewModel.ForPermissions(
            Client, e.Simulator, e.TaskID, e.ItemID,
            e.ObjectName, e.ObjectOwnerName, e.Questions);
        NotificationReceived?.Invoke(this, vm);
    }

    private void Self_LoadURL(object? sender, LoadUrlEventArgs e)
    {
        if (Client.Self.MuteList.Values.Any(m =>
                (m.Type == MuteType.Object && m.ID == e.ObjectID) ||
                (m.Type == MuteType.ByName && m.Name == e.ObjectName) ||
                (m.Type == MuteType.Resident && m.ID == e.OwnerID))) return;

        string ownerName = Names.Get(e.OwnerID);
        var vm = NotificationViewModel.ForLoadUrl(e.ObjectName, ownerName, e.URL, e.Message);
        NotificationReceived?.Invoke(this, vm);
    }

    private void NetCom_InstantMessageReceived(object? sender, InstantMessageEventArgs e)
    {
        InstantMessage msg = e.IM;
        switch (msg.Dialog)
        {
            case InstantMessageDialog.FriendshipOffered:
                // The system account uses this same dialog type for plain text notices (it
                // doesn't actually have anyone to friend) - show it as a chat line instead of
                // a friendship-request popup, matching Legacy's HandleIMFromObject routing.
                if (msg.FromAgentName == "Second Life")
                {
                    ShowNotificationInChat($"{msg.FromAgentName}: {msg.Message}");
                    return;
                }
                NotificationReceived?.Invoke(this, NotificationViewModel.ForFriendshipOffer(Client, msg));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.GroupNotice:
                if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.Group && m.ID == msg.FromAgentID)) return;
                // "Receive group notices" is per membership. The simulator still delivers
                // notices that were already queued, and sometimes live ones too.
                if (!ShouldPresentGroupNotice(msg)) return;
                NotificationReceived?.Invoke(this, NotificationViewModel.ForGroupNotice(Client, msg));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.GroupInvitation:
                NotificationReceived?.Invoke(this, NotificationViewModel.ForGroupInvitation(Client, msg));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.InventoryOffered:
                HandleInventoryOffer(msg);
                break;

            case InstantMessageDialog.TaskInventoryOffered:
                if (Client.Self.MuteList.Values.Any(m => m.Type == MuteType.ByName && m.Name == msg.FromAgentName)) return;
                HandleInventoryOffer(msg);
                break;

            case InstantMessageDialog.RequestTeleport:
            case InstantMessageDialog.GodLikeRequestTeleport:
                if (RLV.Enabled && RLV.Permissions.IsAutoAcceptTp(msg.FromAgentID.Guid))
                {
                    ShowNotificationInChat($"Automatically accepted a teleport request from {msg.FromAgentName}");
                    Client.Self.TeleportLureRespond(msg.FromAgentID, msg.IMSessionID, true);
                    return;
                }
                NotificationReceived?.Invoke(this, NotificationViewModel.ForTeleportOffer(Client, msg));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.RequestLure:
                NotificationReceived?.Invoke(this, NotificationViewModel.ForTeleportRequest(Client, msg));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.MessageBox:
                NotificationReceived?.Invoke(this, NotificationViewModel.ForGenericMessage("Message", msg.Message));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            case InstantMessageDialog.MessageFromObject:
                if (Client.Self.MuteList.Values.Any(m =>
                        (m.Type == MuteType.Object && m.ID == msg.IMSessionID) ||
                        (m.Type == MuteType.ByName && m.Name == msg.FromAgentName) ||
                        (m.Type == MuteType.Resident && m.ID == msg.FromAgentID))) return;
                ShowNotificationInChat($"{msg.FromAgentName}: {msg.Message}");
                break;

            // The counterpart offer-acceptance acks for InventoryOffered/TaskInventoryOffered -
            // SL shows these as a simple confirmation line, not a popup (llimprocessing.cpp
            // IM_INVENTORY_ACCEPTED/IM_INVENTORY_DECLINED).
            case InstantMessageDialog.InventoryAccepted:
                ShowNotificationInChat($"{msg.FromAgentName} accepted your inventory offer.");
                break;

            case InstantMessageDialog.InventoryDeclined:
                ShowNotificationInChat($"{msg.FromAgentName} declined your inventory offer.");
                break;

            // SL's IM_CONSOLE_AND_CHAT_HISTORY: a plain system message tip, no popup.
            case InstantMessageDialog.ConsoleAndChatHistory:
                ShowNotificationInChat(msg.Message);
                break;

            // SL's IM_FROM_TASK_AS_ALERT: an object alert (e.g. a script run-time error)
            // that interrupts as a popup rather than a quiet chat line, unlike MessageFromObject.
            case InstantMessageDialog.FromTaskAsAlert:
                NotificationReceived?.Invoke(this, NotificationViewModel.ForGenericMessage(msg.FromAgentName, msg.Message));
                MediaManager.PlayUISound(UISounds.Alert);
                break;

            // SL's IM_GOTO_URL: another resident (or the system) suggesting a web page;
            // the URL is packed into BinaryBucket, not the message text.
            case InstantMessageDialog.GotoUrl:
                NotificationReceived?.Invoke(this,
                    NotificationViewModel.ForGotoUrl(msg.FromAgentName, Utils.BytesToString(msg.BinaryBucket), msg.Message));
                MediaManager.PlayUISound(UISounds.Alert);
                break;
        }
    }

    private void HandleInventoryOffer(InstantMessage msg)
    {
        var vm = NotificationViewModel.ForInventoryOffer(Client, msg);
        switch (GlobalSettings["inv_auto_accept_mode"].AsInteger())
        {
            case 1:
                vm.Buttons.First(b => b.Label == "Accept").Command.Execute(null);
                return;
            case 2:
                vm.Buttons.First(b => b.Label == "Discard").Command.Execute(null);
                return;
        }
        NotificationReceived?.Invoke(this, vm);
        MediaManager.PlayUISound(UISounds.Alert);
    }

    private void NetCom_AlertMessageReceived(object? sender, AlertMessageEventArgs e)
    {
        if (e.NotificationId == "RegionRestartMinutes")
        {
            int minutes = e.ExtraParams?["MINUTES"].AsInteger() ?? 0;
            string regionName = e.ExtraParams?["NAME"].AsString() ?? string.Empty;
            var vm = NotificationViewModel.ForRegionRestart(Client, regionName, minutes * 60);
            NotificationReceived?.Invoke(this, vm);
        }
        else if (e.NotificationId == "RegionRestartSeconds")
        {
            int seconds = e.ExtraParams?["SECONDS"].AsInteger() ?? 0;
            string regionName = e.ExtraParams?["NAME"].AsString() ?? string.Empty;
            var vm = NotificationViewModel.ForRegionRestart(Client, regionName, seconds);
            NotificationReceived?.Invoke(this, vm);
        }
    }

    private void Friends_CallingCardOffered(object? sender, CallingCardOfferedEventArgs e)
    {
        var vm = NotificationViewModel.ForCallingCardOffer(Client, e);
        NotificationReceived?.Invoke(this, vm);
        MediaManager.PlayUISound(UISounds.Alert);
    }
}
