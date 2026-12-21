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

using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using NUnit.Framework;
using Radegast.Veles.Core;

namespace Radegast.Veles.Tests;

/// <summary>
/// What's spoken as the caret is moved through a text box, with real key presses on a real
/// Avalonia TextBox in a headless window, so that it follows wherever the box puts the caret.
/// </summary>
[TestFixture]
public class TextBoxEchoTests
{
    private readonly List<string> _spoken = new();
    private bool _isOn = true;
    private TextBoxEcho _echo = null!;
    private Window _window = null!;

    [TearDown]
    public void TearDown()
    {
        _echo?.Dispose();
        _window?.Close();
    }

    private TextBox Show(string text, int caret = 0, bool multiLine = false, double width = 400)
    {
        _spoken.Clear();
        _isOn = true;
        _echo = new TextBoxEcho(() => _isOn, _spoken.Add);
        var textBox = new TextBox { Text = text, AcceptsReturn = multiLine, Width = width };
        if (multiLine) textBox.TextWrapping = TextWrapping.Wrap;
        _window = new Window { Content = textBox, Width = 500, Height = 300 };
        _window.Show();
        textBox.Focus();
        textBox.CaretIndex = caret;
        Dispatcher.UIThread.RunJobs();
        return textBox;
    }

    private string[] Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None, int times = 1)
    {
        _spoken.Clear();
        for (int i = 0; i < times; i++) _window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
        return _spoken.ToArray();
    }

    [AvaloniaTest]
    public void LeftAndRight_SpeakTheCharacterLandedOn()
    {
        Show("a Bc");
        Assert.That(Press(Key.Right, times: 4), Is.EqualTo(new[] { "space", "cap B", "c", "blank" }));
        Assert.That(Press(Key.Left, times: 5), Is.EqualTo(new[] { "c", "cap B", "space", "a", "a" }));
    }

    [AvaloniaTest]
    public void HomeAndEnd_SpeakTheCharacterLandedOn()
    {
        Show("(hello)", caret: 3);
        Assert.That(Press(Key.Home), Is.EqualTo(new[] { "left paren" }));
        Assert.That(Press(Key.End), Is.EqualTo(new[] { "blank" }));
    }

    [AvaloniaTest]
    public void CharactersOfMoreThanOneUnit_AreSpokenWhole()
    {
        Show("a\U0001F600b");
        Assert.That(Press(Key.Right, times: 2), Is.EqualTo(new[] { "\U0001F600", "b" }));
    }

    [AvaloniaTest]
    public void ByWord_SpeaksTheWordPassed()
    {
        Show("the quick fox");
        Assert.That(Press(Key.Right, RawInputModifiers.Control, 4), Is.EqualTo(new[] { "the", "quick", "fox", "blank" }));
        Assert.That(Press(Key.Left, RawInputModifiers.Control, 3), Is.EqualTo(new[] { "fox", "quick", "the" }));
    }

    [AvaloniaTest]
    public void ByWordFromInsideAWord_SpeaksTheWholeOfIt()
    {
        var textBox = Show("the quick fox", caret: 6);
        Assert.That(Press(Key.Right, RawInputModifiers.Control), Is.EqualTo(new[] { "quick" }));
        textBox.CaretIndex = 6;
        Assert.That(Press(Key.Left, RawInputModifiers.Control), Is.EqualTo(new[] { "quick" }));
    }

    [AvaloniaTest]
    public void AtTheEndOfALine_ArrowsSpeakBlank()
    {
        Show("a\nb", multiLine: true);
        Assert.That(Press(Key.Right, times: 3), Is.EqualTo(new[] { "blank", "b", "blank" }));
    }

    [AvaloniaTest]
    public void UpAndDown_SpeakTheLine()
    {
        Show("first line\n\nthird line", multiLine: true);
        Assert.That(Press(Key.Down, times: 2), Is.EqualTo(new[] { "blank", "third line" }));
        Assert.That(Press(Key.Home, RawInputModifiers.Control), Is.EqualTo(new[] { "first line" }));
    }

    [AvaloniaTest]
    public void UpAndDown_FollowTheLinesAsWrapped()
    {
        const string text = "one two three four five six seven eight nine ten";
        Show(text, multiLine: true, width: 120);
        var lines = Press(Key.Down, times: 2);
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[0], Is.Not.EqualTo(lines[1]));
        Assert.That(text, Does.Contain(lines[0] + " " + lines[1]));
        Assert.That(text, Does.Not.StartWith(lines[0]));
    }

    [AvaloniaTest]
    public void UpInASingleLineBox_ReadsItAgain()
    {
        Show("hello there", caret: 5);
        Assert.That(Press(Key.Up), Is.EqualTo(new[] { "hello there" }));
    }

    [AvaloniaTest]
    public void Backspace_SpeaksWhatItRemoved()
    {
        Show("hi, You", caret: 7);
        Assert.That(Press(Key.Back, times: 3), Is.EqualTo(new[] { "u", "o", "cap Y" }));
        Assert.That(Press(Key.Back, times: 5), Is.EqualTo(new[] { "space", "comma", "i", "h" }), "nothing once it's empty");
    }

    [AvaloniaTest]
    public void BackspaceByWord_SpeaksTheWordItRemoved()
    {
        Show("hello there", caret: 11);
        Assert.That(Press(Key.Back, RawInputModifiers.Control), Is.EqualTo(new[] { "there" }));
    }

    [AvaloniaTest]
    public void Delete_SpeaksWhatIsUnderTheCaretAfterwards()
    {
        Show("abc");
        Assert.That(Press(Key.Delete, times: 3), Is.EqualTo(new[] { "b", "c", "blank" }));
    }

    [AvaloniaTest]
    public void RemovingASelection_SaysSo()
    {
        var textBox = Show("hello there");
        textBox.SelectionStart = 0;
        textBox.SelectionEnd = 5;
        Assert.That(Press(Key.Back), Is.EqualTo(new[] { "selection removed" }));
    }

    [AvaloniaTest]
    public void AMaskedBox_GivesNothingAway()
    {
        var textBox = Show("Secret");
        textBox.PasswordChar = '\u2022';
        Dispatcher.UIThread.RunJobs();
        var spoken = Press(Key.Right)
            .Concat(Press(Key.Right, RawInputModifiers.Control))
            .Concat(Press(Key.Left)).Concat(Press(Key.Back)).Concat(Press(Key.Delete))
            .Concat(Press(Key.Up)).Concat(Press(Key.Home, RawInputModifiers.Control)).ToArray();
        Assert.That(spoken, Is.Not.Empty);
        Assert.That(spoken, Is.All.EqualTo("star").Or.EqualTo("blank"));
    }

    [AvaloniaTest]
    public void AKeyAnotherHandlerUses_SpeaksTheLineItLeft()
    {
        // as the chat inputs do for chat history
        var textBox = Show("half a line");
        textBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Up || e.KeyModifiers != KeyModifiers.Control) return;
            textBox.Text = "what I said before";
            e.Handled = true;
        };
        Assert.That(Press(Key.Up, RawInputModifiers.Control), Is.EqualTo(new[] { "what I said before" }));
    }

    [AvaloniaTest]
    public void SelectingAndTyping_SayNothing()
    {
        Show("hello");
        Assert.That(Press(Key.Right, RawInputModifiers.Shift), Is.Empty);
        _window.KeyTextInput("x");
        Assert.That(_spoken, Is.Empty);
    }

    [AvaloniaTest]
    public void TurnedOff_SaysNothing()
    {
        Show("hello");
        _isOn = false;
        Assert.That(Press(Key.Right), Is.Empty);
    }

    [AvaloniaTest]
    public void WithTwoSessions_SpeaksOnce()
    {
        Show("hello");
        using var second = new TextBoxEcho(() => true, _spoken.Add);
        Assert.That(Press(Key.Right), Is.EqualTo(new[] { "e" }));
    }
}
