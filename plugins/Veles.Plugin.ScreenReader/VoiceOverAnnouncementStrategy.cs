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
using System.Runtime.InteropServices;
using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// Posts a VoiceOver announcement via AppKit's accessibility API
/// (NSAccessibilityPostNotificationWithUserInfo with NSAccessibilityAnnouncementRequestedNotification),
/// targeting the main window's native view the same way <c>MacDockIcon</c> (Radegast.Veles.Core)
/// talks to AppKit elsewhere in this codebase - raw Objective-C runtime P/Invoke, no managed
/// Cocoa bridge exists in this project. Unverified against a real Mac/VoiceOver - no such
/// machine was available while writing this; see issue #208.
/// </summary>
internal sealed class VoiceOverAnnouncementStrategy : IAnnounceStrategy
{
    private readonly IPluginContext _ctx;

    public VoiceOverAnnouncementStrategy(IPluginContext ctx) => _ctx = ctx;

    public string Name => "macOS VoiceOver Announcement";

    public bool IsAvailable =>
        OperatingSystem.IsMacOS() && _ctx.MainTopLevel is not null && AppKitAccessibility.Symbols is not null;

    public void Announce(string text, AnnouncementPriority priority)
    {
        var symbols = AppKitAccessibility.Symbols;
        if (symbols == null) return;

        var element = _ctx.MainTopLevel?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (element == IntPtr.Zero) return;

        try
        {
            var dict = Send(ObjC.GetClass("NSMutableDictionary"), ObjC.Sel("dictionary"));

            var nsText = ObjC.SendStr(ObjC.GetClass("NSString"), ObjC.Sel("stringWithUTF8String:"), text);
            ObjC.SendVoid2(dict, ObjC.Sel("setObject:forKey:"), nsText, symbols.AnnouncementKey);

            var priorityValue = priority == AnnouncementPriority.Urgent ? 90 /* High */ : 50 /* Medium */;
            var nsNumber = ObjC.SendInt(ObjC.GetClass("NSNumber"), ObjC.Sel("numberWithInteger:"), priorityValue);
            ObjC.SendVoid2(dict, ObjC.Sel("setObject:forKey:"), nsNumber, symbols.PriorityKey);

            AppKitAccessibility.PostNotificationWithUserInfo(
                element, symbols.AnnouncementRequestedNotification, dict);
        }
        catch (Exception ex)
        {
            LibreMetaverse.Logger.Debug("VoiceOverAnnouncementStrategy failed to announce.", ex);
        }
    }

    private static IntPtr Send(IntPtr receiver, IntPtr selector) => ObjC.Send(receiver, selector);
}

/// <summary>Thin raw Objective-C runtime P/Invoke surface, mirroring <see cref="MacDockIcon"/>.</summary>
internal static class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    public static IntPtr GetClass(string name) => objc_getClass(name);
    public static IntPtr Sel(string name) => sel_registerName(name);

    [DllImport(Lib)] private static extern IntPtr objc_getClass(string name);
    [DllImport(Lib)] private static extern IntPtr sel_registerName(string name);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendStr(IntPtr receiver, IntPtr selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendInt(IntPtr receiver, IntPtr selector, nint arg);

    [DllImport(Lib, EntryPoint = "objc_msgSend")]
    public static extern void SendVoid2(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);
}

/// <summary>
/// AppKit's accessibility-announcement symbols, resolved once and cached. A failed resolution
/// permanently disables the strategy rather than retrying dlsym on every chat line.
/// </summary>
internal static class AppKitAccessibility
{
    private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

    public static readonly AppKitSymbols? Symbols = TryResolve();

    [DllImport(AppKit)]
    public static extern void PostNotificationWithUserInfo(IntPtr element, IntPtr notification, IntPtr userInfo);

    private static AppKitSymbols? TryResolve()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            var appKit = NativeLibrary.Load(AppKit);
            IntPtr ReadConstant(string symbol) => Marshal.ReadIntPtr(NativeLibrary.GetExport(appKit, symbol));
            return new AppKitSymbols(
                ReadConstant("NSAccessibilityAnnouncementRequestedNotification"),
                ReadConstant("NSAccessibilityAnnouncementKey"),
                ReadConstant("NSAccessibilityPriorityKey"));
        }
        catch (Exception ex)
        {
            LibreMetaverse.Logger.Debug("Could not resolve AppKit accessibility symbols.", ex);
            return null;
        }
    }
}

internal sealed record AppKitSymbols(
    IntPtr AnnouncementRequestedNotification, IntPtr AnnouncementKey, IntPtr PriorityKey);
