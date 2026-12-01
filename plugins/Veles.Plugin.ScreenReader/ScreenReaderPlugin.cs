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

using Radegast.Veles.PluginApi;

namespace Veles.Plugin.ScreenReader;

[VelesPlugin("Screen Reader",
    Description = "Reads incoming chat, IMs and notifications out through a screen reader or speech engine (NVDA, JAWS, SAPI, OneCore, UI Automation, VoiceOver and more, via prism).",
    Author = "Sjofn LLC",
    Version = "2.0.0",
    Url = "https://radegast.life/")]
public sealed class ScreenReaderPlugin : IVelesPlugin
{
    private const string PreferenceTabId = "screenreader.settings";

    private IPluginContext _ctx = null!;
    private RefractorScreenReaderBackend? _backend;

    public void Attach(IPluginContext context)
    {
        _ctx = context;

        _backend = new RefractorScreenReaderBackend();
        _ctx.RegisterScreenReaderBackend(_backend);

        _ctx.AddPreferenceTab(new PluginPreferenceTab(
            PreferenceTabId,
            "Screen Reader",
            () => new ScreenReaderSettingsControl(_ctx, _backend)));
    }

    public void Detach()
    {
        _ctx.RemovePreferenceTab(PreferenceTabId);
        ReleaseBackend();
    }

    public void Dispose() => ReleaseBackend();

    // Safe to call from both Detach and Dispose regardless of order - unregistering before
    // disposing avoids a race with an in-flight Announce, and nulling the field makes a second
    // call (from whichever of Detach/Dispose runs last) a no-op.
    private void ReleaseBackend()
    {
        if (_backend == null) return;
        _ctx.UnregisterScreenReaderBackend(_backend);
        _backend.Dispose();
        _backend = null;
    }
}
