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

    private enum Category
    {
        Recent,
        Skills,
        Mcp
    }

    private Func<IReadOnlyList<ContextEntry>>? _getEntries;
    private Func<IReadOnlyList<string>>? _getRecentIds;
    private Action<ContextEntry>? _onChoose;
    private readonly ListBox _tabs;
    private readonly StackPanel _rows = new() { Spacing = RowSpacing, Margin = new Thickness(0, 0, 12, 0) };
    private readonly ScrollViewer _scroll;
    private readonly List<Border> _rowBorders = new();
    private readonly List<IDisposable> _bindings = new();
    private readonly List<IDisposable> _hintBindings = new();
    private readonly List<IDisposable> _rowBindings = new();
    private readonly List<IDisposable> _selectionBindings = new();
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
        BindResource(this, BorderBrushProperty, "BorderColor", _bindings);

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto")
        };
        string[] labels = ["最近使用", "技能", "MCP"];
        _category = getRecentIds().Count > 0 ? Category.Recent : Category.Skills;
        _tabs = new ListBox
        {
            ItemsSource = labels,
            SelectedIndex = (int)_category,
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 4),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent
        };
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
        _rows.Children.Clear();
        _rowBorders.Clear();
        foreach (var entry in _visibleEntries)
        {
            var row = CreateRow(entry);
            _rowBorders.Add(row);
            _rows.Children.Add(row);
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
        DisposeBindings(_selectionBindings);
        DisposeBindings(_rowBindings);
        DisposeBindings(_hintBindings);
        DisposeBindings(_bindings);
        _rows.Children.Clear();
        _rowBorders.Clear();
        _tabs.ItemsSource = null;
        _scroll.Content = null;
        Child = null;
        _visibleEntries = Array.Empty<ContextEntry>();
        _selectedIndex = -1;
        _getEntries = null;
        _getRecentIds = null;
        _onChoose = null;
    }

    private Border CreateRow(ContextEntry entry)
    {
        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("24,Auto,*"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new TablerIcon
        {
            Kind = entry.IsMcp ? TablerIconKind.Plug : TablerIconKind.Hammer,
            Size = 16,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        BindResource(icon, TablerIconBase.ForegroundProperty, "MutedColor", _rowBindings);
        content.Children.Add(icon);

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
        BindResource(name, TextBlock.ForegroundProperty, "ForegroundColor", _rowBindings);
        BindResource(description, TextBlock.ForegroundProperty, "MutedColor", _rowBindings);
        Grid.SetColumn(name, 1);
        Grid.SetColumn(description, 2);
        content.Children.Add(name);
        content.Children.Add(description);

        var row = new Border
        {
            Tag = entry,
            Height = RowHeight,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 0),
            Background = Brushes.Transparent,
            Child = content
        };
        return row;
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
                _selectedIndex = _rowBorders.IndexOf(border);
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
                var presenter = new KeyboardShortcutPresenter
                {
                    Shortcut = new KeyboardShortcut(shortcut, KeyModifiers.None),
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(2, 0)
                };
                presenter.Classes.Add("Compact");
                BindResource(presenter, TemplatedControl.CornerRadiusProperty, "LgCornerRadius", _hintBindings);
                BindResource(presenter, TemplatedControl.BackgroundProperty, "LightCardBackgroundColor", _hintBindings);
                hint.Children.Add(presenter);
            }
            else if (key is string text)
            {
                var separator = new TextBlock
                {
                    Text = text,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                BindResource(separator, TextBlock.ForegroundProperty, "MutedColor", _hintBindings);
                hint.Children.Add(separator);
            }
        }
        var caption = new TextBlock
        {
            Text = label,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        BindResource(caption, TextBlock.ForegroundProperty, "MutedColor", _hintBindings);
        hint.Children.Add(caption);
        return hint;
    }

    private void UpdateSelection()
    {
        // Every row keeps a full outline; only the selected row swaps to the accent brush.
        DisposeBindings(_selectionBindings);
        for (var index = 0; index < _rowBorders.Count; index++)
        {
            BindResource(_rowBorders[index], BorderBrushProperty,
                index == _selectedIndex ? "PrimaryColor" : "BorderColor", _selectionBindings);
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