using System.Reflection;
using System.Runtime.Loader;
using Avalonia.Threading;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Mods.Api;
using Everywhere.Skills;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using MonoMod.RuntimeDetour;

namespace SlashContext;

/// <summary>
/// Adds slash-command skill and MCP selection to the chat composer through host-owned attachments.
/// </summary>
public sealed class SlashContextMod : IMod, IAsyncDisposable
{
    private readonly List<ComposerController> _composers = [];
    private IModContext? _context;
    private Hook? _windowKeyHook;
    private IDisposable? _chatContribution;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;
        var skills = context.Services.GetRequiredService<ISkillManager>();
        var plugins = context.Services.GetRequiredService<IChatPluginManager>();
        var attachmentRegistry = context.Services.GetRequiredService<IModAttachmentRegistry>();
        var rulesetRegistry = context.Services.GetRequiredService<IChatToolRulesetRegistry>();

        var selections = new ContextSelections(skills, plugins, context.DataDirectory);
        var skillHandler = new SkillAttachmentHandler(skills);
        var mcpHandler = new McpAttachmentHandler();
        var factory = new SlashAttachmentFactory(context, skillHandler, mcpHandler);
        var mcpTypeId = SlashAttachmentIds.McpTypeId(attachmentRegistry, context);

        context.Register(attachmentRegistry.Register(context, skillHandler));
        context.Register(attachmentRegistry.Register(context, mcpHandler));
        context.Register(rulesetRegistry.Register(
            context,
            rulesetContext =>
            {
                var selected = SlashAttachmentQueries.CollectMcpPluginKeys(rulesetContext, mcpTypeId, mcpHandler);
                return selected.Count > 0 ? new SelectedMcpRulesets(selected) : null;
            },
            order: ChatToolRulesetOrder.Default));

        AddWindowKeyHook();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!EverywhereApi.TryGetChat(out var chat))
            {
                throw new InvalidOperationException("The Everywhere chat extension API is unavailable.");
            }
            _chatContribution = chat.UI.Contribute(ChatSlotIds.ComposerAbove, new ChatViewContribution
            {
                Id = "makitoid.slash-context.picker",
                TitleKey = new DirectLocaleKey("技能与 MCP"),
                ViewFactory = surface =>
                {
                    if (surface.Window == null)
                    {
                        return new ChatSurfaceViewLease(new Avalonia.Controls.Border(), null);
                    }
                    var controller = new ComposerController(surface.Window, selections, factory);
                    _composers.Add(controller);
                    return new ChatSurfaceViewLease(controller.View, controller);
                }
            });
            context.Register(_chatContribution);
        }, DispatcherPriority.Normal, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _windowKeyHook?.Dispose();
        _windowKeyHook = null;

        if (_context?.StopReason != ModStopReason.Exit)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _chatContribution?.Dispose();
                foreach (var composer in _composers)
                {
                    composer.Dispose();
                }
                _composers.Clear();
            });
        }
        else
        {
            _composers.Clear();
        }

        _chatContribution = null;
        _context = null;
    }

    private void AddWindowKeyHook()
    {
        var method = typeof(ChatWindow).GetMethod("HandleKeyDown", BindingFlags.Instance | BindingFlags.NonPublic);
        if (method == null)
        {
            throw new MissingMethodException(
                "Slash Context requires Everywhere.Views.ChatWindow.HandleKeyDown, which is not available in this Everywhere version.");
        }

        using (AssemblyLoadContext.EnterContextualReflection(null))
        {
            _windowKeyHook = new Hook(method, (WindowKeyHook)HandleWindowKey);
        }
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

    private delegate void WindowKeyOriginal(ChatWindow window, object? sender, Avalonia.Input.KeyEventArgs args);
    private delegate void WindowKeyHook(WindowKeyOriginal original, ChatWindow window, object? sender, Avalonia.Input.KeyEventArgs args);
}
