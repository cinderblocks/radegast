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

using Avalonia.Controls;
using Avalonia.Layout;
using LibreMetaverse;
using Radegast.Veles.PluginApi;

namespace Veles.Plugin.Automation.UI;

/// <summary>
/// Preference-tab panel for AutoSit. Built entirely in code to avoid AXAML
/// compilation dependencies on the host application.
/// </summary>
internal sealed class AutoSitPanel : UserControl
{
    private readonly CheckBox _enabledBox;
    private readonly TextBox _targetBox;
    private readonly TextBox _targetNameBox;

    public AutoSitPanel(IPluginContext ctx, bool enabled, UUID target, string targetName)
    {
        _enabledBox = new CheckBox
        {
            Content = "Automatically sit when standing",
            IsChecked = enabled,
        };

        _targetBox = new TextBox
        {
            Text = target == UUID.Zero ? string.Empty : target.ToString(),
            PlaceholderText = "Object UUID",
        };

        _targetNameBox = new TextBox
        {
            Text = targetName,
            PlaceholderText = "(name, optional)",
        };

        var useSeatButton = new Button { Content = "Use current seat" };
        useSeatButton.Click += (_, _) =>
        {
            var sittingOn = ctx.Client.Self.SittingOn;
            if (sittingOn == 0)
            {
                ctx.LogToChat("[AutoSit] You aren't sitting on anything right now.");
                return;
            }

            var sim = ctx.Client.Network.CurrentSim;
            if (sim != null && sim.ObjectsPrimitives.TryGetValue(sittingOn, out var prim))
            {
                _targetBox.Text = prim.ID.ToString();
                _targetNameBox.Text = prim.Properties?.Name ?? "(unnamed)";
            }
            else
            {
                ctx.LogToChat("[AutoSit] Couldn't resolve the seat object yet — try again in a moment.");
            }
        };

        var targetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        targetRow.Children.Add(_targetBox);
        targetRow.Children.Add(useSeatButton);

        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            Margin = new Avalonia.Thickness(8),
        };
        root.Children.Add(_enabledBox);
        root.Children.Add(new TextBlock { Text = "Target object:" });
        root.Children.Add(targetRow);
        root.Children.Add(new TextBlock { Text = "Target name:" });
        root.Children.Add(_targetNameBox);
        root.Children.Add(new TextBlock
        {
            Text = "Sit on the object you want first, then click \"Use current seat\" to capture it — " +
                   "or type its UUID directly if you already know it.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 11,
        });

        Content = root;
    }

    public bool Enabled => _enabledBox.IsChecked == true;
    public string TargetText => _targetBox.Text ?? string.Empty;
    public string TargetName => _targetNameBox.Text ?? string.Empty;
}
