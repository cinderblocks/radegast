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
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using Radegast.Veles.ViewModels;
using Radegast.Veles.Views;

namespace Radegast.Veles.Tests.UiPreview;

/// <summary>
/// Three global keyboard shortcuts ported from Legacy that Veles never had (parity gaps found
/// auditing MainForm.cs's frmMain_KeyDown against MainWindow.axaml.cs's OnGlobalKeyDown):
/// Ctrl+Shift+1 (Land Info, #136), Ctrl+Shift+N (jump to the waiting notification), and Ctrl+G
/// (goto a clipboard SLURL, or the map at the current position as a fallback).
///
/// Run these one at a time (same as UiPreviewTests, but for a different reason): MainWindow's
/// OnWindowLoaded re-registers its OnGlobalKeyDown via KeyDownEvent.AddClassHandler&lt;TopLevel&gt;
/// every time a new MainWindow is constructed, and class handlers are never unregistered. In
/// production that's harmless (one process, a handful of windows at most); in a single test
/// process running every method here back to back, the first window's handler is still live and
/// races the current test's for the same global key event. Selecting a single test in an IDE
/// runner, or --filter to one FullyQualifiedName, avoids this entirely.
/// </summary>
[Explicit("Renders real app windows; same category as UiPreviewTests - run one at a time, see class doc")]
public class KeyboardShortcutsTests
{
    [AvaloniaTest]
    public void CtrlShiftN_FocusesWaitingNotification()
    {
        var preview = new PreviewSession();
        var window = new MainWindow(preview.Session);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        preview.ViewModel.Notifications.Add(NotificationViewModel.ForGenericMessage(
            "Test Notice", "A message to focus-jump to."));
        Dispatcher.UIThread.RunJobs();

        window.KeyPress(Key.N, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.N, "n");
        Dispatcher.UIThread.RunJobs();

        var focused = window.FocusManager?.GetFocusedElement();
        Assert.That(focused, Is.Not.Null);
        Assert.That((focused as Avalonia.Visual)?.GetVisualAncestors().OfType<ScriptDialogOverlay>().Any(),
            Is.True, "Ctrl+Shift+N should move focus inside the notification overlay.");

        window.Close();
    }

    [AvaloniaTest]
    public void CtrlG_WithNoSlurlOnClipboard_FallsBackToMap()
    {
        var preview = new PreviewSession();
        var window = new MainWindow(preview.Session);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        preview.ViewModel.SelectedTabIndex = 0; // Chat, not World Map - confirms the shortcut switches it

        window.KeyPress(Key.G, RawInputModifiers.Control, PhysicalKey.G, "g");
        Dispatcher.UIThread.RunJobs();

        Assert.That(preview.ViewModel.SelectedTabIndex, Is.EqualTo(2), "Ctrl+G with no clipboard SLURL should switch to the World Map tab.");

        window.Close();
    }

    // ShowLandProfile() constructs LandProfileViewModel and posts a new ProfileWindow via the
    // dispatcher - there's no desktop ApplicationLifetime in this headless harness to enumerate
    // open windows from, so this is a smoke test: if the key binding below is wrong, or
    // LandProfileViewModel throws against a never-logged-in session, RunJobs() surfaces it here.
    [AvaloniaTest]
    public void CtrlShift1_OpensLandInfoWithoutThrowing()
    {
        var preview = new PreviewSession();
        var window = new MainWindow(preview.Session);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPress(Key.D1, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Digit1, "1");
        Dispatcher.UIThread.RunJobs();

        window.Close();
    }
}
