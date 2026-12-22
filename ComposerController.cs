using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Everywhere.Chat;
using Everywhere.Views;
using Tabler.Avalonia;

namespace SlashContext;

internal sealed class ComposerController : IDisposable
{
    private const double OverlayGap = 6;
    private const double OverlayMargin = 8;

    public ChatWindow Window { get; }
    public StackPanel View { get; } = new() { Spacing = 6 };

    private readonly ContextSelections _selections;
    private readonly WrapPanel _tags = new() { Orientation = Orientation.Horizontal };
    private readonly PickerPanel _picker;
    private readonly TextBlock _error = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private ChatInputArea? _input;
    private TextEditor? _editor;
    private OverlayLayer? _overlay;
    private double _placedLeft = double.NaN;
    private double _placedTop = double.NaN;
    private bool _isDisposed;
    private bool _isUpdating;
    private bool _isRefreshPending;
    private bool _isDismissed;
    private int _slashOffset = -1;
    private int _queryLength;

    public ComposerController(ChatWindow window, ContextSelections selections)
    {
        Window = window;
        _selections = selections;
        _picker = new PickerPanel(_selections.GetEntries, () => _selections.RecentIds, Choose)
        {
            IsVisible = false
        };
        View.Children.Add(_tags);
        View.Children.Add(_error);
        View.AttachedToVisualTree += OnAttached;
        Window.LayoutUpdated += OnWindowLayoutUpdated;
        Window.AddHandler(TextBox.TextChangedEvent, OnComposerTextChanged, RoutingStrategies.Bubble);
        Window.ViewModel.ChatContextManager.PropertyChanged += OnConversationChanged;
        Window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
    }

    public bool HandleKey(KeyEventArgs args)
    {
        EnsureReferences();
        if (_isDisposed || !_picker.IsVisible || _input?.IsKeyboardFocusWithin != true)
        {
            return false;
        }
        var textEditor = _input.GetVisualDescendants().OfType<ChatTextEditor>().FirstOrDefault();
        if (textEditor?.IsComposing == true || args.KeyModifiers != KeyModifiers.None)
        {
            return false;
        }
        switch (args.Key)
        {
            case Key.Up:
                _picker.MoveSelection(-1);
                break;
            case Key.Down:
                _picker.MoveSelection(1);
                break;
            case Key.Left:
                _picker.SwitchCategory(-1);
                break;
            case Key.Right:
                _picker.SwitchCategory(1);
                break;
            case Key.Enter:
            case Key.Tab:
                _picker.ChooseSelection();
                break;
            case Key.Escape:
                Dismiss();
                break;
            default:
                return false;
        }
        UpdateOverlayPlacement();
        args.Handled = true;
        return true;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        View.AttachedToVisualTree -= OnAttached;
        Window.LayoutUpdated -= OnWindowLayoutUpdated;
        Window.RemoveHandler(TextBox.TextChangedEvent, OnComposerTextChanged);
        Window.ViewModel.ChatContextManager.PropertyChanged -= OnConversationChanged;
        Window.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        if (_overlay != null)
        {
            _picker.SizeChanged -= OnPickerSizeChanged;
            _overlay.Children.Remove(_picker);
            _overlay = null;
        }
        if (_editor != null)
        {
            _editor.TextChanged -= OnEditorTextChanged;
            _editor.TextArea.Caret.PositionChanged -= OnEditorCaretChanged;
        }
        _picker.Dispose();
        _tags.Children.Clear();
        View.Children.Clear();
        _input = null;
        _editor = null;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (_isDisposed)
        {
            return;
        }
        EnsureReferences();
        RenderTags();
    }

