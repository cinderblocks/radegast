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
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Reactive;
using Avalonia.VisualTree;

namespace Radegast.Veles.Core;

/// <summary>
/// Speaks what the caret lands on as it's moved through a text box: the character, the word or
/// the line, and what Backspace removed. A screen reader would do this itself if Avalonia's
/// TextBox gave it a text pattern, which it doesn't yet (AvaloniaUI/Avalonia#22168), so this
/// stands in until it does (#227), going by what NVDA says in other edit fields.
/// </summary>
/// <remarks>
/// Each session makes one, but key events are watched once for the whole app, and what there is
/// to say goes to the first session that has this turned on. UI thread only.
/// </remarks>
internal sealed class TextBoxEcho : IDisposable
{
    /// <summary>What a text box held when a key reached it, or after the key was dealt with.</summary>
    internal readonly record struct Snapshot(string Text, int Caret, bool HasSelection, bool IsMasked);

    private static readonly List<TextBoxEcho> s_echoes = new();
    private static readonly List<IDisposable> s_subscriptions = new();

    private static KeyEventArgs? s_key;
    private static TextBox? s_textBox;
    private static Snapshot s_before;

    private readonly Func<bool> _isOn;
    private readonly Action<string> _speak;

    public TextBoxEcho(Func<bool> isOn, Action<string> speak)
    {
        _isOn = isOn;
        _speak = speak;
        s_echoes.Add(this);
        if (s_subscriptions.Count > 0) return;

        // The text box is read as the key arrives, and again once every handler on the route has
        // had it: the box itself, but also e.g. the chat input's own Ctrl+Up for chat history.
        s_subscriptions.Add(InputElement.KeyDownEvent.AddClassHandler<TextBox>(OnKeyArriving, RoutingStrategies.Tunnel));
        s_subscriptions.Add(InputElement.KeyDownEvent.RouteFinished.Subscribe(
            new AnonymousObserver<RoutedEventArgs>(OnRouteFinished)));
    }

    public void Dispose()
    {
        if (!s_echoes.Remove(this) || s_echoes.Count > 0) return;

        foreach (var subscription in s_subscriptions) subscription.Dispose();
        s_subscriptions.Clear();
        s_key = null;
        s_textBox = null;
    }

    private static void OnKeyArriving(TextBox textBox, KeyEventArgs e)
    {
        s_key = null;
        s_textBox = null;
        if (!IsEchoed(e.Key) || !s_echoes.Any(echo => echo._isOn())) return;

        s_key = e;
        s_textBox = textBox;
        s_before = Take(textBox);
    }

    private static void OnRouteFinished(RoutedEventArgs e)
    {
        // The route finishes twice, for its tunnel half and then for its bubble half.
        if (e.Route != RoutingStrategies.Bubble || s_textBox is not { } textBox || !ReferenceEquals(e, s_key)) return;
        var key = s_key!;
        s_key = null;
        s_textBox = null;

        bool byWord = key.KeyModifiers.HasFlag(
            Application.Current?.PlatformSettings?.HotkeyConfiguration.WholeWordTextActionModifiers ?? KeyModifiers.Control);
        string? text = Describe(key.Key, key.KeyModifiers, byWord, s_before, Take(textBox), () => LineAtCaret(textBox));
        if (text == null) return;

        s_echoes.FirstOrDefault(echo => echo._isOn())?._speak(text);
    }

    private static Snapshot Take(TextBox textBox)
    {
        string text = textBox.Text ?? string.Empty;
        return new Snapshot(text, Math.Clamp(textBox.CaretIndex, 0, text.Length),
            textBox.SelectionStart != textBox.SelectionEnd,
            textBox.PasswordChar != default && !textBox.RevealPassword);
    }

    private static bool IsEchoed(Key key) => key is Key.Left or Key.Right or Key.Home or Key.End
        or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Back or Key.Delete;

