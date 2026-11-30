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
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Threading;
using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// Default <see cref="IScreenReaderBackend"/> shipped with Veles. Tries its internal strategies
/// in priority order and reports the name/availability of whichever one actually works on the
/// current platform. On Windows, NVDA is spoken to directly through its controller client when
/// it's running - the UI Automation notification event (next in line) only reaches a screen
/// reader while Veles is the foreground app (confirmed on issue #208), but still reaches JAWS
/// and Narrator uniformly through one mechanism when it is. macOS posts a VoiceOver announcement
/// via AppKit's accessibility API. Linux has no accessibility-API bridge in this codebase yet, so
/// this backend reports itself unavailable there rather than attempting anything.
/// </summary>
internal sealed class NativeScreenReaderBackend : IScreenReaderBackend
{
    private readonly IAnnounceStrategy[] _strategies;

    public NativeScreenReaderBackend(IPluginContext ctx)
    {
        _strategies =
        [
            new NvdaControllerStrategy(),
            new UiaNotificationStrategy(ctx),
            new VoiceOverAnnouncementStrategy(ctx)
        ];
    }

    public string Name =>
        _strategies.FirstOrDefault(s => s.IsAvailable)?.Name ?? "Native Screen Reader (unavailable)";

    public int Priority => 0;

    public bool IsAvailable => _strategies.Any(s => s.IsAvailable);

    public void Announce(string text, AnnouncementKind kind, AnnouncementPriority priority)
    {
        var strategy = _strategies.FirstOrDefault(s => s.IsAvailable);
        if (strategy == null) return;

        if (Dispatcher.UIThread.CheckAccess())
            strategy.Announce(text, priority);
        else
            Dispatcher.UIThread.Post(() => strategy.Announce(text, priority));
    }
}

/// <summary>
/// Raises a UI Automation notification event on the main window's automation provider.
/// Confirmed (issue #208) to be the only mechanism that reliably reaches a UI Automation
/// client (NVDA, JAWS, Narrator) regardless of whether it has already visited the window -
/// live-region bindings on ListBox/TextBlock do not reliably announce on Avalonia 12.x.
/// </summary>
internal sealed class UiaNotificationStrategy : IAnnounceStrategy
{
    private readonly IPluginContext _ctx;

    public UiaNotificationStrategy(IPluginContext ctx) => _ctx = ctx;

    public string Name => "Windows UI Automation Notification";

    public bool IsAvailable => OperatingSystem.IsWindows() && _ctx.MainTopLevel is Window;

    public void Announce(string text, AnnouncementPriority priority)
    {
        if (_ctx.MainTopLevel is not Window window) return;

        try
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(window);
            var automationNodeType = Type.GetType(
                "Avalonia.Win32.Automation.AutomationNode, Avalonia.Win32.Automation", true)!;
            var node = automationNodeType
                .GetMethod("GetOrCreate", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [peer])!;

            var unk = new StrategyBasedComWrappers()
                .GetOrCreateComInterfaceForObject(node, CreateComInterfaceFlags.None);
            var iid = new Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c"); // IRawElementProviderSimple
            Marshal.QueryInterface(unk, in iid, out var provider);
            try
            {
                // ImportantAll interrupts current speech; All queues behind it.
                var processing = priority == AnnouncementPriority.Urgent ? 0 : 2;
                UiaRaiseNotificationEvent(provider, 4 /* Other */, processing, text, Guid.NewGuid().ToString());
            }
            finally
            {
                Marshal.Release(provider);
                Marshal.Release(unk);
            }
        }
        catch (Exception ex)
        {
            // Reflection into an internal Avalonia type is inherently fragile across Avalonia
            // versions, and this runs on every chat line/IM/notification - never let a failure
            // here propagate back into the chat/IM path that triggered it.
            LibreMetaverse.Logger.Debug("UiaNotificationStrategy failed to announce.", ex);
        }
    }

    [DllImport("UIAutomationCore.dll", CharSet = CharSet.Unicode)]
    private static extern int UiaRaiseNotificationEvent(IntPtr provider, int kind, int processing,
        [MarshalAs(UnmanagedType.BStr)] string text, [MarshalAs(UnmanagedType.BStr)] string activityId);
}