    /// <summary>
    /// Re-resolves the composer input, its editor and the overlay layer whenever the host rebuilds
    /// any of them (template re-application, window re-creation, contribution re-realization).
    /// </summary>
    private void EnsureReferences()
    {
        if (_isDisposed)
        {
            return;
        }
        if (_input == null || !ReferenceEquals(TopLevel.GetTopLevel(_input), Window))
        {
            var input = Window.GetVisualDescendants().OfType<ChatInputArea>().FirstOrDefault();
            if (!ReferenceEquals(input, _input))
            {
                _input = input;
                Serilog.Log.Information("SlashContext: composer input resolved ({Found})", input != null);
            }
        }
        var editor = _editor;
        var isCurrent = editor != null && ReferenceEquals(TopLevel.GetTopLevel(editor), Window) &&
                        (_input == null || editor.GetVisualAncestors().Contains(_input));
        if (!isCurrent)
        {
            var resolved = _input?.GetVisualDescendants().OfType<TextEditor>().FirstOrDefault();
            if (!ReferenceEquals(resolved, editor))
            {
                if (editor != null)
                {
                    editor.TextChanged -= OnEditorTextChanged;
                    editor.TextArea.Caret.PositionChanged -= OnEditorCaretChanged;
                }
                _editor = resolved;
                if (resolved != null)
                {
                    resolved.TextChanged += OnEditorTextChanged;
                    resolved.TextArea.Caret.PositionChanged += OnEditorCaretChanged;
                }
                Serilog.Log.Information("SlashContext: composer editor resolved ({Found})", resolved != null);
            }
        }
        AttachPicker();
    }

    private void AttachPicker()
    {
        if (_isDisposed || _input == null)
        {
            return;
        }
        var layer = OverlayLayer.GetOverlayLayer(_input);
        if (layer == null)
        {
            return;
        }
        if (!ReferenceEquals(layer, _overlay))
        {
            if (_overlay != null)
            {
                _overlay.Children.Remove(_picker);
            }
            _overlay = layer;
            _placedLeft = double.NaN;
            _placedTop = double.NaN;
            Serilog.Log.Information("SlashContext: picker attached to the overlay layer");
        }
        if (!ReferenceEquals(_picker.GetVisualParent(), layer))
        {
            layer.Children.Remove(_picker);
            layer.Children.Add(_picker);
            _picker.SizeChanged -= OnPickerSizeChanged;
            _picker.SizeChanged += OnPickerSizeChanged;
            Serilog.Log.Information("SlashContext: picker re-parented into the overlay layer");
        }
    }

    private void OnEditorTextChanged(object? sender, EventArgs args)
    {
        if (!_isUpdating)
        {
            _isDismissed = false;
        }
        ScheduleRefresh();
    }

    private void OnEditorCaretChanged(object? sender, EventArgs args)
    {
        ScheduleRefresh();
    }

