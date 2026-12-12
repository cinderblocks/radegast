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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using Radegast.Veles.Controls;

namespace Radegast.Veles.Tests;

/// <summary>
/// RichChatText used to render each message as a WrapPanel of independent TextBlocks/Buttons,
/// which made click-drag text selection impossible (#239: "ability to select/copy part of a
/// line would be helpful"). It's now backed by a single SelectableTextBlock with Inlines -
/// these confirm a drag actually produces a real, partial selection.
/// </summary>
public class RichChatTextTests
{
    [AvaloniaTest]
    public void DragSelect_SelectsPartialText()
    {
        var control = new RichChatText { Text = "hello world, this is a chat message" };
        var window = new Window { Width = 400, Height = 100, Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var textBlock = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        // (2, 8) / (40, 8): near the top of the single rendered text line - the control
        // stretches to fill the window, so the vertical center would land below the glyphs.
        var start = textBlock.TranslatePoint(new Avalonia.Point(2, 8), window)!.Value;
        var end = textBlock.TranslatePoint(new Avalonia.Point(40, 8), window)!.Value;

        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.That(textBlock.SelectedText, Is.Not.Empty);
        Assert.That(textBlock.SelectedText.Length, Is.LessThan(control.Text!.Length),
            "Selection should be partial, not the whole line.");
        Assert.That(control.Text, Does.Contain(textBlock.SelectedText));

        window.Close();
    }

    [AvaloniaTest]
    public void LinkSegment_StaysClickable_AlongsidePlainText()
    {
        // A link embedded via InlineUIContainer should still render as a real, clickable Button -
        // confirms the Inlines rewrite didn't regress the existing link-click behaviour.
        var control = new RichChatText { Text = "check out http://example.com/ for more" };
        var window = new Window { Width = 400, Height = 100, Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var button = window.GetVisualDescendants().OfType<Button>().FirstOrDefault();
        Assert.That(button, Is.Not.Null, "Link segment should render as a Button inside the text flow.");

        window.Close();
    }
}
