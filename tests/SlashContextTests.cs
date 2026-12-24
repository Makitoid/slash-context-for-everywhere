using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Testing;
using Everywhere.Skills;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tabler.Avalonia;

namespace SlashContext.Tests;

public sealed class SlashContextTests
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string SkillTypeId = "makitoid.slash-context:skill";
    private const string McpTypeId = "makitoid.slash-context:mcp";

    private static Assembly ModAssembly =>
        AppDomain.CurrentDomain.GetAssemblies().First(assembly => assembly.GetName().Name == "SlashContext");

    private static object CreateSelections(ISkillManager skills, IChatPluginManager plugins, string dataDirectory)
    {
        var selectionsType = ModAssembly.GetType("SlashContext.ContextSelections", throwOnError: true)!;
        return Activator.CreateInstance(selectionsType, AnyInstance, binder: null,
            args: [skills, plugins, dataDirectory], culture: null)!;
    }

    private static object MakeEntry(string id, string name, string description, bool isMcp)
    {
        var entryType = ModAssembly.GetType("SlashContext.ContextEntry", throwOnError: true)!;
        return Activator.CreateInstance(entryType, id, name, description, isMcp)!;
    }

    private static object Invoke(object target, string method, params object?[] args)
    {
        return target.GetType().GetMethod(method, AnyInstance)!.Invoke(target, args)!;
    }

    private static IReadOnlyList<ModAttachment> SlashAttachments(ChatWindow window) =>
        window.ViewModel.ChatAttachments.OfType<ModAttachment>()
            .Where(attachment => attachment.TypeId is SkillTypeId or McpTypeId)
            .ToArray();

    private static void ClearSlashAttachments(ChatWindow window)
    {
        foreach (var attachment in SlashAttachments(window).ToArray())
        {
            window.ViewModel.RemoveAttachmentCommand.Execute(attachment);
        }
    }

    private static void EnsureAttachmentChipHost()
    {
        var locator = typeof(ChatWindow).Assembly.GetType("Everywhere.Common.ServiceLocator", throwOnError: true)!;
        var field = locator.GetField("_serviceProvider", BindingFlags.NonPublic | BindingFlags.Static)!;
        field.SetValue(null, ModTestHost.Current.Services);
    }

    [EverywhereModTest]
    public void Mod_Loads_AndIsActive()
    {
        var host = ModTestHost.Current;
        Assert.That(host.Mods.TryGetInfo("makitoid.slash-context", out var info), Is.True);
        Assert.That(info!.State, Is.EqualTo(ModState.Active));

        var registry = host.Services.GetRequiredService<IModAttachmentRegistry>();
        Assert.That(registry.TryGetHandler(SkillTypeId, out _), Is.True);
        Assert.That(registry.TryGetHandler(McpTypeId, out _), Is.True);
    }

    [EverywhereModTest]
    public void RecentSelections_DeduplicateAndPersist()
    {
        var host = ModTestHost.Current;
        var directory = Path.Combine(Path.GetTempPath(), "slashctx-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var selections = CreateSelections(
                host.Services.GetRequiredService<ISkillManager>(),
                host.Services.GetRequiredService<IChatPluginManager>(),
                directory);
            var first = MakeEntry("skill:first", "First", "first description", false);
            var second = MakeEntry("mcp:second", "Second", "second description", true);

            Invoke(selections, "Remember", first);
            Invoke(selections, "Remember", second);
            Invoke(selections, "Remember", first);

            var recent = (IReadOnlyList<string>)selections.GetType().GetProperty("RecentIds")!.GetValue(selections)!;
            Assert.That(recent, Is.EqualTo(new[] { "skill:first", "mcp:second" }));
            Assert.That(File.Exists(Path.Combine(directory, "recent.json")), Is.True);

            var reloaded = CreateSelections(
                host.Services.GetRequiredService<ISkillManager>(),
                host.Services.GetRequiredService<IChatPluginManager>(),
                directory);
            var reloadedRecent = (IReadOnlyList<string>)reloaded.GetType().GetProperty("RecentIds")!.GetValue(reloaded)!;
            Assert.That(reloadedRecent, Is.EqualTo(new[] { "skill:first", "mcp:second" }),
                "Recent selections must survive a reload.");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [EverywhereModTest]
    public async Task SkillAttachment_PrepareAndBuildModelContent_InjectsSkillBody()
    {
        var host = ModTestHost.Current;
        var registry = host.Services.GetRequiredService<IModAttachmentRegistry>();
        Assert.That(registry.TryGetHandler(SkillTypeId, out var handler), Is.True);

        var skills = host.Services.GetRequiredService<ISkillManager>();
        var skill = skills.SourceGroups.SelectMany(group => group.Skills)
            .FirstOrDefault(item => item.IsValid && item.IsEnabled);
        if (skill == null)
        {
            Assert.Ignore("The headless test host exposes no enabled skills.");
        }

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            skillId = skill!.Id,
            name = skill.Name
        });

        var attachment = new ModAttachment(
            new Everywhere.I18N.DirectLocaleKey(skill.Name),
            SkillTypeId,
            TablerIconKind.Bulb,
            payloadJson: json,
            fallbackPrompt: "Use skill " + skill.Name,
            deduplicationKey: "skill:" + skill.Id);

        var data = Activator.CreateInstance(typeof(ChatData))!;
        var root = Activator.CreateInstance(typeof(RootChatContext), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [data, null], culture: null)!;
        var prepareContext = new ModAttachmentPrepareContext((ChatContext)root, attachment);
        await handler!.PrepareAsync(attachment, prepareContext, CancellationToken.None);
        if (prepareContext.HasChanges)
        {
            typeof(ModAttachmentPrepareContext).GetMethod("ApplyTo", AnyInstance)!
                .Invoke(prepareContext, [attachment]);
        }

        var contents = new List<Microsoft.Extensions.AI.AIContent>();
        handler.BuildModelContent(attachment, contents);
        var text = string.Join("\n", contents.OfType<Microsoft.Extensions.AI.TextContent>().Select(item => item.Text));
        Assert.That(text, Does.Contain("User-selected skill"));
        Assert.That(text, Does.Contain(skill.Name));
        Assert.That(text, Does.Contain("Skill file:"));
        Assert.That(attachment.FallbackPrompt, Does.Contain(skill.Name));
    }

    [EverywhereModTest]
    public void SelectedMcpRulesets_AllowOnlySelectedMcpPlugins()
    {
        var rulesType = ModAssembly.GetType("SlashContext.SelectedMcpRulesets", throwOnError: true)!;
        var rules = (IToolRulesets)Activator.CreateInstance(rulesType, AnyInstance, binder: null,
            args: [new HashSet<string>(StringComparer.Ordinal) { "mcp.selected" }], culture: null)!;

        Assert.That(rules.GetPluginRule(Key("mcp.selected")), Is.True);
        Assert.That(rules.GetPluginRule(Key("mcp.other")), Is.False);
        Assert.That(rules.GetPluginRule(Key("builtin.web")), Is.Null);

        static IChatPluginKey Key(string value)
        {
            var proxy = DispatchProxy.Create<IChatPluginKey, PluginKeyProxy>();
            ((PluginKeyProxy)(object)proxy).Value = value;
            return proxy;
        }
    }

    [EverywhereModTest]
    public async Task ChatWindow_Slash_ShowsPicker_ChoosesWithEnter_AndDismissesWithEscape()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        try
        {
            EnsureAttachmentChipHost();
            window.Show();
            await host.DrainUIAsync();
            ClearSlashAttachments(window);

            var picker = window.GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(control => control.GetType().FullName == "SlashContext.PickerPanel");
            Assert.That(picker, Is.Not.Null, "The picker contribution must be realized inside the chat window.");
            Assert.That(picker!.IsVisible, Is.False);

            var input = window.GetVisualDescendants().OfType<ChatInputArea>().FirstOrDefault();
            Assert.That(input, Is.Not.Null);
            var editor = input!.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().FirstOrDefault();
            Assert.That(editor, Is.Not.Null, "The AvaloniaEdit text editor must be realized.");

            editor!.Text = "/";
            editor.CaretOffset = 1;
            editor.TextArea.Focus();
            editor.Focus();
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True, "Typing a slash must open the picker.");
            Assert.That(editor.IsFocused, Is.True, "The editor must own keyboard focus before key handling.");
            var overlay = picker.GetVisualParent() as Panel;
            Assert.That(overlay, Is.InstanceOf<OverlayLayer>(),
                "The picker must float in the window overlay layer instead of the composer slot.");
            var inputOrigin = ((Visual)input).TranslatePoint(new Point(0, 0), overlay!);
            Assert.That(inputOrigin, Is.Not.Null);
            Assert.That(picker.Bounds.Height, Is.GreaterThan(0), "The floating picker must be measured.");
            Assert.That(picker.Width, Is.EqualTo(input.Bounds.Width).Within(0.5),
                "The floating picker must match the composer width.");
            var tabs = picker.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            Assert.That(tabs, Is.Not.Null, "The categories must be hosted by a themed ListBox.");
            var firstTab = tabs!.ContainerFromIndex(0);
            var secondTab = tabs.ContainerFromIndex(1);
            Assert.That(firstTab, Is.Not.Null);
            Assert.That(secondTab, Is.Not.Null);
            Assert.That(secondTab!.Bounds.X, Is.GreaterThan(firstTab!.Bounds.X),
                "Category tabs must be laid out horizontally.");
            Assert.That(secondTab.Bounds.Y, Is.EqualTo(firstTab.Bounds.Y).Within(0.5),
                "Category tabs must share one row.");
            Assert.That(tabs.GetVisualDescendants().OfType<TablerIcon>().Select(icon => icon.Kind),
                Is.EqualTo(new TablerIconKind?[] { TablerIconKind.Clock, TablerIconKind.Bulb, TablerIconKind.Plug }),
                "Category tabs must show the built-in Clock, Bulb and Plug Tabler icons.");
            var inputTop = inputOrigin!.Value.Y;
            Assert.That(Canvas.GetLeft(picker), Is.EqualTo(inputOrigin.Value.X).Within(0.5),
                "The floating picker must stay aligned with the composer.");
            var floatingTop = Canvas.GetTop(picker);
            Assert.That(floatingTop, Is.GreaterThanOrEqualTo(0));
            Assert.That(floatingTop + picker.Bounds.Height <= overlay.Bounds.Height + 0.5 ||
                        picker.Bounds.Height > overlay.Bounds.Height - 16, Is.True,
                "The floating picker must stay inside the window unless it is taller than the window.");
            Assert.That(SlashAttachments(window), Is.Empty);

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False, "Escape must close the picker.");
            Assert.That(window.IsVisible, Is.True, "Escape must not close or hide the chat window.");

            editor.Text = "/x";
            editor.CaretOffset = 2;
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True, "Editing the query after dismissal must reopen the picker.");

            editor.Text = "/zzzzzz";
            editor.CaretOffset = 7;
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True, "A query without matches must keep the picker open.");
            var compactTop = Canvas.GetTop(picker);
            Assert.That(compactTop, Is.GreaterThanOrEqualTo(0));
            Assert.That(compactTop + picker.Bounds.Height, Is.LessThanOrEqualTo(inputTop + 0.5),
                "The floating picker must sit above the composer input when there is room.");
            Assert.That(Canvas.GetLeft(picker), Is.EqualTo(inputOrigin.Value.X).Within(0.5));
            editor.Text = "/";
            editor.CaretOffset = 1;
            await host.DrainUIAsync();
            if (!picker.GetVisualDescendants().OfType<Border>().Any(border => border.Tag != null))
            {
                Assert.Ignore("The headless test host exposes no skills or MCP servers to choose.");
            }

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False, "Enter must choose the highlighted entry and close the picker.");
            Assert.That(editor.Text ?? string.Empty, Is.EqualTo(string.Empty), "Choosing removes the slash query text.");
            Assert.That(SlashAttachments(window), Has.Count.EqualTo(1),
                "A selected skill or MCP must appear as a host ModAttachment chip.");
            Assert.That(window.ViewModel.ChatInputAreaText ?? string.Empty, Is.Empty,
                "Enter in the picker must not submit the chat message.");
        }
        finally
        {
            ClearSlashAttachments(window);
            window.Close();
            await host.DrainUIAsync();
        }
    }

    [EverywhereModTest]
    public async Task ChatWindow_Slash_Trigger_ReopensAfterDismissal_AndHandlesTextBeforeSlash()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        try
        {
            EnsureAttachmentChipHost();
            window.Show();
            await host.DrainUIAsync();
            ClearSlashAttachments(window);
            var picker = window.GetVisualDescendants().OfType<Control>()
                .First(control => control.GetType().FullName == "SlashContext.PickerPanel");
            var input = window.GetVisualDescendants().OfType<ChatInputArea>().First();
            var editor = input.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
            editor.TextArea.Focus();
            editor.Focus();

            async Task SetText(string text)
            {
                editor.Text = text;
                editor.CaretOffset = text.Length;
                await host.DrainUIAsync();
            }

            await SetText("/");
            Assert.That(picker.IsVisible, Is.True, "Typing a slash must open the picker.");
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False, "Escape must close the picker.");

            await SetText(string.Empty);
            await SetText("/");
            Assert.That(picker.IsVisible, Is.True, "Retyping a slash after dismissal must reopen the picker.");

            await SetText("hello/");
            Assert.That(picker.IsVisible, Is.True, "A slash after existing text must open the picker without a leading space.");
            var baselineRows = picker.GetVisualDescendants().OfType<Border>().Count(border => border.Tag != null);

            await SetText("//");
            Assert.That(picker.IsVisible, Is.True, "Consecutive slashes must keep the picker open.");
            var repeatedRows = picker.GetVisualDescendants().OfType<Border>().Count(border => border.Tag != null);
            Assert.That(repeatedRows, Is.EqualTo(baselineRows),
                "Consecutive slashes must keep the empty-query list unchanged.");

            if (baselineRows > 0)
            {
                await SetText("hello/");
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await host.DrainUIAsync();
                Assert.That(editor.Text ?? string.Empty, Is.EqualTo("hello"),
                    "Choosing must remove only the slash trigger, keeping the preceding text.");

                await SetText("//");
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await host.DrainUIAsync();
                Assert.That(editor.Text ?? string.Empty, Is.EqualTo(string.Empty),
                    "Choosing from consecutive slashes must remove the whole trigger.");
            }

            await SetText(string.Empty);
        }
        finally
        {
            ClearSlashAttachments(window);
            window.Close();
            await host.DrainUIAsync();
        }
    }

    [EverywhereModTest]
    public async Task ChatWindow_Slash_PickerRecoversAfterHostRebuildsComposer()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        EnsureAttachmentChipHost();
        window.Show();
        await host.DrainUIAsync();
        try
        {
            var picker = window.GetVisualDescendants().OfType<Control>()
                .First(control => control.GetType().FullName == "SlashContext.PickerPanel");
            var input = window.GetVisualDescendants().OfType<ChatInputArea>().First();
            var editor = input.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
            var contribution = window.GetVisualDescendants()
                .OfType<StackPanel>()
                .First(panel => panel.Children.OfType<TextBlock>().Any() &&
                                panel.GetVisualParent() is Border);
            var container = (Control)contribution.GetVisualParent()!;
            var contributionSlot = (Panel)container.GetVisualParent()!;
            var overlay = (Panel)picker.GetVisualParent()!;

            contributionSlot.Children.Remove(container);
            await host.DrainUIAsync();
            contributionSlot.Children.Add(container);
            await host.DrainUIAsync();

            overlay.Children.Remove(picker);
            await host.DrainUIAsync();

            editor.Text = "/";
            editor.CaretOffset = 1;
            editor.TextArea.Focus();
            editor.Focus();
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True,
                "The picker must recover after the host rebuilds the composer or the overlay layer.");
            Assert.That(picker.GetVisualParent(), Is.SameAs(overlay),
                "The recovered picker must live in the live overlay layer again.");

            editor.Text = string.Empty;
            editor.CaretOffset = 0;
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False);
        }
        finally
        {
            window.Close();
            await host.DrainUIAsync();
        }
    }

    [EverywhereModTest]
    public async Task Mod_Disable_UnloadsWithoutRestart()
    {
        var host = ModTestHost.Current;
        var unloaded = await host.ModManager.SetEnabledAsync("makitoid.slash-context", false);
        await host.DrainUIAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloaded.Status.ToString(), Is.EqualTo("Applied"));
            Assert.That(host.ModManager.IsRestartRequired, Is.False);
            Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
        }
    }

    public class PluginKeyProxy : DispatchProxy
    {
        public string? Value { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name == "get_Key" ? Value : null;
        }
    }
}