    private void OnComposerTextChanged(object? sender, TextChangedEventArgs args)
    {
        if (args.Source is not Visual source || _input == null)
        {
            return;
        }
        if (source != _input && !source.GetVisualAncestors().Contains(_input))
        {
            return;
        }
        EnsureReferences();
        if (!_isUpdating)
        {
            _isDismissed = false;
        }
        ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        if (_isUpdating || _isDisposed || _isRefreshPending)
        {
            return;
        }
        _isRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isRefreshPending = false;
            if (!_isDisposed)
            {
                RefreshQuery();
            }
        });
    }

    private void RefreshQuery()
    {
        EnsureReferences();
        if (_editor == null)
        {
            return;
        }
        if (_isDismissed)
        {
            _picker.IsVisible = false;
            return;
        }
        var text = _editor.Text ?? string.Empty;
        var caret = Math.Clamp(_editor.CaretOffset, 0, text.Length);
        var tokenStart = caret;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]) &&
               text[tokenStart - 1] != ChatTextEditor.ObjectReplacementCharacter)
        {
            tokenStart--;
        }
        if (tokenStart >= caret)
        {
            _picker.IsVisible = false;
            return;
        }
        // Trigger on the last slash of the current token so it works after existing text,
        // and collapse consecutive slashes into one empty-query trigger.
        var slashIndex = text.LastIndexOf('/', caret - 1, caret - tokenStart);
        if (slashIndex < 0)
        {
            _picker.IsVisible = false;
            return;
        }
        var triggerStart = slashIndex;
        while (triggerStart > tokenStart && text[triggerStart - 1] == '/')
        {
            triggerStart--;
        }
        _slashOffset = triggerStart;
        _queryLength = caret - triggerStart;
        _picker.Refresh(text[(slashIndex + 1)..caret]);
        _picker.IsVisible = true;
        UpdateOverlayPlacement();
    }

    private void Choose(ContextEntry entry)
    {
        if (_editor == null || _slashOffset < 0)
        {
            return;
        }
        _error.IsVisible = false;
        try
        {
            _selections.Add(CurrentConversationId, entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(exception, "Unable to save Slash Context recent items");
            _error.Text = "已添加，最近使用记录保存失败。";
            _error.IsVisible = true;
        }
        _isUpdating = true;
        try
        {
            _editor.Document.Remove(_slashOffset, _queryLength);
            _editor.CaretOffset = _slashOffset;
            Dismiss();
            RenderTags();
            _input?.Focus();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private Guid CurrentConversationId => Window.ViewModel.ChatContextManager.Current.Data.Metadata.Id;

    private void RenderTags()
    {
        _tags.Children.Clear();
        foreach (var entry in _selections.Get(CurrentConversationId).Entries)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            content.Children.Add(new TablerIcon
            {
                Kind = entry.IsMcp ? TablerIconKind.Plug : TablerIconKind.Bulb,
                Width = 15,
                Height = 15,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = entry.Name,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            });
            var remove = new Button
            {
                Content = "×",
                Tag = entry.Id,
                Padding = new Thickness(2, 0),
                MinWidth = 18,
                MinHeight = 18,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.Parse("#388BFF"))
            };
            ToolTip.SetTip(remove, "移除 " + entry.Name);
            remove.Click += OnRemoveClick;
            content.Children.Add(remove);
            var chip = new Border
            {
                Child = content,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 5),
                Margin = new Thickness(0, 0, 6, 5),
                Background = new SolidColorBrush(Color.Parse("#18388BFF"))
            };
            TextElement.SetForeground(chip, new SolidColorBrush(Color.Parse("#388BFF")));
            ToolTip.SetTip(chip, entry.Description);
            _tags.Children.Add(chip);
        }
        _tags.IsVisible = _tags.Children.Count > 0;
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string id })
        {
            _selections.Remove(CurrentConversationId, id);
            RenderTags();
            _input?.Focus();
        }
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ChatContextManager.Current))
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
            {
                Dismiss();
                _isDismissed = false;
                RenderTags();
            }
        });
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_picker.IsVisible && args.Source is Visual visual && visual != _picker &&
            !visual.GetVisualAncestors().Any(ancestor => ancestor == View || ancestor == _input || ancestor == _picker))
        {
            Dismiss();
        }
    }

    private void Dismiss()
    {
        _picker.IsVisible = false;
        _isDismissed = true;
    }

    private void OnWindowLayoutUpdated(object? sender, EventArgs args)
    {
        if (_isDisposed)
        {
            return;
        }
        if (_editor == null || !ReferenceEquals(TopLevel.GetTopLevel(_editor), Window) ||
            _input == null || !ReferenceEquals(TopLevel.GetTopLevel(_input), Window) ||
            _overlay == null || !ReferenceEquals(_picker.GetVisualParent(), _overlay))
        {
            EnsureReferences();
        }
        UpdateOverlayPlacement();
    }

    private void OnPickerSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        UpdateOverlayPlacement();
    }

    /// <summary>
    /// Keeps the picker floating above the composer inside the window overlay layer, so it no longer
    /// consumes composer layout space.
    /// </summary>
    private void UpdateOverlayPlacement()
    {
        if (_isDisposed || _overlay == null || _input == null || !_picker.IsVisible)
        {
            return;
        }
        var available = _overlay.AvailableSize;
        if (available.Width <= 0 || available.Height <= 0)
        {
            return;
        }
        if (_input.TranslatePoint(default, _overlay) is not { } origin)
        {
            return;
        }
        var width = _input.Bounds.Width;
        if (width <= 0)
        {
            return;
        }
        if (!width.Equals(_picker.Width))
        {
            _picker.Width = width;
        }
        // Measure with the same constraint the overlay canvas passes down, so this stays loop-free.
        _picker.Measure(available);
        var height = _picker.DesiredSize.Height;
        var left = Math.Min(Math.Max(origin.X, 0), Math.Max(0, available.Width - width));
        var top = origin.Y - height - OverlayGap;
        if (top < OverlayMargin)
        {
            top = origin.Y + _input.Bounds.Height + OverlayGap;
        }
        var maxTop = Math.Max(OverlayMargin, available.Height - height - OverlayMargin);
        top = Math.Min(Math.Max(top, OverlayMargin), maxTop);
        if (!left.Equals(_placedLeft))
        {
            _placedLeft = left;
            Canvas.SetLeft(_picker, left);
        }
        if (!top.Equals(_placedTop))
        {
            _placedTop = top;
            Canvas.SetTop(_picker, top);
        }
    }
}