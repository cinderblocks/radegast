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
using System.Reflection;
using LibreMetaverse;
using Radegast.Veles.Core;
using Radegast.Veles.ViewModels;

namespace Radegast.Veles.Tests.UiPreview;

/// <summary>
/// A real, unauthenticated Veles session for visual UI inspection - the exact production
/// RadegastInstanceAvalonia -&gt; AgentSession -&gt; MainWindow path, just never connected to a
/// grid, so every window and ViewModel is the genuine article, not a hand-built stand-in.
/// Settings persist to an isolated "RadegastVelesPreview" app-data folder (the app name alone
/// determines the path - see RadegastInstance.InitializeAppData), never the real user's.
/// </summary>
public sealed class PreviewSession : IDisposable
{
    public AgentSession Session { get; }
    public MainViewModel ViewModel => Session.ViewModel;

    public PreviewSession()
    {
        var client = new GridClient();
        SeedEmptyInventoryStore(client);
        var instance = new RadegastInstanceAvalonia("RadegastVelesPreview", client);
        Session = new AgentSession(instance);

        AddSampleData();
    }

    // A never-logged-in GridClient has no inventory skeleton, so InventoryManager.Store is
    // null until a real login processes one - but several ViewModels (InventoryViewModel among
    // them) assume it's always set and dereference it unconditionally during construction.
    // Store has no public setter (only InventoryManager's own login-packet handling sets it),
    // so this reaches the private backing field directly - a reasonable thing for a preview
    // harness to do, not something production code should ever need.
    private static void SeedEmptyInventoryStore(GridClient client)
    {
        var storeField = typeof(InventoryManager).GetField("_Store", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException("InventoryManager._Store not found - LibreMetaverse internals changed.");
        storeField.SetValue(client.Inventory, new Inventory(client));
    }

    // Enough to see real text rendered - not a fake world, just non-empty windows.
    private void AddSampleData()
    {
        ViewModel.Chat.ChatLines.Add(new ChatLine(DateTime.Now, "Quire Visitor",
            ": hello, this is sample chat text for a UI preview", ChatLineType.Normal, UUID.Random()));
        ViewModel.Chat.ChatLines.Add(new ChatLine(DateTime.Now, "Quire Visitor",
            " waves", ChatLineType.Emote, UUID.Random()));

        var imSession = new IMSession(UUID.Random(), "Quire Visitor", IMSessionType.Personal, UUID.Random());
        imSession.Messages.Add(new ChatLine(DateTime.Now, "Quire Visitor",
            ": a sample instant message", ChatLineType.Normal, UUID.Random()));
        ViewModel.IM.Sessions.Add(imSession);
        ViewModel.IM.SelectedSession = imSession;
        // UpdateStatus() is private and only runs from the normal GetOrCreateSession path;
        // added directly like this, StatusText would be stuck at its construction-time default.
        ViewModel.IM.StatusText = "1 conversation";
    }

    public void Dispose() => Session.Dispose();
}
