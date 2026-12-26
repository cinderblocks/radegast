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
using System.ComponentModel;
using Avalonia.Controls;
using Radegast.Veles.ViewModels;

namespace Radegast.Veles.Views;

public partial class ReconnectWindow : Window
{
    public event EventHandler? ReconnectSucceeded;
    public event EventHandler? ReturnToLoginRequested;

    public ReconnectWindow() { InitializeComponent(); }

    public ReconnectWindow(ReconnectViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.ReconnectSucceeded += OnReconnectSucceeded;
        vm.ReturnToLoginRequested += OnReturnToLoginRequested;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        Opened += (_, _) => FocusMostUrgentControl();
    }

    // This dialog can appear unannounced mid-session; whatever a keyboard/screen-reader user
    // most likely needs to act on immediately (entering a now-required MFA code, or cancelling
    // an unwanted auto-reconnect countdown - the exact scenario #249 was about) should already
    // have focus, rather than making them Tab around a dialog they didn't ask for.
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReconnectViewModel.IsMfaRequired) or nameof(ReconnectViewModel.IsCountingDown))
            FocusMostUrgentControl();
    }

    private void FocusMostUrgentControl()
    {
        if (DataContext is not ReconnectViewModel vm) return;
        if (vm.IsMfaRequired) MfaTokenBox.Focus();
        else if (vm.IsCountingDown) CancelAutoReconnectButton.Focus();
    }

    private void OnReconnectSucceeded(object? sender, EventArgs e)
    {
        ReconnectSucceeded?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OnReturnToLoginRequested(object? sender, EventArgs e)
    {
        ReturnToLoginRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    // Stops the countdown no matter how this window closes - including the owning MainWindow
    // force-closing it on logout, which is this window's own Close() call, not a user action
    // routed through Reconnect()/ReturnToLogin()/CancelAutoReconnect() above. Without this the
    // timer survives the close and fires Login() later against an already-disposed session.
    protected override void OnClosed(EventArgs e)
    {
        (DataContext as ReconnectViewModel)?.Cancel();
        base.OnClosed(e);
    }
}
