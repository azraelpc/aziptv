using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;

namespace AzIPTV;

public sealed class XtreamPlaylistDialog : Window
{
    private readonly TextBox _nameBox;
    private readonly TextBox _hostsBox;
    private readonly TextBox _usernameBox;
    private readonly TextBox _passwordBox;
    private readonly ComboBox _scopeBox;

    public XtreamPlaylistDialog(string title, XtreamPlaylistDraft initialDraft)
    {
        Title = title;
        Width = 620;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Padding = new Thickness(16, 14);
        this.Bind(BackgroundProperty, new DynamicResourceExtension("AppBarBg"));

        _nameBox = MakeTextBox(initialDraft.Name);
        _hostsBox = MakeTextBox(string.Join(Environment.NewLine, initialDraft.Hosts));
        _hostsBox.AcceptsReturn = true;
        _hostsBox.Height = 110;
        _hostsBox.TextWrapping = TextWrapping.Wrap;
        _hostsBox.KeyDown += OnHostsBoxKeyDown;
        _hostsBox.LostFocus += (_, _) => NormalizeHostsBoxText();
        _usernameBox = MakeTextBox(initialDraft.Username);
        _passwordBox = MakeTextBox(initialDraft.Password);

        _scopeBox = new ComboBox
        {
            ItemsSource = new[]
            {
                "Only live channels",
                "Live channels + video on demand",
            },
            SelectedIndex = initialDraft.IncludeVod ? 1 : 0,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _scopeBox.Bind(ComboBox.BackgroundProperty, new DynamicResourceExtension("AppInputBg"));
        _scopeBox.Bind(ComboBox.ForegroundProperty, new DynamicResourceExtension("AppButtonFg"));

        var helpText = new TextBlock
        {
            Text = "Enter 1 to 16 Xtream hosts. You can paste full URLs or a block of text and the dialog will extract host URLs automatically.",
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        };
        helpText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppLabelFg"));

        var saveBtn = PlaylistEntryDialogButton("Save");
        saveBtn.Click += (_, _) => Confirm(initialDraft.Id);

        var cancelBtn = PlaylistEntryDialogButton("Cancel");
        cancelBtn.Click += (_, _) => Close(null);

        Content = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                MakeLabel("Playlist Name"),
                _nameBox,
                MakeLabel("Xtream Hosts"),
                helpText,
                _hostsBox,
                MakeLabel("Username"),
                _usernameBox,
                MakeLabel("Password"),
                _passwordBox,
                MakeLabel("Content"),
                _scopeBox,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children = { saveBtn, cancelBtn }
                }
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !ReferenceEquals(e.Source, _hostsBox)) { Confirm(initialDraft.Id); e.Handled = true; }
            if (e.Key == Key.Escape) { Close(null); e.Handled = true; }
        };

        Opened += (_, _) =>
        {
            _nameBox.Focus();
            _nameBox.SelectAll();
        };
    }

    private void Confirm(string currentId)
    {
        NormalizeHostsBoxText();

        var name = _nameBox.Text?.Trim() ?? string.Empty;
        var username = _usernameBox.Text?.Trim() ?? string.Empty;
        var password = _passwordBox.Text ?? string.Empty;
        var hosts = ExtractHosts(_hostsBox.Text ?? string.Empty)
            .Take(XtreamPlaylistLimits.MaxHosts)
            .ToArray();

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) || hosts.Length == 0)
            return;

        Close(new XtreamPlaylistDraft(
            currentId,
            name,
            hosts,
            username,
            password,
            _scopeBox.SelectedIndex == 1));
    }

    private void OnHostsBoxKeyDown(object? sender, KeyEventArgs e)
    {
        var isPasteShortcut = (e.KeyModifiers & KeyModifiers.Control) != 0 && e.Key == Key.V
            || (e.KeyModifiers & KeyModifiers.Shift) != 0 && e.Key == Key.Insert;
        if (!isPasteShortcut)
            return;

        Dispatcher.UIThread.Post(NormalizeHostsBoxText, DispatcherPriority.Background);
    }

    private void NormalizeHostsBoxText()
    {
        var hosts = ExtractHosts(_hostsBox.Text ?? string.Empty)
            .Take(XtreamPlaylistLimits.MaxHosts)
            .ToArray();
        if (hosts.Length == 0)
            return;

        var normalizedText = string.Join(Environment.NewLine, hosts);
        if (!string.Equals(_hostsBox.Text, normalizedText, StringComparison.Ordinal))
            _hostsBox.Text = normalizedText;
    }

    private static IReadOnlyList<string> ExtractHosts(string rawText)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in Regex.Matches(rawText, @"https?://[^\s,;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            AddHost(match.Value);

        if (result.Count == 0)
        {
            foreach (Match match in Regex.Matches(rawText, @"(?<![\w/])(?:[a-z0-9-]+\.)+[a-z0-9-]+:\d{2,5}(?:/[^\s,;]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                AddHost(match.Value);
        }

        if (result.Count == 0)
        {
            foreach (var token in rawText.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                AddHost(token);
        }

        return result;

        void AddHost(string token)
        {
            var normalized = token.Trim().Trim('"', '\'', '(', ')', '[', ']', '{', '}', '<', '>');
            if (string.IsNullOrWhiteSpace(normalized))
                return;
            if (seen.Add(normalized))
                result.Add(normalized);
        }
    }

    private static TextBox MakeTextBox(string initialText)
    {
        var textBox = new TextBox
        {
            Text = initialText,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
        };
        textBox.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("AppInputBg"));
        textBox.Bind(TextBox.ForegroundProperty, new DynamicResourceExtension("AppButtonFg"));
        textBox.Bind(TextBox.CaretBrushProperty, new DynamicResourceExtension("AppCaretBg"));
        textBox.Bind(TextBox.BorderBrushProperty, new DynamicResourceExtension("AppButtonBorder"));
        return textBox;
    }

    private static TextBlock MakeLabel(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            Margin = new Thickness(0, 0, 0, 8),
        };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AppButtonFg"));
        return label;
    }

    private static Button PlaylistEntryDialogButton(string label)
    {
        var btn = new Button
        {
            Content = label,
            Width = 110,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5),
        };
        btn.Bind(Button.BackgroundProperty, new DynamicResourceExtension("AppButtonBg"));
        btn.Bind(Button.ForegroundProperty, new DynamicResourceExtension("AppButtonFg"));
        btn.Bind(Button.BorderBrushProperty, new DynamicResourceExtension("AppButtonBorder"));
        return btn;
    }
}