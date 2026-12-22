using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Everywhere.Interop;
using Everywhere.Views;
using ShadUI;
using Tabler.Avalonia;

namespace SlashContext;

internal sealed record ContextEntry(string Id, string Name, string Description, bool IsMcp);

internal sealed class PickerPanel : SmoothBorder, IDisposable
{
    private const double RowHeight = 32;
    private const double RowSpacing = 3;
    private const int MaximumVisibleRows = 5;

    // Theme resource keys. Swapping these retints the picker without touching layout code.
    private const string AccentColorKey = "PrimaryColor";
    private const string AccentSurfaceColorKey = "PrimaryColor10";
    private const string BorderColorKey = "BorderColor";
    private const string MutedColorKey = "MutedColor";
    private const string ForegroundColorKey = "ForegroundColor";
    private const string HintBackgroundColorKey = "SecondaryCardBackgroundColor";

    private enum Category
    {
        Recent,
        Skills,
        Mcp
    }

    private sealed record TabItem(string Label, TablerIconKind Icon);

    private sealed class RowItem
    {
        public RowItem(Border border, TablerIcon? icon, TextBlock name)
        {
            Border = border;
            Icon = icon;
            Name = name;
        }

        public Border Border { get; }
        public TablerIcon? Icon { get; }
        public TextBlock Name { get; }
        public List<IDisposable> SelectionBindings { get; } = new();
        public bool? IsSelected { get; set; }
    }

