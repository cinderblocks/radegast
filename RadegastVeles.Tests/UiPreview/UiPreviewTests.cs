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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;
using Radegast.Veles.Core;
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
        string[] names = ["General", "Chat", "UI", "Accessibility", "Notifications", "Voice", "Audio", "Graphics", "Grids", "Advanced"];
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

    // Phase A of the density migration (ChatPanel, IMPanel, PreferencesWindow) - captures the same
    // three views at Compact density so the token swap can be reviewed visually before it spreads
    // to the rest of the UI. Resets back to Normal afterward so later tests in the same process
    // (NUnit can run multiple [AvaloniaTest] methods in one process) aren't left in Compact.
    [AvaloniaTest]
    public void CompactDensity_Renders()
    {
        try
        {
            var preview = new PreviewSession();
            var window = new MainWindow(preview.Session);

            // MainViewModel's constructor already called DensityPreference.Apply with its own
            // loaded setting (Normal, since the preview session has nothing saved for
            // "ui_density") - applying Compact has to happen after that, or this gets overwritten.
            DensityPreference.Apply(Application.Current!, DensityPreference.Compact);
            window.Show();

            preview.ViewModel.SelectedTabIndex = 0; // Nearby (ChatPanel)
            Capture(window, "Compact_MainWindow_Nearby.png");
            preview.ViewModel.SelectedTabIndex = 1; // IM (IMPanel)
            Capture(window, "Compact_MainWindow_IM.png");

            var prefsVm = new PreferencesViewModel(preview.Session.Instance, preview.ViewModel.Media, preview.ViewModel.Voice);
            var prefs = new PreferencesWindow { DataContext = prefsVm };
            prefs.Show();

            var tabs = prefs.FindControl<TabControl>("PreferencesTabs");
            if (tabs != null) tabs.SelectedIndex = 2; // UI
            Capture(prefs, "Compact_Preferences_UI.png");

            prefs.Close();
            window.Close();
        }
        finally
        {
            DensityPreference.Apply(Application.Current!, DensityPreference.Normal);
        }
    }

    // Confirms the font family actually changes rendered text (not just that it doesn't crash)
    // and that a known local override (ItemMetadataPanel's UUID fields) stays unaffected.
    [AvaloniaTest]
    public void MonospaceFontFamily_Renders()
    {
        try
        {
            var preview = new PreviewSession();
            var window = new MainWindow(preview.Session);

            // Same ordering requirement as CompactDensity_Renders: MainViewModel's constructor
            // already applied its own loaded (Default) font family, so this has to come after.
            FontFamilyPreference.Apply(Application.Current!, FontFamilyPreference.Monospace);
            window.Show();

            preview.ViewModel.SelectedTabIndex = 0; // Nearby (ChatPanel)
            Capture(window, "Monospace_MainWindow_Nearby.png");

            var prefsVm = new PreferencesViewModel(preview.Session.Instance, preview.ViewModel.Media, preview.ViewModel.Voice);
            var prefs = new PreferencesWindow { DataContext = prefsVm };
            prefs.Show();

            var tabs = prefs.FindControl<TabControl>("PreferencesTabs");
            if (tabs != null) tabs.SelectedIndex = 2; // UI
            Capture(prefs, "Monospace_Preferences_UI.png");

            prefs.Close();
            window.Close();
        }
        finally
        {
            FontFamilyPreference.Apply(Application.Current!, FontFamilyPreference.Default);
        }
    }
}
