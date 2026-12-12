/**
 * Radegast Metaverse Client
 * Copyright(c) 2009-2014, Radegast Development Team
 * Copyright(c) 2016-2025, Sjofn, LLC
 * All rights reserved.
 *  
 * Radegast is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Lesser General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 * 
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program.If not, see<https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using LibreMetaverse.StructuredData;
using System.Threading;
using LibreMetaverse;
using System.Reflection;
using System.Threading.Tasks;

namespace Radegast
{
    public partial class FriendsConsole : UserControl
    {
        private readonly RadegastInstanceForms instance;
        private GridClient client => instance.Client;
        private FriendInfo selectedFriend;
        private bool settingFriend = false;
        private readonly object lockOneAtaTime = new object();
        private System.Windows.Forms.Timer refreshTimer;
        private readonly object refreshTimerLock = new object();

        public FriendsConsole(RadegastInstanceForms instance)
        {
            InitializeComponent();
            Disposed += FriendsConsole_Disposed;

            this.instance = instance;

            // Timer used to debounce frequent friend list refreshes to avoid UI stalls
            refreshTimer = new System.Windows.Forms.Timer();
            refreshTimer.Interval = 200; // milliseconds
            refreshTimer.Tick += (s, e) =>
            {
                try
                {
                    refreshTimer.Stop();
                    RefreshFriendsList();
                }
                catch { }
            };

            if (instance.GlobalSettings["show_friends_online_notifications"].Type == OSDType.Unknown)
            {
                instance.GlobalSettings["show_friends_online_notifications"] = OSD.FromBoolean(true);
            }

            if (instance.GlobalSettings["friends_notification_highlight"].Type == OSDType.Unknown)
            {
                instance.GlobalSettings["friends_notification_highlight"] = new OSDBoolean(true);
            }

            // Callbacks
            client.Friends.FriendOffline += Friends_FriendOffline;
            client.Friends.FriendOnline += Friends_FriendOnline;
            client.Friends.FriendshipTerminated += Friends_FriendshipTerminated;
            client.Friends.FriendshipResponse += Friends_FriendshipResponse;
            client.Friends.FriendNames += Friends_FriendNames;
            Load += FriendsConsole_Load;
            instance.Names.NameUpdated += Names_NameUpdated;

            GUI.GuiHelpers.ApplyGuiFixes(this);
        }

        private void Names_NameUpdated(object sender, UUIDNameReplyEventArgs e)
        {
            bool moded = e.Names.Keys.Any(id => client.Friends.FriendList.ContainsKey(id));

            if (moded)
            {
                ThreadingHelper.SafeInvoke(this, () => listFriends.Invalidate(), instance.MonoRuntime);
            }
        }

        private void FriendsConsole_Disposed(object sender, EventArgs e)
        {
            client.Friends.FriendOffline -= Friends_FriendOffline;
            client.Friends.FriendOnline -= Friends_FriendOnline;
            client.Friends.FriendshipTerminated -= Friends_FriendshipTerminated;
            client.Friends.FriendshipResponse -= Friends_FriendshipResponse;
            client.Friends.FriendNames -= Friends_FriendNames;

            try { refreshTimer?.Stop(); } catch { }
            try { refreshTimer?.Dispose(); } catch { }
            refreshTimer = null;
        }

        private void FriendsConsole_Load(object sender, EventArgs e)
        {
            InitializeFriendsList();
            listFriends.Select();
        }

        private void InitializeFriendsList()
        {
            // Try to avoid overlapping updates; if we can't get the lock, skip this update
            if (!Monitor.TryEnter(lockOneAtaTime)) { return; }

            try
            {
                var friends = client.Friends.FriendList.Values
                    .OrderByDescending(fi => fi.IsOnline)
                    .ThenBy(fi => fi.Name, StringComparer.Ordinal)
                    .ToArray();

                UUID selectedId = selectedFriend?.UUID ?? UUID.Zero;

                listFriends.BeginUpdate();
                try
                {
                    listFriends.Items.Clear();
                    if (friends.Length > 0)
                    {
                        listFriends.Items.AddRange(friends);

                        if (selectedId != UUID.Zero)
                        {
                            for (int i = 0; i < listFriends.Items.Count; i++)
                            {
                                if (listFriends.Items[i] is FriendInfo fi && fi.UUID == selectedId)
                                {
                                    listFriends.SelectedIndex = i;
                                    selectedFriend = fi;
                                    break;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    listFriends.EndUpdate();
                }
            }
            finally
            {
                Monitor.Exit(lockOneAtaTime);
            }
        }

        private void RefreshFriendsList()
        {
            InitializeFriendsList();
            SetControls();
        }

        /// <summary>
        /// Schedule a debounced refresh to avoid flooding the UI thread with many immediate updates.
        /// </summary>
        private void QueueRefresh()
        {
            if (this.IsDisposed) return;
            try
            {
                lock (refreshTimerLock)
                {
                    refreshTimer.Stop();
                    refreshTimer.Start();
                }
            }
            catch { }
        }

        private void Friends_FriendNames(object sender, FriendNamesEventArgs e)
        {
            ThreadingHelper.SafeInvoke(this, () => QueueRefresh(), instance.MonoRuntime);
        }

        private void Friends_FriendshipResponse(object sender, FriendshipResponseEventArgs e)
        {
            ThreadingHelper.SafeInvoke(this, () =>
            {
                if (e.Accepted)
                {
                    Task.Run(async () =>
                    {
                        string name = null;
                        try
                        {
                            name = await instance.Names.GetAsync(e.AgentID).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Fallback to synchronous get if async fails
                            try { name = instance.Names.Get(e.AgentID); } catch { name = RadegastInstance.INCOMPLETE_NAME; }
                        }

                        string text = $"{(!string.IsNullOrEmpty(e.AgentName) ? e.AgentName : name)} accepted your friendship offer";

                        ThreadingHelper.SafeInvoke(this, () =>
                        {
                            DisplayNotification(e.AgentID, text);
                            AnnounceForScreenReader(text);
                        }, instance.MonoRuntime);
                    });
                }

                // Debounce frequent updates to avoid UI stalls
                QueueRefresh();
            }, instance.MonoRuntime);
        }

        public static bool TryFindIMTab(RadegastInstanceForms instance, UUID friendID, out IMTabWindow console)
        {
            console = null;

            string tabID = (instance.Client.Self.AgentID ^ friendID).ToString();
            if (instance.TabConsole.TabExists(tabID))
            {
                console = (IMTabWindow)instance.TabConsole.Tabs[tabID].Control;
                return true;
            }
            return false;
        }

        private void DisplayNotification(UUID friendID, string msg)
        {
            IMTabWindow console;
            if (TryFindIMTab(instance, friendID, out console))
            {
                console.TextManager.DisplayNotification(msg);
            }
            instance.ShowNotificationInChat(msg, ChatBufferTextStyle.ObjectChat, instance.GlobalSettings["friends_notification_highlight"]);
        }

        // Helper - announce text to screen readers by invoking protected AccessibilityNotifyClients
        private void AnnounceForScreenReader(string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            try
            {
                MethodInfo mi = typeof(Control).GetMethod("AccessibilityNotifyClients", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null && instance?.MainForm != null)
                {
                    // Use DescriptionChange which is available on supported .NET Framework versions
                    try
                    {
                        mi.Invoke(instance.MainForm, new object[] { AccessibleEvents.DescriptionChange, message });
                    }
                    catch
                    {
                        // best-effort: ignore failures
                    }
                }
            }
            catch
            {
                // Best-effort, ignore failures
            }
        }

        /// <summary>
        /// Resolve a usable display name synchronously with sensible fallbacks to avoid "Loading..." appearing in notifications.
        /// Preference order:
        /// 1) provided knownName (if non-empty)
        /// 2) NameManager.GetAsync (wait)
        /// 3) NameManager.GetLegacyName
        /// 4) FriendInfo.Name from friends list
        /// 5) INCOMPLETE_NAME
        /// </summary>
        private string ResolveNameBlocking(UUID agentId, string knownName = null)
        {
            // Prefer provided known name if it is usable
            if (!string.IsNullOrEmpty(knownName) && knownName != RadegastInstance.INCOMPLETE_NAME)
                return knownName;

            // Try to get the best name from the names manager
            try
            {
                string resolved = instance.Names.Get(agentId);
                if (!string.IsNullOrEmpty(resolved) && resolved != RadegastInstance.INCOMPLETE_NAME)
                    return resolved;
            }
            catch { /* ignore and fallback */ }

            // Fallback to legacy name
            try
            {
                string legacy = instance.Names.GetLegacyName(agentId);
                if (!string.IsNullOrEmpty(legacy) && legacy != RadegastInstance.INCOMPLETE_NAME)
                    return legacy;
            }
            catch { /* ignore and fallback */ }

            // Last fallback: friend list stored name
            try
            {
                if (client.Friends.FriendList.TryGetValue(agentId, out FriendInfo fi) &&
                    !string.IsNullOrEmpty(fi.Name) && fi.Name != RadegastInstance.INCOMPLETE_NAME)
                {
                    return fi.Name;
                }
            }
            catch { }

            return RadegastInstance.INCOMPLETE_NAME;
        }

        private void Friends_FriendOffline(object sender, FriendInfoEventArgs e)
        {
            if (!instance.GlobalSettings["show_friends_online_notifications"]) return;

            ThreadPool.QueueUserWorkItem(sync =>
            {
                string name = ResolveNameBlocking(e.Friend.UUID, e.Friend.Name);
                string text = $"{name} is offline";
                
                ThreadingHelper.SafeInvoke(this, () =>
                {
                    DisplayNotification(e.Friend.UUID, text);
                    AnnounceForScreenReader(text);
                    QueueRefresh();
                }, instance.MonoRuntime);
            });
        }

        private void Friends_FriendOnline(object sender, FriendInfoEventArgs e)
        {
            if (!instance.GlobalSettings["show_friends_online_notifications"]) return;

            ThreadPool.QueueUserWorkItem(sync =>
            {
                string name = ResolveNameBlocking(e.Friend.UUID, e.Friend.Name);
                string text = $"{name} is online";
                
                ThreadingHelper.SafeInvoke(this, () =>
                {
                    DisplayNotification(e.Friend.UUID, text);
                    AnnounceForScreenReader(text);
                    QueueRefresh();
                }, instance.MonoRuntime);
            });
        }

        private void Friends_FriendshipTerminated(object sender, FriendshipTerminatedEventArgs e)
        {
            ThreadPool.QueueUserWorkItem(sync =>
            {
                string name = ResolveNameBlocking(e.AgentID);
                string text = $"Friendship terminated with {name}.";
                
                ThreadingHelper.SafeInvoke(this, () =>
                {
                    DisplayNotification(e.AgentID, text);
                    AnnounceForScreenReader(text);
                    QueueRefresh();
                }, instance.MonoRuntime);
            });
        }

        private void SetControls()
        {
            if (listFriends.SelectedItems.Count == 0)
            {
                pnlActions.Enabled = pnlFriendsRights.Enabled = false;
            }
            else if (listFriends.SelectedItems.Count == 1)
            {
                pnlActions.Enabled = pnlFriendsRights.Enabled = true;
                btnProfile.Enabled = btnIM.Enabled = btnPay.Enabled = btnRemove.Enabled = true;

                FriendInfo friend = (FriendInfo)listFriends.SelectedItems[0];
                lblFriendName.Text = friend.Name + (friend.IsOnline ? " (online)" : " (offline)");

                settingFriend = true;
                chkSeeMeOnline.Checked = friend.CanSeeMeOnline;
                chkSeeMeOnMap.Checked = friend.CanSeeMeOnMap;
                chkModifyMyObjects.Checked = friend.CanModifyMyObjects;
                settingFriend = false;
            }
            else
            {
                btnIM.Enabled = pnlActions.Enabled = true;
                pnlFriendsRights.Enabled = false;
                btnProfile.Enabled = btnPay.Enabled = btnRemove.Enabled = false;
                lblFriendName.Text = "Multiple friends selected";
            }
        }

        private void btnIM_Click(object sender, EventArgs e)
        {
            if (listFriends.SelectedItems.Count == 1)
            {
                selectedFriend = (FriendInfo)listFriends.SelectedItems[0];
                instance.TabConsole.ShowIMTab(selectedFriend.UUID, selectedFriend.Name, true);
            }
            else if (listFriends.SelectedItems.Count > 1)
            {
                List<UUID> participants = new List<UUID>();
                foreach (var item in listFriends.SelectedItems)
                    participants.Add(((FriendInfo)item).UUID);
                UUID tmpID = UUID.Random();
                lblFriendName.Text = "Startings friends conference...";
                instance.ShowNotificationInChat(lblFriendName.Text, ChatBufferTextStyle.Invisible);
                btnIM.Enabled = false;

                _ = Task.Run(async () =>
                    {
                        using (ManualResetEvent started = new ManualResetEvent(false))
                        {
                            UUID sessionID = UUID.Zero;
                            string sessionName = string.Empty;

                            EventHandler<GroupChatJoinedEventArgs> handler = (isender, ie) =>
                                {
                                    if (ie.TmpSessionID == tmpID)
                                    {
                                        sessionID = ie.SessionID;
                                        sessionName = ie.SessionName;
                                        started.Set();
                                    }
                                };

                            client.Self.GroupChatJoined += handler;
                            await client.Self.StartIMConferenceAsync(participants, tmpID);
                            if (started.WaitOne(30 * 1000, false))
                            {
                                instance.TabConsole.BeginInvoke(new MethodInvoker(() =>
                                    {
                                        instance.TabConsole.AddConferenceIMTab(sessionID, sessionName);
                                        instance.TabConsole.SelectTab(sessionID.ToString());
                                    }
                                ));
                            }
                            client.Self.GroupChatJoined -= handler;

                            ThreadingHelper.SafeInvoke(this, QueueRefresh, instance.MonoRuntime);
                        }
                    });
            }
        }

        private void btnProfile_Click(object sender, EventArgs e)
        {
            if (selectedFriend == null) return;

            instance.MainForm.ShowAgentProfile(selectedFriend.Name, selectedFriend.UUID);
        }

        private void chkSeeMeOnline_CheckedChanged(object sender, EventArgs e)
        {
            if (settingFriend) return;

            selectedFriend.CanSeeMeOnline = chkSeeMeOnline.Checked;
            client.Friends.GrantRights(selectedFriend.UUID, selectedFriend.TheirFriendRights);
        }

        private void chkSeeMeOnMap_CheckedChanged(object sender, EventArgs e)
        {
            if (settingFriend) return;

            selectedFriend.CanSeeMeOnMap = chkSeeMeOnMap.Checked;
            client.Friends.GrantRights(selectedFriend.UUID, selectedFriend.TheirFriendRights);
        }

        private void chkModifyMyObjects_CheckedChanged(object sender, EventArgs e)
        {
            if (settingFriend) return;

            selectedFriend.CanModifyMyObjects = chkModifyMyObjects.Checked;
            client.Friends.GrantRights(selectedFriend.UUID, selectedFriend.TheirFriendRights);
        }

        private void btnOfferTeleport_Click(object sender, EventArgs e)
        {
            foreach (var item in listFriends.SelectedItems)
            {
                FriendInfo friend = (FriendInfo)item;
                instance.MainForm.AddNotification(new ntfSendLureOffer(instance, friend.UUID));
            }
        }

        private void btnPay_Click(object sender, EventArgs e)
        {
            if (selectedFriend == null) return;

            (new frmPay(instance, selectedFriend.UUID, selectedFriend.Name, false)).ShowDialog();
        }

        private void btnRemove_Click(object sender, EventArgs e)
        {
            if (selectedFriend == null) return;

            client.Friends.TerminateFriendship(selectedFriend.UUID);
            QueueRefresh();
        }

        public void ShowContextMenu()
        {
            RadegastContextMenuStrip menu = GetContextMenu();
            if (menu.HasSelection) menu.Show(listFriends, listFriends.PointToClient(MousePosition));
        }

        public RadegastContextMenuStrip GetContextMenu()
        {
            RadegastContextMenuStrip friendsContextMenuStrip = new RadegastContextMenuStrip();
            if (listFriends.SelectedItems.Count == 1)
            {
                FriendInfo item = (FriendInfo)listFriends.SelectedItems[0];
                instance.ContextActionManager.AddContributions(friendsContextMenuStrip, typeof(Avatar), item, btnPay.Parent);
                friendsContextMenuStrip.Selection = item.Name;
                friendsContextMenuStrip.HasSelection = true;
            }
            else if (listFriends.SelectedItems.Count > 1)
            {
                instance.ContextActionManager.AddContributions(friendsContextMenuStrip, typeof(ListView), listFriends, btnPay.Parent);
                friendsContextMenuStrip.Selection = "Multiple friends";
                friendsContextMenuStrip.HasSelection = true;
            }
            else
            {
                friendsContextMenuStrip.Selection = null;
                friendsContextMenuStrip.HasSelection = false;
            }
            return friendsContextMenuStrip;
        }

        private void listFriends_DrawItem(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();

            try
            {
                if (e.Index >= 0)
                {
                    var item = ((ListBox)sender).Items[e.Index];
                    if (item is FriendInfo)
                    {
                        var friend = (FriendInfo)((ListBox)sender).Items[e.Index];
                        // Prefer the name stored on the FriendInfo if it is available; fall back to the global NameManager
                        string title;
                        if (!string.IsNullOrEmpty(friend.Name) && friend.Name != RadegastInstance.INCOMPLETE_NAME)
                        {
                            title = friend.Name;
                        }
                        else
                        {
                            title = instance.Names.Get(friend.UUID);
                        }

                        using (var brush = new SolidBrush(e.ForeColor))
                        {
                            e.Graphics.DrawImageUnscaled(imageList1.Images[friend.IsOnline ? 1 : 0], e.Bounds.X, e.Bounds.Y);
                            e.Graphics.DrawString(title, e.Font, brush, e.Bounds.X + 20, e.Bounds.Y + 2);
                        }
                    }
                }
            }
            catch { }

            e.DrawFocusRectangle();
        }

        private void listFriends_SelectedIndexChanged(object sender, EventArgs e)
        {
            selectedFriend = (FriendInfo)listFriends.SelectedItem;
            SetControls();
        }

        private void listFriends_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Apps || (e.Shift && e.KeyCode == Keys.F10)
                || (e.Control && e.KeyCode == RadegastContextMenuStrip.ContexMenuKeyCode))
            {
                e.Handled = e.SuppressKeyPress = true;
                ShowContextMenu();
            }
        }

        private void listFriends_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                ShowContextMenu();
            }
        }

        private void btnRequestTeleport_Click(object sender, EventArgs e)
        {
            if (selectedFriend == null) return;

            instance.MainForm.AddNotification(new ntfSendLureRequest(instance, selectedFriend.UUID));
        }

    }
}
