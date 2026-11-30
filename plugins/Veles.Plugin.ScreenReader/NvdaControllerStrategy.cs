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
using System.IO;
using System.Runtime.InteropServices;
using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// Speaks directly to NVDA through its controller client DLL (nvdaController_speakText /
/// _brailleMessage), the same mechanism Legacy's PR #213 uses. Unlike
/// <see cref="UiaNotificationStrategy"/>'s UI Automation notification event, this isn't scoped
/// to whichever app is in the foreground - confirmed by testing on issue #208: NVDA spoke every
/// UIA notification while Veles was focused, but none while a different app had focus, even
/// though a raw UI Automation client still received them all. Ships ahead of the UIA strategy
/// in <see cref="NativeScreenReaderBackend"/> so it wins whenever NVDA is actually running.
/// x86/x64 only - NVDA's controller client has no ARM64 build. The DLLs this loads are
/// third-party (NV Access, LGPL-2.1) - see /THIRD-PARTY-NOTICES.md.
/// </summary>
internal sealed class NvdaControllerStrategy : IAnnounceStrategy
{
    private static readonly bool s_clientLoaded = TryLoadNvdaClient();
    private static DateTime s_checkedAt = DateTime.MinValue;
    private static bool s_running;

    public string Name => "NVDA Controller Client";

    public bool IsAvailable => OperatingSystem.IsWindows() && s_clientLoaded && IsNvdaRunning();

    // NVDA's controller client has no priority concept of its own (unlike UI Automation's
    // NotificationProcessing or macOS's NSAccessibilityPriorityLevel) - it just queues text to
    // speak, so priority is intentionally unused here rather than silently dropped elsewhere.
    public void Announce(string text, AnnouncementPriority priority)
    {
        try
        {
            if (Environment.Is64BitProcess)
            {
                Nvda64.nvdaController_speakText(text);
                Nvda64.nvdaController_brailleMessage(text);
            }
            else
            {
                Nvda32.nvdaController_speakText(text);
                Nvda32.nvdaController_brailleMessage(text);
            }
        }
        catch (Exception ex)
        {
            LibreMetaverse.Logger.Debug("NvdaControllerStrategy failed to announce.", ex);
        }
    }

    // Asking NVDA is a quick local call, but chat can come in bursts - cache for a couple of
    // seconds rather than testing on every line.
    private static bool IsNvdaRunning()
    {
        if ((DateTime.UtcNow - s_checkedAt).TotalSeconds > 2)
        {
            try
            {
                s_running = (Environment.Is64BitProcess
                    ? Nvda64.nvdaController_testIfRunning()
                    : Nvda32.nvdaController_testIfRunning()) == 0;
            }
            catch (Exception ex)
            {
                LibreMetaverse.Logger.Debug("nvdaController_testIfRunning failed.", ex);
                s_running = false;
            }
            s_checkedAt = DateTime.UtcNow;
        }
        return s_running;
    }

    // The main app's own build already copies the vendored client DLLs to <app>\dll\<arch>\
    // (RadegastVeles.csproj's CopyNativeAssemblies target) - AppContext.BaseDirectory is the
    // host process's directory regardless of which plugin assembly is asking, so this plugin
    // needs no copy of its own.
    private static bool TryLoadNvdaClient()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 &&
            RuntimeInformation.ProcessArchitecture != Architecture.X86)
            return false;

        string arch = Environment.Is64BitProcess ? "x64" : "x86";
        string file = Environment.Is64BitProcess ? Nvda64.Dll : Nvda32.Dll;
        string path = Path.Combine(AppContext.BaseDirectory, "dll", arch, file);

        try
        {
            // Loaded by full path here, so the DllImports below bind to it by bare name.
            if (!File.Exists(path) || LoadLibrary(path) == IntPtr.Zero)
            {
                LibreMetaverse.Logger.Debug($"NVDA controller client not available at {path}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LibreMetaverse.Logger.Debug($"Failed to load the NVDA controller client at {path}.", ex);
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    private static class Nvda64
    {
        public const string Dll = "nvdaControllerClient64.dll";
        [DllImport(Dll)] public static extern int nvdaController_testIfRunning();
        [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int nvdaController_speakText(string text);
        [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int nvdaController_brailleMessage(string message);
    }

    private static class Nvda32
    {
        public const string Dll = "nvdaControllerClient32.dll";
        [DllImport(Dll)] public static extern int nvdaController_testIfRunning();
        [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int nvdaController_speakText(string text);
        [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int nvdaController_brailleMessage(string message);
    }
}
