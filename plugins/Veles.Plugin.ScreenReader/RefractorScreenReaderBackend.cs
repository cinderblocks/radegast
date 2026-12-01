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
using Radegast.Veles.PluginApi;
using Refractor;

namespace Veles.Plugin.ScreenReader;

/// <summary>
/// Speaks/brailles through whichever backend prism picks as best - NVDA, JAWS, UI Automation,
/// SAPI, OneCore or VoiceOver, all behind one call. Replaces this plugin's earlier hand-rolled
/// UIA/NVDA/VoiceOver strategies (see THIRD-PARTY-NOTICES.md for prism's own licensing); prism's
/// NVDA backend talks NVDA's RPC transport directly rather than NV Access's controller client
/// DLL, so that LGPL-2.1 binary is no longer loaded by Veles at all (Legacy still uses it).
///
/// Unlike the old strategies, there is nothing platform-specific here: prism's own registry
/// already covers Windows, macOS (VoiceOver) and Linux (Speech Dispatcher/Orca), so one instance
/// of this class works everywhere Refractor ships a native runtime.
/// </summary>
internal sealed class RefractorScreenReaderBackend : IScreenReaderBackend, IDisposable
{
    private readonly object _gate = new();
    private Prism? _prism;
    private Backend? _current;
    private string _name = "Refractor (unavailable)";
    private bool _isScreenReader;

    public string Name
    {
        get { lock (_gate) return _name; }
    }

    public int Priority => 0;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                EnsureResolved();
                return _current != null;
            }
        }
    }

    public void Announce(string text, AnnouncementKind kind, AnnouncementPriority priority)
    {
        lock (_gate)
        {
            EnsureResolved();
            if (_current == null) return;

            bool interrupt = priority == AnnouncementPriority.Urgent;
            try
            {
                _current.Output(text, interrupt);
            }
            catch (PrismException ex)
            {
                Logger.Debug($"RefractorScreenReaderBackend backend '{_name}' failed to announce; " +
                             "retrying once with a fresh backend.", ex);
                ReleaseCurrent();
                EnsureResolved();
                if (_current == null) return;

                try
                {
                    _current.Output(text, interrupt);
                }
                catch (PrismException retryEx)
                {
                    Logger.Debug("RefractorScreenReaderBackend failed again after retrying.", retryEx);
                    ReleaseCurrent();
                }
            }
        }
    }

    // Must be called with _gate held. Never throws - a failed resolve just leaves _current null,
    // which IsAvailable/Announce both already treat as "nothing to do here".
    private void EnsureResolved()
    {
        if (_current != null) return;

        try
        {
            _prism ??= new Prism();
            Backend backend = _prism.CreateBest();
            _current = backend;
            _name = backend.Name;
            try
            {
                _isScreenReader = backend.GetFeatures().HasFlag(BackendFeatures.IsScreenReader);
            }
            catch (PrismException)
            {
                _isScreenReader = false;
            }
        }
        catch (PrismException ex)
        {
            Logger.Debug("RefractorScreenReaderBackend could not resolve a backend.", ex);
            _current = null;
            _name = "Refractor (unavailable)";
            _isScreenReader = false;
        }
    }

    // Must be called with _gate held.
    private void ReleaseCurrent()
    {
        _current?.Dispose();
        _current = null;
        _name = "Refractor (unavailable)";
        _isScreenReader = false;
    }

    /// <summary>Whether the resolved backend is a screen reader rather than a standalone speech
    /// engine like SAPI/OneCore - lets the settings tab tell the two apart.</summary>
    public bool IsScreenReader
    {
        get { lock (_gate) return _isScreenReader; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            ReleaseCurrent();
            _prism?.Dispose();
            _prism = null;
        }
    }
}
