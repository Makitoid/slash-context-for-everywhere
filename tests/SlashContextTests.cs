using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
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
        var flags = AnyInstance;
        return target.GetType().GetMethod(method, flags)!.Invoke(target, args)!;
    }

    private static Color BrushColor(IBrush? brush) => brush is ISolidColorBrush solid ? solid.Color : default;

    private static Color ResourceColor(object? resource) => resource switch
    {
        Color color => color,
        ISolidColorBrush brush => brush.Color,
        _ => default
    };

    [EverywhereModTest]
    public void Mod_Loads_AndIsActive()
    {
        var host = ModTestHost.Current;
        Assert.That(host.Mods.TryGetInfo("makitoid.slash-context", out var info), Is.True);
        Assert.That(info!.State, Is.EqualTo(ModState.Active));
    }

    [EverywhereModTest]
    public void Selections_Deduplicate_IsolateConversations_AndPersistRecent()
    {
        var host = ModTestHost.Current;
        var directory = Path.Combine(Path.GetTempPath(), "slashctx-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var selections = CreateSelections(
                host.Services.GetRequiredService<ISkillManager>(),
                host.Services.GetRequiredService<IChatPluginManager>(),
                directory);
            var conversationA = Guid.NewGuid();
            var conversationB = Guid.NewGuid();
            var first = MakeEntry("skill:first", "First", "first description", false);
            var second = MakeEntry("mcp:second", "Second", "second description", true);

            Invoke(selections, "Add", conversationA, first);
            Invoke(selections, "Add", conversationA, second);
            Invoke(selections, "Add", conversationA, first);

            var selectionA = Invoke(selections, "Get", conversationA);
            var entries = (Array)selectionA.GetType().GetProperty("Entries")!.GetValue(selectionA)!;
            Assert.That(entries.Length, Is.EqualTo(2), "Duplicate selection must not be added twice.");
            Assert.That(selectionA.GetType().GetProperty("HasMcpSelection")!.GetValue(selectionA), Is.True);

            var entriesB = (Array)Invoke(selections, "Get", conversationB).GetType().GetProperty("Entries")!.GetValue(
                Invoke(selections, "Get", conversationB))!;
            Assert.That(entriesB, Is.Empty, "Another conversation must not inherit the selection.");

            var recent = (IReadOnlyList<string>)selections.GetType().GetProperty("RecentIds")!.GetValue(selections)!;
            Assert.That(recent, Is.EqualTo(new[] { "skill:first", "mcp:second" }));
            Assert.That(File.Exists(Path.Combine(directory, "recent.json")), Is.True);

            Invoke(selections, "Remove", conversationA, "skill:first");
            var afterRemove = (Array)Invoke(selections, "Get", conversationA).GetType().GetProperty("Entries")!
                .GetValue(Invoke(selections, "Get", conversationA))!;
            Assert.That(afterRemove.Length, Is.EqualTo(1));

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
    public void AppendSkills_InjectsSelectedSkillBody_ForItsConversation()
    {
        var host = ModTestHost.Current;
        var directory = Path.Combine(Path.GetTempPath(), "slashctx-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var selections = CreateSelections(
                host.Services.GetRequiredService<ISkillManager>(),
                host.Services.GetRequiredService<IChatPluginManager>(),
                directory);
            var catalog = (System.Collections.IEnumerable)Invoke(selections, "GetEntries");
            var skill = catalog.Cast<object>().FirstOrDefault(entry =>
                !(bool)entry.GetType().GetProperty("IsMcp")!.GetValue(entry)!);
            if (skill == null)
            {
                Assert.Ignore("The headless test host exposes no enabled skills.");
            }

            var data = Activator.CreateInstance(typeof(ChatData))!;
            var root = Activator.CreateInstance(typeof(RootChatContext), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: [data, null], culture: null)!;
            var context = (ChatContext)root;
            var conversationId = context.Root.Data.Metadata.Id;

            Assert.That(Invoke(selections, "AppendSkills", context, "BASE"), Is.EqualTo("BASE"),
                "Without selections the system prompt must stay unchanged.");

            Invoke(selections, "Add", conversationId, skill);
            var prompt = (string)Invoke(selections, "AppendSkills", context, "BASE");
            var skillName = (string)skill.GetType().GetProperty("Name")!.GetValue(skill)!;
            Assert.That(prompt, Does.StartWith("BASE"));
            Assert.That(prompt, Does.Contain("User-selected skill"));
            Assert.That(prompt, Does.Contain(skillName));
            Assert.That(prompt, Does.Contain("Skill file:"));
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
    public void ConversationToolRules_AllowOnlySelectedMcpPlugins()
    {
        var rulesType = ModAssembly.GetType("SlashContext.SlashContextMod+ConversationToolRules", throwOnError: true)!;
        var rules = (IToolRulesets)Activator.CreateInstance(rulesType, AnyInstance, binder: null,
            args: [null, new HashSet<string>(StringComparer.Ordinal) { "mcp.selected" }], culture: null)!;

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
            window.Show();
            await host.DrainUIAsync();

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
            // The picker floats in the window overlay layer, so the chips live in the composer slot view.
            var tags = window.GetVisualDescendants()
                .OfType<WrapPanel>()
                .FirstOrDefault(panel => panel.GetVisualParent() is StackPanel slot &&
                                         slot.Children.OfType<TextBlock>().Any());
            Assert.That(tags, Is.Not.Null, "The composer slot must host the selected-item chips.");
            Assert.That(tags!.Children, Is.Empty);

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False, "Escape must close the picker.");
            Assert.That(window.IsVisible, Is.True, "Escape must not close or hide the chat window.");

            editor.Text = "/x";
            editor.CaretOffset = 2;
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True, "Editing the query after dismissal must reopen the picker.");

            // A query without matches shrinks the picker, which must then fit above the composer.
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

            // Arrow-key movement must surface the accent palette on the highlighted row.
            Assert.That(picker.TryFindResource("PrimaryColor10", out var accentSurfaceResource), Is.True,
                "The host theme must expose the accent surface colour used for selection feedback.");
            var accentSurface = ResourceColor(accentSurfaceResource);
            var entryRows = picker.GetVisualDescendants().OfType<Border>()
                .Where(border => border.Tag != null).ToArray();
            Assert.That(BrushColor(entryRows[0].Background), Is.EqualTo(accentSurface),
                "The highlighted row must use the accent-tinted surface.");
            Assert.That(entryRows[0].BorderThickness, Is.EqualTo(default(Thickness)),
                "Rows must be highlighted with colour only, without an outline.");
            if (entryRows.Length > 1)
            {
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
                await host.DrainUIAsync();
                Assert.That(BrushColor(entryRows[1].Background), Is.EqualTo(accentSurface),
                    "Pressing Down must move the accent-tinted surface to the next row.");
                Assert.That(BrushColor(entryRows[1].BorderBrush), Is.EqualTo(default(Color)),
                    "The highlighted row must stay outline-free.");
                Assert.That(BrushColor(entryRows[0].Background), Is.Not.EqualTo(accentSurface),
                    "The previously highlighted row must drop the accent-tinted surface.");
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
                await host.DrainUIAsync();
                Assert.That(BrushColor(entryRows[0].Background), Is.EqualTo(accentSurface),
                    "Pressing Up must restore the accent-tinted surface on the first row.");
            }

            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False, "Enter must choose the highlighted entry and close the picker.");
            Assert.That(editor.Text ?? string.Empty, Is.EqualTo(string.Empty), "Choosing removes the slash query text.");
            Assert.That(tags.Children.Count, Is.EqualTo(1), "A selected chip must appear in the composer.");
            Assert.That(window.ViewModel.ChatInputAreaText ?? string.Empty, Is.Empty,
                "Enter in the picker must not submit the chat message.");
        }
        finally
        {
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
            window.Show();
            await host.DrainUIAsync();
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
            window.Close();
            await host.DrainUIAsync();
        }
    }

    [EverywhereModTest]
    public async Task ChatWindow_Picker_Icons_FollowCategoryAndRecentRows()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        try
        {
            window.Show();
            await host.DrainUIAsync();
            var picker = window.GetVisualDescendants().OfType<Control>()
                .First(control => control.GetType().FullName == "SlashContext.PickerPanel");
            var input = window.GetVisualDescendants().OfType<ChatInputArea>().First();
            var editor = input.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
            var tabs = picker.GetVisualDescendants().OfType<ListBox>().First();
            var tags = window.GetVisualDescendants().OfType<WrapPanel>().First(panel =>
                panel.GetVisualParent() is StackPanel slot && slot.Children.OfType<TextBlock>().Any());
            editor.Text = "/";
            editor.CaretOffset = 1;
            editor.TextArea.Focus();
            editor.Focus();
            await host.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True);

            tabs.SelectedIndex = 1;
            await host.DrainUIAsync();
            var skillRows = picker.GetVisualDescendants().OfType<Border>().Where(border => border.Tag != null).ToArray();
            if (skillRows.Length == 0)
            {
                Assert.Ignore("The headless test host exposes no skills to choose.");
            }
            Assert.That(skillRows.All(row => !row.GetVisualDescendants().OfType<TablerIcon>().Any()), Is.True,
                "Skill rows must not repeat an icon that the category tab already shows.");

            tabs.SelectedIndex = 2;
            await host.DrainUIAsync();
            var mcpRows = picker.GetVisualDescendants().OfType<Border>().Where(border => border.Tag != null).ToArray();
            Assert.That(mcpRows.All(row => !row.GetVisualDescendants().OfType<TablerIcon>().Any()), Is.True,
                "MCP rows must not repeat an icon that the category tab already shows.");

            tabs.SelectedIndex = 1;
            await host.DrainUIAsync();
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await host.DrainUIAsync();
            Assert.That(tags.GetVisualDescendants().OfType<TablerIcon>().Any(icon => icon.Kind == TablerIconKind.Bulb), Is.True,
                "A selected skill chip must use the Bulb icon.");

            editor.Text = "/";
            editor.CaretOffset = 1;
            await host.DrainUIAsync();
            tabs.SelectedIndex = 0;
            await host.DrainUIAsync();
            var recentRows = picker.GetVisualDescendants().OfType<Border>().Where(border => border.Tag != null).ToArray();
            Assert.That(recentRows, Is.Not.Empty, "The chosen skill must appear in the recent list.");
            var recentIcons = recentRows[0].GetVisualDescendants().OfType<TablerIcon>().ToArray();
            Assert.That(recentIcons.Select(icon => icon.Kind), Is.EqualTo(new[] { TablerIconKind.Bulb }),
                "Recent rows mix both kinds, so each row must show its own Bulb or Plug icon.");
            Assert.That(picker.GetVisualDescendants().OfType<TablerIcon>().Any(icon => icon.Kind == TablerIconKind.Hammer),
                Is.False, "The old Hammer icon must no longer be used.");

            editor.Text = string.Empty;
            editor.CaretOffset = 0;
            await host.DrainUIAsync();
        }
        finally
        {
            window.Close();
            await host.DrainUIAsync();
        }
    }

    [EverywhereModTest]
    public async Task ChatWindow_Slash_PickerRecoversAfterHostRebuildsComposer()
    {
        var diagHost = ModTestHost.Current;
        var diagWindow = diagHost.Services.GetRequiredService<ChatWindow>();
        diagWindow.Show();
        await diagHost.DrainUIAsync();
        try
        {
            var picker = diagWindow.GetVisualDescendants().OfType<Control>()
                .First(control => control.GetType().FullName == "SlashContext.PickerPanel");
            var input = diagWindow.GetVisualDescendants().OfType<ChatInputArea>().First();
            var editor = input.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
            var tags = diagWindow.GetVisualDescendants().OfType<WrapPanel>().First(panel =>
                panel.GetVisualParent() is StackPanel slot && slot.Children.OfType<TextBlock>().Any());
            var view = (StackPanel)tags.GetVisualParent()!;
            // The host wraps the contribution view in a Border before inserting it into the slot panel.
            var container = (Control)view.GetVisualParent()!;
            var contributionSlot = (Panel)container.GetVisualParent()!;
            var overlay = (Panel)picker.GetVisualParent()!;

            // The host may drop and re-add the contribution view when it reconciles the composer slot.
            contributionSlot.Children.Remove(container);
            await diagHost.DrainUIAsync();
            contributionSlot.Children.Add(container);
            await diagHost.DrainUIAsync();

            // Anything else touching the overlay layer may evict the floating picker.
            overlay.Children.Remove(picker);
            await diagHost.DrainUIAsync();

            editor.Text = "/";
            editor.CaretOffset = 1;
            editor.TextArea.Focus();
            editor.Focus();
            await diagHost.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.True,
                "The picker must recover after the host rebuilds the composer or the overlay layer.");
            Assert.That(picker.GetVisualParent(), Is.SameAs(overlay),
                "The recovered picker must live in the live overlay layer again.");

            // The chat window and its composer are host singletons, so leave the composer clean.
            editor.Text = string.Empty;
            editor.CaretOffset = 0;
            await diagHost.DrainUIAsync();
            Assert.That(picker.IsVisible, Is.False);
        }
        finally
        {
            diagWindow.Close();
            await diagHost.DrainUIAsync();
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
