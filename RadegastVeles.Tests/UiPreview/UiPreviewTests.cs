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
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using Radegast.Veles.ViewModels;
using Radegast.Veles.Views;

namespace Radegast.Veles.Tests.UiPreview;

/// <summary>
/// Renders real Veles windows off-screen for manual visual inspection, with no login required.
/// Not part of the normal suite - [Explicit] so these only run when asked for, since they exist
/// to produce a PNG to look at, not to assert anything. Run with e.g.:
///   dotnet test RadegastVeles.Tests --filter "FullyQualifiedName~UiPreviewTests" -- NUnit.DefaultTestNamePattern= --filter-not-category=
/// (or select the test explicitly in an IDE test runner, which always runs [Explicit] tests you pick directly).
/// </summary>
[Explicit("Produces a screenshot for manual inspection; doesn't assert anything")]
public sealed class UiPreviewTests
{
    private static readonly string OutputDir =
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "ui-preview-output");

    private static void Capture(TopLevel topLevel, string fileName)
    {
        Directory.CreateDirectory(OutputDir);
        Dispatcher.UIThread.RunJobs();
        var frame = topLevel.CaptureRenderedFrame();
        frame?.Save(Path.Combine(OutputDir, fileName), new PngBitmapEncoderOptions());
    }

    // PreviewSession is deliberately never disposed here. MainWindow's Loaded handler doesn't
    // actually run synchronously within Show() under the headless platform - Dispatcher.UIThread
    // .RunJobs() called from inside an already-executing [AvaloniaTest] body doesn't drain it
    // either (dispatcher reentrancy), so it's still pending when the test method would otherwise
    // return. Disposing PreviewSession (which tears down NetCom et al. via AgentSession.Dispose
    // -> RadegastInstance.CleanUp) before that deferred Loaded handler finally runs made it crash
    // on a just-nulled NetCom. These are short, isolated test-process runs, so leaking the
    // never-connected session for the rest of the process is harmless.

    [AvaloniaTest]
    public void MainWindow_Renders()
    {
        var preview = new PreviewSession();
        var window = new MainWindow(preview.Session);
        window.Show();

        Capture(window, "MainWindow.png");

        window.Close();
    }

    [AvaloniaTest]
    public void PreferencesWindow_Tabs_Render()
    {
        var preview = new PreviewSession();
        var mainWindow = new MainWindow(preview.Session);
        mainWindow.Show();

        var prefsVm = new PreferencesViewModel(preview.Session.Instance, preview.ViewModel.Media, preview.ViewModel.Voice);
        var prefs = new PreferencesWindow { DataContext = prefsVm };
        prefs.Show();

        var tabs = prefs.FindControl<TabControl>("PreferencesTabs");
        string[] names = ["General", "Chat", "Appearance", "Accessibility", "Notifications", "Voice", "Audio", "Graphics", "Grids", "Advanced"];
        for (int i = 0; i < names.Length && tabs != null; i++)
        {
            tabs.SelectedIndex = i;
            Capture(prefs, $"Preferences_{names[i]}.png");
        }

        prefs.Close();
        mainWindow.Close();
    }

    [AvaloniaTest]
    public void MainWindow_Tabs_Render()
    {
        var preview = new PreviewSession();
        var window = new MainWindow(preview.Session);
        window.Show();

        string[] names = ["Nearby", "IM", "WorldMap", "Objects", "Inventory", "Friends", "Groups", "Region", "Appearance"];
        for (int i = 0; i < names.Length; i++)
        {
            preview.ViewModel.SelectedTabIndex = i;
            Capture(window, $"MainWindow_{names[i]}.png");
        }

        window.Close();
    }
}
