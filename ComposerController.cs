using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Everywhere.Chat;
using Everywhere.Views;

namespace SlashContext;

internal sealed class ComposerController : IDisposable
{
    private const double OverlayGap = 6;
    private const double OverlayMargin = 8;

    public ChatWindow Window { get; }
    public StackPanel View { get; } = new() { Spacing = 6 };

    private readonly ContextSelections _selections;
    private readonly SlashAttachmentFactory _attachments;
    private readonly PickerPanel _picker;
    private readonly TextBlock _error = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private readonly HashSet<Guid> _knownUserNodes = [];
    private ChatInputArea? _input;
    private TextEditor? _editor;
    private OverlayLayer? _overlay;
    private ChatData? _chatData;
    private double _placedLeft = double.NaN;
    private double _placedTop = double.NaN;
    private bool _isDisposed;
    private bool _isUpdating;
    private bool _isRefreshPending;
    private bool _isDismissed;
    private bool _isRestoring;
    private int _slashOffset = -1;
    private int _queryLength;

    public ComposerController(ChatWindow window, ContextSelections selections, SlashAttachmentFactory attachments)
    {
        Window = window;
        _selections = selections;
        _attachments = attachments;
        _picker = new PickerPanel(_selections.GetEntries, () => _selections.RecentIds, Choose)
        {
            IsVisible = false
        };
        _error[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("DestructiveColor");
        View.Children.Add(_error);
        View.AttachedToVisualTree += OnAttached;
        Window.LayoutUpdated += OnWindowLayoutUpdated;
        Window.AddHandler(TextBox.TextChangedEvent, OnComposerTextChanged, RoutingStrategies.Bubble);
        Window.ViewModel.ChatContextManager.PropertyChanged += OnConversationChanged;
        Window.ViewModel.ChatAttachments.CollectionChanged += OnAttachmentsChanged;
        Window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
        BindConversation();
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
        Window.ViewModel.ChatAttachments.CollectionChanged -= OnAttachmentsChanged;
        UnbindConversation();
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
        RestoreConversationAttachments();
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
            var alreadyAttached = Window.ViewModel.ChatAttachments.OfType<ModAttachment>()
                .Any(attachment => string.Equals(attachment.DeduplicationKey, entry.Id, StringComparison.Ordinal));
            if (!alreadyAttached)
            {
                var attachment = _attachments.Create(entry);
                if (!Window.ViewModel.TryAddAttachment(attachment))
                {
                    _error.Text = "无法添加附件，已达到当前对话的附件上限。";
                    _error.IsVisible = true;
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Unable to attach Slash Context selection");
            _error.Text = "无法添加所选技能或 MCP。";
            _error.IsVisible = true;
            return;
        }
        try
        {
            _selections.Remember(entry);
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
            _input?.Focus();
        }
        finally
        {
            _isUpdating = false;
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
                BindConversation();
                RestoreConversationAttachments();
            }
        });
    }

    private void OnAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (!_isDisposed)
        {
            _error.IsVisible = false;
        }
    }

    private void BindConversation()
    {
        UnbindConversation();
        _chatData = Window.ViewModel.ChatContextManager.Current.Data;
        _knownUserNodes.Clear();
        foreach (var node in _chatData.SelectedNodes)
        {
            if (node.Message is UserChatMessage)
            {
                _knownUserNodes.Add(node.Id);
            }
        }
        ((INotifyPropertyChanged)_chatData).PropertyChanged += OnChatDataChanged;
        _chatData.BranchChanged += OnChatBranchChanged;
        _chatData.DurableChanged += OnChatBranchChanged;
    }

    private void UnbindConversation()
    {
        if (_chatData == null)
        {
            return;
        }
        ((INotifyPropertyChanged)_chatData).PropertyChanged -= OnChatDataChanged;
        _chatData.BranchChanged -= OnChatBranchChanged;
        _chatData.DurableChanged -= OnChatBranchChanged;
        _chatData = null;
    }

    private void OnChatDataChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or nameof(ChatData.SelectedNodes))
        {
            Dispatcher.UIThread.Post(RestoreConversationAttachments);
        }
    }

    private void OnChatBranchChanged(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(RestoreConversationAttachments);
    }

    /// <summary>
    /// After a user message is sent, copy its slash attachments back onto the next draft so the
    /// conversation keeps the same skill and MCP selection until the user removes a chip.
    /// </summary>
    private void RestoreConversationAttachments()
    {
        if (_isDisposed || _isRestoring || _chatData == null)
        {
            return;
        }

        _isRestoring = true;
        try
        {
            foreach (var node in _chatData.SelectedNodes)
            {
                if (node.Message is not UserChatMessage user || !_knownUserNodes.Add(node.Id))
                {
                    continue;
                }

                foreach (var attachment in user.Attachments.OfType<ModAttachment>())
                {
                    var restored = _attachments.Recreate(attachment);
                    if (restored != null)
                    {
                        Window.ViewModel.TryAddAttachment(restored);
                    }
                }
            }
        }
        finally
        {
            _isRestoring = false;
        }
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