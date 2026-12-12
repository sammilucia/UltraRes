using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UltraRes.Controls;

public partial class ChipTextBox : UserControl
{
    public static readonly DependencyProperty SuggestionsProperty =
        DependencyProperty.Register(nameof(Suggestions), typeof(IEnumerable<string>),
            typeof(ChipTextBox), new PropertyMetadata(null));

    public IEnumerable<string>? Suggestions
    {
        get => (IEnumerable<string>?)GetValue(SuggestionsProperty);
        set => SetValue(SuggestionsProperty, value);
    }

    private readonly ObservableCollection<string> _chips = new();

    /// <summary>
    /// Fired when a chip is added, with the chip text. Used by the parent
    /// to remove the same value from sibling ChipTextBoxes in the same group.
    /// </summary>
    public event Action<string>? ChipAdded;

    public ChipTextBox()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets the current chips as a comma-separated string.
    /// </summary>
    public string Text
    {
        get => string.Join(",", _chips);
        set
        {
            _chips.Clear();
            ClearChipElements();
            if (string.IsNullOrWhiteSpace(value)) return;
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrEmpty(part))
                    AddChip(part, raiseEvent: false);
            }
        }
    }

    /// <summary>
    /// Removes a chip by its text value (called externally for dedup across rows).
    /// </summary>
    public void RemoveChipByText(string text)
    {
        var match = _chips.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (match == null) return;
        _chips.Remove(match);
        var chipEl = ChipPanel.Children.OfType<Border>()
            .FirstOrDefault(b => b.Tag is string s && s.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (chipEl != null)
            ChipPanel.Children.Remove(chipEl);
    }

    private void AddChip(string text, bool raiseEvent = true)
    {
        text = text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        // Avoid duplicates
        if (_chips.Contains(text, StringComparer.OrdinalIgnoreCase)) return;

        _chips.Add(text);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = (Brush)FindResource("AccentFillColorDefaultBrush"),
            Padding = new Thickness(8, 2, 4, 2),
            Margin = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = text,
        };

        var sp = new StackPanel { Orientation = Orientation.Horizontal };

        sp.Children.Add(new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("TextOnAccentFillColorPrimaryBrush"),
            FontSize = 12,
        });

        var removeBtn = new Button
        {
            Content = "×",
            FontSize = 10,
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(4, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("TextOnAccentFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Tag = chip,
        };
        removeBtn.Click += RemoveChip_Click;
        sp.Children.Add(removeBtn);

        chip.Child = sp;

        // Insert before the InputBox (which is always last in ChipPanel)
        int idx = ChipPanel.Children.IndexOf(InputBox);
        ChipPanel.Children.Insert(idx, chip);

        if (raiseEvent)
            ChipAdded?.Invoke(text);
    }

    private void RemoveChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Border chip && chip.Tag is string text)
        {
            _chips.Remove(text);
            ChipPanel.Children.Remove(chip);
        }
    }

    private void ClearChipElements()
    {
        var toRemove = ChipPanel.Children.OfType<Border>().ToList();
        foreach (var b in toRemove)
            ChipPanel.Children.Remove(b);
    }

    private void CommitInput()
    {
        var text = InputBox.Text.TrimEnd(',', ' ', '\t');
        if (!string.IsNullOrEmpty(text))
        {
            AddChip(text);
            InputBox.Text = "";
        }
        SuggestPopup.IsOpen = false;
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Tab)
        {
            // If suggestion list is open and has selection, use that
            if (SuggestPopup.IsOpen && SuggestList.SelectedItem is string selected)
            {
                InputBox.Text = "";
                AddChip(selected);
                SuggestPopup.IsOpen = false;
                e.Handled = true;
                InputBox.Focus();
                return;
            }
            CommitInput();
            e.Handled = true;
            InputBox.Focus();
        }
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Back && string.IsNullOrEmpty(InputBox.Text) && _chips.Count > 0)
        {
            // Remove last chip
            var last = _chips[^1];
            _chips.RemoveAt(_chips.Count - 1);
            var lastChip = ChipPanel.Children.OfType<Border>()
                .LastOrDefault(b => b.Tag is string s && s == last);
            if (lastChip != null)
                ChipPanel.Children.Remove(lastChip);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && SuggestPopup.IsOpen && SuggestList.Items.Count > 0)
        {
            SuggestList.SelectedIndex = 0;
            SuggestList.Focus();
            e.Handled = true;
        }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = InputBox.Text;

        // Check if user typed a comma
        if (text.Contains(','))
        {
            var parts = text.Split(',');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                var part = parts[i].Trim();
                if (!string.IsNullOrEmpty(part))
                    AddChip(part);
            }
            InputBox.Text = parts[^1];
            InputBox.CaretIndex = InputBox.Text.Length;
            return;
        }

        UpdateSuggestions(text);
    }

    private void InputBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // Don't commit if focus moved to the suggestion list
        if (SuggestList.IsKeyboardFocusWithin) return;
        CommitInput();
    }

    private void Border_MouseDown(object sender, MouseButtonEventArgs e)
    {
        InputBox.Focus();
    }

    // ── Autocomplete ──

    private void UpdateSuggestions(string filter)
    {
        if (string.IsNullOrEmpty(filter) || Suggestions == null)
        {
            SuggestPopup.IsOpen = false;
            return;
        }

        var matches = Suggestions
            .Where(s => s.StartsWith(filter, StringComparison.OrdinalIgnoreCase)
                        && !_chips.Contains(s, StringComparer.OrdinalIgnoreCase))
            .Take(10)
            .ToList();

        // Always include special keywords if they match the filter
        string[] specialKeywords = ["default", "plugged-in", "battery"];
        foreach (var keyword in specialKeywords)
        {
            if (keyword.StartsWith(filter, StringComparison.OrdinalIgnoreCase)
                && !_chips.Contains(keyword, StringComparer.OrdinalIgnoreCase)
                && !matches.Contains(keyword, StringComparer.OrdinalIgnoreCase))
            {
                matches.Insert(0, keyword);
            }
        }

        if (matches.Count == 0)
        {
            SuggestPopup.IsOpen = false;
            return;
        }

        SuggestList.ItemsSource = matches;
        SuggestPopup.IsOpen = true;
    }

    private void SuggestList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        AcceptSuggestion();
    }

    private void SuggestList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Single-click to accept a suggestion (the item is selected on MouseDown)
        if (SuggestList.SelectedItem is string)
        {
            // Use Dispatcher to let the selection settle before accepting
            Dispatcher.InvokeAsync(AcceptSuggestion, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void SuggestList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Tab)
        {
            AcceptSuggestion();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SuggestPopup.IsOpen = false;
            InputBox.Focus();
            e.Handled = true;
        }
    }

    private void SuggestList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // No-op, just allow selection highlighting
    }

    private void AcceptSuggestion()
    {
        if (SuggestList.SelectedItem is string selected)
        {
            AddChip(selected);
            InputBox.Text = "";
            SuggestPopup.IsOpen = false;
            InputBox.Focus();
        }
    }
}