    /// <summary>What to say for a key, or null for nothing.</summary>
    internal static string? Describe(Key key, KeyModifiers modifiers, bool byWord, Snapshot before, Snapshot after,
        Func<string> lineAtCaret)
    {
        if (key is Key.Back or Key.Delete)
        {
            bool removedAny = after.Text.Length < before.Text.Length;
            if (removedAny && before.HasSelection) return "selection removed";
            if (key == Key.Back && !removedAny) return null;
            return key == Key.Back ? Removed(before, after) : CharacterAt(after);
        }

        // Selecting isn't covered: only naming the character passed over would be misleading.
        if (modifiers.HasFlag(KeyModifiers.Shift)) return null;

        switch (key)
        {
            case Key.Left or Key.Right when byWord && !after.IsMasked:
                return WordPassed(before, after);
            case Key.Home or Key.End when modifiers.HasFlag(KeyModifiers.Control):
            case Key.Up or Key.Down or Key.PageUp or Key.PageDown:
                // Alt+Down and the like open drop-downs
                if (after.IsMasked || modifiers.HasFlag(KeyModifiers.Alt)) return null;
                return lineAtCaret() is { } line && !string.IsNullOrWhiteSpace(line) ? line.TrimEnd() : "blank";
            default:
                return CharacterAt(after);
        }
    }

    private static string Removed(Snapshot before, Snapshot after)
    {
        if (after.IsMasked) return "star";
        int length = before.Text.Length - after.Text.Length;
        return Name(before.Text.Substring(after.Caret, length));
    }

    private static string CharacterAt(Snapshot state)
    {
        if (state.Caret >= state.Text.Length) return "blank";
        if (state.IsMasked) return "star";
        return Name(state.Text.Substring(state.Caret, StringInfo.GetNextTextElementLength(state.Text, state.Caret)));
    }

    /// <summary>
    /// The word moved over. Avalonia's Ctrl+Right stops at the end of a word and its Ctrl+Left at
    /// the start of one, so this is always the word the caret is touching. Moving from inside a
    /// word gives the whole of it.
    /// </summary>
    private static string WordPassed(Snapshot before, Snapshot after)
    {
        string text = after.Text;
        int start = Math.Min(before.Caret, after.Caret), end = Math.Max(before.Caret, after.Caret);
        if (start == end || text != before.Text) return CharacterAt(after);

        while (start > 0 && char.IsLetterOrDigit(text[start - 1]) && char.IsLetterOrDigit(text[start])) start--;
        while (end < text.Length && char.IsLetterOrDigit(text[end - 1]) && char.IsLetterOrDigit(text[end])) end++;
        return Name(text[start..end]);
    }

    /// <summary>The line the caret is on, as the text box wraps it.</summary>
    private static string LineAtCaret(TextBox textBox)
    {
        string text = textBox.Text ?? string.Empty;
        if (textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter) return text;

        var layout = presenter.TextLayout;
        var line = layout.TextLines[layout.GetLineIndexFromCharacterIndex(textBox.CaretIndex, trailingEdge: false)];
        int start = Math.Min(line.FirstTextSourceIndex, text.Length);
        return text.Substring(start, Math.Min(line.Length, text.Length - start));
    }

    /// <summary>
    /// Text as it's to be spoken: a lone character by name, since a screen reader handed one as a
    /// message reads it as text. Most punctuation is then left out, and a capital isn't told apart.
    /// </summary>
    private static string Name(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length > 0) text = trimmed;
        else if (text.Contains('\n') || text.Contains('\r')) return "blank";
        if (text.Length > 1) return trimmed.Length > 0 ? text : "space";

        char c = text[0];
        if (char.IsUpper(c)) return $"cap {c}";
        return c switch
        {
            ' ' or '\u00A0' => "space",
            '\t' => "tab",
            '.' => "period",
            ',' => "comma",
            ';' => "semicolon",
            ':' => "colon",
            '!' => "exclamation mark",
            '?' => "question mark",
            '\'' or '\u2019' => "apostrophe",
            '\u2018' => "left single quote",
            '"' => "quote",
            '\u201C' => "left quote",
            '\u201D' => "right quote",
            '`' => "backquote",
            '-' => "dash",
            '\u2013' => "en dash",
            '\u2014' => "em dash",
            '_' => "underscore",
            '\u2026' => "ellipsis",
            '(' => "left paren",
            ')' => "right paren",
            '[' => "left bracket",
            ']' => "right bracket",
            '{' => "left brace",
            '}' => "right brace",
            '<' => "less than",
            '>' => "greater than",
            '/' => "slash",
            '\\' => "backslash",
            '|' => "vertical bar",
            '@' => "at",
            '#' => "number sign",
            '$' => "dollar",
            '%' => "percent",
            '^' => "caret",
            '&' => "ampersand",
            '*' => "asterisk",
            '+' => "plus",
            '=' => "equals",
            '~' => "tilde",
            _ => text,
        };
    }
}