    private Func<IReadOnlyList<ContextEntry>>? _getEntries;
    private Func<IReadOnlyList<string>>? _getRecentIds;
    private Action<ContextEntry>? _onChoose;
    private readonly ListBox _tabs;
    private readonly StackPanel _rows = new() { Spacing = RowSpacing, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ScrollViewer _scroll;
    private readonly List<RowItem> _rowItems = new();
    private readonly List<IDisposable> _bindings = new();
    private readonly List<IDisposable> _hintBindings = new();
    private readonly List<IDisposable> _rowBindings = new();
    private IReadOnlyList<ContextEntry> _visibleEntries = Array.Empty<ContextEntry>();
    private Category _category;
    private string _query = string.Empty;
    private int _selectedIndex = -1;
    private bool _isSyncingTabs;
    private bool _disposed;

    public PickerPanel(
        Func<IReadOnlyList<ContextEntry>> getEntries,
        Func<IReadOnlyList<string>> getRecentIds,
        Action<ContextEntry> onChoose)
    {
        ArgumentNullException.ThrowIfNull(getEntries);
        ArgumentNullException.ThrowIfNull(getRecentIds);
        ArgumentNullException.ThrowIfNull(onChoose);
        _getEntries = getEntries;
        _getRecentIds = getRecentIds;
        _onChoose = onChoose;

        BorderThickness = new Thickness(1);
        Padding = new Thickness(8);
        BindResource(this, CornerRadiusProperty, "2XlCornerRadius", _bindings);
        // A floating panel needs an opaque background; CardBackgroundColor is translucent in some themes.
        BindResource(this, BackgroundProperty, "PopupBackgroundColor", _bindings);
        BindResource(this, BorderBrushProperty, BorderColorKey, _bindings);

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto")
        };
        TabItem[] tabs =
        [
            new("最近使用", TablerIconKind.Clock),
            new("技能", TablerIconKind.Bulb),
            new("MCP", TablerIconKind.Plug)
        ];
        _category = getRecentIds().Count > 0 ? Category.Recent : Category.Skills;
        _tabs = new ListBox
        {
            ItemsSource = tabs,
            SelectedIndex = (int)_category,
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 4),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent
        };
        _tabs.ItemTemplate = new FuncDataTemplate<TabItem>((item, _) =>
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(new TablerIcon
            {
                Kind = item.Icon,
                Size = 14,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = item.Label,
                VerticalAlignment = VerticalAlignment.Center
            });
            return content;
        });
        _tabs.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(_tabs, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_tabs, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        BindResource(_tabs, ItemsControl.ItemContainerThemeProperty, "TabListBoxItemTheme", _bindings);
        var tabItemStyle = new Style(x => x.OfType<ListBoxItem>());
        tabItemStyle.Setters.Add(new Setter(FocusableProperty, false));
        _tabs.Styles.Add(tabItemStyle);
        _tabs.SelectionChanged += OnTabSelectionChanged;
        layout.Children.Add(_tabs);

        _scroll = new ScrollViewer
        {
            Content = _rows,
            Margin = new Thickness(0, 0, -12, 0),
            MaxHeight = ListHeight(MaximumVisibleRows),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(_scroll, 1);
        layout.Children.Add(_scroll);

        var footer = new WrapPanel
        {
            Margin = new Thickness(6, 8, 6, 0),
            ItemSpacing = 12,
            LineSpacing = 4
        };
        footer.Children.Add(CreateHint("选择", Key.Up, Key.Down));
        footer.Children.Add(CreateHint("切换分类", Key.Left, Key.Right));
        footer.Children.Add(CreateHint("添加", Key.Enter, "/", Key.Tab));
        footer.Children.Add(CreateHint("关闭", Key.Escape));
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        Child = layout;

        PointerPressed += OnPointerPressed;
        _scroll.ScrollChanged += OnScrollChanged;
        Refresh(string.Empty);
    }

    public void Refresh(string query)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _query = query ?? string.Empty;
        var selectedId = _selectedIndex >= 0 ? _visibleEntries[_selectedIndex].Id : null;
        var entries = _getEntries!();
        IEnumerable<ContextEntry> filtered;
        if (_category == Category.Recent)
        {
            // Follow the caller's recency order and ignore stale or repeated IDs.
            var byId = entries.GroupBy(entry => entry.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            filtered = _getRecentIds!().Distinct(StringComparer.Ordinal)
                .Where(byId.ContainsKey)
                .Select(id => byId[id]);
        }
        else
        {
            filtered = entries.Where(entry => entry.IsMcp == (_category == Category.Mcp));
        }

        _visibleEntries = filtered.Where(entry =>
                entry.Name.Contains(_query, StringComparison.OrdinalIgnoreCase) ||
                entry.Description.Contains(_query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _selectedIndex = -1;
        for (var index = 0; index < _visibleEntries.Count; index++)
        {
            if (_visibleEntries[index].Id == selectedId)
            {
                _selectedIndex = index;
                break;
            }
        }
        if (_selectedIndex < 0 && _visibleEntries.Count > 0)
            _selectedIndex = 0;

        DisposeBindings(_rowBindings);
        foreach (var item in _rowItems)
            DisposeBindings(item.SelectionBindings);
        _rows.Children.Clear();
        _rowItems.Clear();
        foreach (var entry in _visibleEntries)
        {
            var row = CreateRow(entry);
            _rowItems.Add(row);
            _rows.Children.Add(row.Border);
        }
        _scroll.Height = ListHeight(Math.Min(_visibleEntries.Count, MaximumVisibleRows));
        _scroll.Offset = default;
        UpdateCategories();
        UpdateSelection();
    }

    public void MoveSelection(int delta)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_visibleEntries.Count == 0)
            return;

        _selectedIndex = Wrap((long)_selectedIndex + delta, _visibleEntries.Count);
        UpdateSelection();
    }

    public void SwitchCategory(int delta)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _category = (Category)Wrap((long)_category + delta, 3);
        Refresh(_query);
    }

    public bool ChooseSelection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_selectedIndex < 0)
            return false;

        _onChoose!(_visibleEntries[_selectedIndex]);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        PointerPressed -= OnPointerPressed;
        _scroll.ScrollChanged -= OnScrollChanged;
        _tabs.SelectionChanged -= OnTabSelectionChanged;
        foreach (var item in _rowItems)
            DisposeBindings(item.SelectionBindings);
        DisposeBindings(_rowBindings);
        DisposeBindings(_hintBindings);
        DisposeBindings(_bindings);
        _rows.Children.Clear();
        _rowItems.Clear();
        _tabs.ItemsSource = null;
        _scroll.Content = null;
        Child = null;
        _visibleEntries = Array.Empty<ContextEntry>();
        _selectedIndex = -1;
        _getEntries = null;
        _getRecentIds = null;
        _onChoose = null;
    }

    private RowItem CreateRow(ContextEntry entry)
    {
        // Category tabs already identify skills and MCPs, so only the mixed recent list
        // needs a per-row icon to tell the two kinds apart.
        var showIcon = _category == Category.Recent;
        var content = new Grid
        {
            ColumnDefinitions = showIcon ? new ColumnDefinitions("24,Auto,*") : new ColumnDefinitions("Auto,*"),
            VerticalAlignment = VerticalAlignment.Center
        };
        TablerIcon? icon = null;
        var nameColumn = 0;
        if (showIcon)
        {
            icon = new TablerIcon
            {
                Kind = entry.IsMcp ? TablerIconKind.Plug : TablerIconKind.Bulb,
                Size = 16,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            content.Children.Add(icon);
            nameColumn = 1;
        }

        var name = new TextBlock
        {
            Text = entry.Name.ReplaceLineEndings(" "),
            FontSize = 14,
            MaxWidth = 240,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var description = new TextBlock
        {
            Text = entry.Description.ReplaceLineEndings(" "),
            FontSize = 12,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        BindResource(description, TextBlock.ForegroundProperty, MutedColorKey, _rowBindings);
        Grid.SetColumn(name, nameColumn);
        Grid.SetColumn(description, nameColumn + 1);
        content.Children.Add(name);
        content.Children.Add(description);

        var row = new Border
        {
            Tag = entry,
            Height = RowHeight,
            CornerRadius = new CornerRadius(6),
            // Selection is shown with a colour wash only, so rows carry no outline.
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 0),
            Background = Brushes.Transparent,
            Child = content
        };
        return new RowItem(row, icon, name);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        for (var visual = e.Source as Visual; visual != null && visual != this;
             visual = visual.GetVisualParent())
        {
            if (visual is not Border border)
                continue;

            if (border.Tag is ContextEntry)
            {
                _selectedIndex = _rowItems.FindIndex(item => ReferenceEquals(item.Border, border));
                UpdateSelection();
                e.Handled = true;
                ChooseSelection();
                return;
            }
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!_disposed && (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0))
            UpdateSelection();
    }

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_disposed || _isSyncingTabs)
            return;
        var index = _tabs.SelectedIndex;
        if (index < 0 || index == (int)_category)
            return;
        _category = (Category)index;
        Refresh(_query);
    }

    private void UpdateCategories()
    {
        _isSyncingTabs = true;
        try
        {
            if (_tabs.SelectedIndex != (int)_category)
                _tabs.SelectedIndex = (int)_category;
        }
        finally
        {
            _isSyncingTabs = false;
        }
    }

    private Control CreateHint(string label, params object[] keys)
    {
        var hint = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        foreach (var key in keys)
        {
            if (key is Key shortcut)
            {
                hint.Children.Add(CreateShortcutHint(shortcut));
            }
            else if (key is string text)
            {
                var separator = new TextBlock
                {
                    Text = text,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                BindResource(separator, TextBlock.ForegroundProperty, MutedColorKey, _hintBindings);
                hint.Children.Add(separator);
            }
        }
        var caption = new TextBlock
        {
            Text = label,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        BindResource(caption, TextBlock.ForegroundProperty, MutedColorKey, _hintBindings);
        hint.Children.Add(caption);
        return hint;
    }

    /// <summary>
    /// Compact keycap for the footer hints: the Compact style shrinks the font and line height,
    /// while LgCornerRadius, the 2,0 padding and the theme-driven background keep it legible.
    /// </summary>
    private KeyboardShortcutPresenter CreateShortcutHint(Key shortcut)
    {
        // Arrow key glyphs come from the host key-name mapping, so no local override here.
        var presenter = new KeyboardShortcutPresenter
        {
            Shortcut = new KeyboardShortcut(shortcut, KeyModifiers.None),
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(2, 0)
        };
        presenter.Classes.Add("Compact");
        BindResource(presenter, TemplatedControl.CornerRadiusProperty, "LgCornerRadius", _hintBindings);
        BindResource(presenter, TemplatedControl.BackgroundProperty, HintBackgroundColorKey, _hintBindings);
        return presenter;
    }

    private void UpdateSelection()
    {
        // No outlines: the selected row is filled with the accent surface and its icon and
        // label switch to the accent colour, so arrow-key moves stay visible.
        for (var index = 0; index < _rowItems.Count; index++)
        {
            var item = _rowItems[index];
            var isSelected = index == _selectedIndex;
            if (item.IsSelected == isSelected)
                continue;
            item.IsSelected = isSelected;
            DisposeBindings(item.SelectionBindings);
            if (isSelected)
            {
                // Border registers its own Background, distinct from SmoothBorder.Background.
                BindResource(item.Border, Border.BackgroundProperty, AccentSurfaceColorKey, item.SelectionBindings);
                if (item.Icon != null)
                    BindResource(item.Icon, TablerIconBase.ForegroundProperty, AccentColorKey, item.SelectionBindings);
                BindResource(item.Name, TextBlock.ForegroundProperty, AccentColorKey, item.SelectionBindings);
            }
            else
            {
                item.Border.Background = Brushes.Transparent;
                if (item.Icon != null)
                    BindResource(item.Icon, TablerIconBase.ForegroundProperty, MutedColorKey, item.SelectionBindings);
                BindResource(item.Name, TextBlock.ForegroundProperty, ForegroundColorKey, item.SelectionBindings);
            }
        }

        if (_selectedIndex < 0)
            return;

        // ScrollChanged reapplies the offset when a refreshed list finishes layout.
        var viewportHeight = ListHeight(Math.Min(_visibleEntries.Count, MaximumVisibleRows));
        var stride = RowHeight + RowSpacing;
        var top = _selectedIndex * stride;
        var bottom = top + RowHeight;
        var offset = _scroll.Offset.Y;
        if (top < offset)
            offset = top;
        else if (bottom > offset + viewportHeight)
            offset = bottom - viewportHeight;
        _scroll.Offset = new Vector(0, offset);
    }

    private static double ListHeight(int rows) =>
        rows <= 0 ? 0 : rows * RowHeight + (rows - 1) * RowSpacing;

    private static int Wrap(long value, int count) => (int)((value % count + count) % count);

    private static void BindResource(
        AvaloniaObject target, AvaloniaProperty property, string key, List<IDisposable> bindings)
    {
        bindings.Add(target.Bind(property, new DynamicResourceExtension(key)));
    }

    private static void DisposeBindings(List<IDisposable> bindings)
    {
        foreach (var binding in bindings)
            binding.Dispose();
        bindings.Clear();
    }
}