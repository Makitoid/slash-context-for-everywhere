using System.Reflection;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Mods.Api;
using Everywhere.Prompting;
using Everywhere.Skills;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.RuntimeDetour;

namespace SlashContext;

/// <summary>
/// Adds conversation-scoped skill and MCP selection to the chat composer.
/// </summary>
public sealed class SlashContextMod : IMod, IAsyncDisposable
{
    private readonly List<IDisposable> _registrations = [];
    private readonly List<ComposerController> _composers = [];
    private IModContext? _context;
    private ContextSelections? _selections;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _selections = new ContextSelections(
            context.Services.GetRequiredService<ISkillManager>(),
            context.Services.GetRequiredService<IChatPluginManager>(), context.DataDirectory);

        AddHook(typeof(ChatPluginManager), nameof(ChatPluginManager.CreateScopeAsync),
            BindingFlags.Instance | BindingFlags.Public, (ScopeHook)CreateScope);
        AddHook(typeof(ChatHistoryBuilder), nameof(ChatHistoryBuilder.CaptureModelInputAsync),
            BindingFlags.Static | BindingFlags.Public, (CaptureHook)CaptureInput);
        AddHook(typeof(ChatWindow), "HandleKeyDown",
            BindingFlags.Instance | BindingFlags.NonPublic, (WindowKeyHook)HandleWindowKey);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!EverywhereApi.TryGetChat(out var chat))
            {
                throw new InvalidOperationException("The Everywhere chat extension API is unavailable.");
            }
            _registrations.Add(chat.UI.Contribute(ChatSlotIds.ComposerAbove, new ChatViewContribution
            {
                Id = "makitoid.slash-context.picker",
                TitleKey = new DirectLocaleKey("技能与 MCP"),
                ViewFactory = surface =>
                {
                    if (surface.Window == null)
                    {
                        return new ChatSurfaceViewLease(new Avalonia.Controls.Border(), null);
                    }
                    var controller = new ComposerController(surface.Window, _selections);
                    _composers.Add(controller);
                    return new ChatSurfaceViewLease(controller.View, controller);
                }
            }));
        }, DispatcherPriority.Normal, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_context?.StopReason != ModStopReason.Exit)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var registration in _registrations.AsEnumerable().Reverse())
                {
                    registration.Dispose();
                }
                foreach (var composer in _composers)
                {
                    composer.Dispose();
                }
                _composers.Clear();
            });
        }
        else
        {
            foreach (var registration in _registrations.AsEnumerable().Reverse())
            {
                if (registration is Hook)
                {
                    registration.Dispose();
                }
            }
        }
        _registrations.Clear();
        _selections = null;
        _context = null;
    }

    private void AddHook(Type hostType, string methodName, BindingFlags flags, Delegate callback)
    {
        var method = hostType.GetMethod(methodName, flags);
        if (method == null)
        {
            throw new MissingMethodException(
                $"Slash Context requires {hostType.FullName}.{methodName}, which is not available in this Everywhere version.");
        }
        _registrations.Add(new Hook(method, callback));
    }

    private Task<IChatPluginScope> CreateScope(ScopeOriginal original, ChatPluginManager manager,
        AssistantConfiguration configuration, ChatContext context, ChatMessageNode node,
        IToolRulesets? rules, CancellationToken cancellationToken)
    {
        var selection = _selections?.Get(context.Root.Data.Metadata.Id);
        if (selection?.HasMcpSelection == true)
        {
            rules = new ConversationToolRules(rules, selection.Entries.Where(entry => entry.IsMcp)
                .Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal));
        }
        return original(manager, configuration, context, node, rules, cancellationToken);
    }

    private ValueTask<ChatModelInput> CaptureInput(CaptureOriginal original, IPromptRenderer renderer,
        string systemPrompt, IReadOnlyList<Everywhere.Chat.ChatMessage> messages, Modalities modalities,
        IReadOnlySet<ChatImageOccurrence>? images, CancellationToken cancellationToken,
        ChatContext? context, string? dialect, bool supportsToolResultBlocks)
    {
        return original(renderer, _selections?.AppendSkills(context, systemPrompt) ?? systemPrompt,
            messages, modalities, images, cancellationToken, context, dialect, supportsToolResultBlocks);
    }

    private void HandleWindowKey(WindowKeyOriginal original, ChatWindow window, object? sender, Avalonia.Input.KeyEventArgs args)
    {
        foreach (var composer in _composers)
        {
            if (composer.Window == window && composer.HandleKey(args))
            {
                return;
            }
        }
        original(window, sender, args);
    }

    private sealed class ConversationToolRules(IToolRulesets? inherited, HashSet<string> selected) : IToolRulesets
    {
        public bool? GetPluginRule(IChatPluginKey plugin)
        {
            return plugin.Key.StartsWith("mcp.", StringComparison.Ordinal)
                ? selected.Contains(plugin.Key)
                : inherited?.GetPluginRule(plugin);
        }

        public bool? GetFunctionRule(IChatPluginKey plugin, ChatFunction function)
        {
            return inherited?.GetFunctionRule(plugin, function);
        }
    }

    private delegate Task<IChatPluginScope> ScopeOriginal(ChatPluginManager manager, AssistantConfiguration configuration,
        ChatContext context, ChatMessageNode node, IToolRulesets? rules, CancellationToken cancellationToken);
    private delegate Task<IChatPluginScope> ScopeHook(ScopeOriginal original, ChatPluginManager manager,
        AssistantConfiguration configuration, ChatContext context, ChatMessageNode node,
        IToolRulesets? rules, CancellationToken cancellationToken);
    private delegate ValueTask<ChatModelInput> CaptureOriginal(IPromptRenderer renderer, string systemPrompt,
        IReadOnlyList<Everywhere.Chat.ChatMessage> messages, Modalities modalities,
        IReadOnlySet<ChatImageOccurrence>? images, CancellationToken cancellationToken,
        ChatContext? context, string? dialect, bool supportsToolResultBlocks);
    private delegate ValueTask<ChatModelInput> CaptureHook(CaptureOriginal original, IPromptRenderer renderer,
        string systemPrompt, IReadOnlyList<Everywhere.Chat.ChatMessage> messages, Modalities modalities,
        IReadOnlySet<ChatImageOccurrence>? images, CancellationToken cancellationToken,
        ChatContext? context, string? dialect, bool supportsToolResultBlocks);
    private delegate void WindowKeyOriginal(ChatWindow window, object? sender, Avalonia.Input.KeyEventArgs args);
    private delegate void WindowKeyHook(WindowKeyOriginal original, ChatWindow window, object? sender, Avalonia.Input.KeyEventArgs args);
}