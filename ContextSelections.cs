using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Skills;

namespace SlashContext;

internal sealed record ConversationSelection(ContextEntry[] Entries, bool HasMcpSelection);

internal sealed class ContextSelections
{
    private readonly ISkillManager _skills;
    private readonly IChatPluginManager _plugins;
    private readonly string _recentPath;
    private readonly List<string> _recent;
    private readonly ConcurrentDictionary<Guid, ConversationSelection> _conversations = new();
    private readonly ConcurrentDictionary<string, SkillDescriptor> _skillCatalog = new();

    public ContextSelections(ISkillManager skills, IChatPluginManager plugins, string dataDirectory)
    {
        _skills = skills;
        _plugins = plugins;
        _recentPath = Path.Combine(dataDirectory, "recent.json");
        _recent = ReadRecent();
    }

    public IReadOnlyList<string> RecentIds => _recent;

    public IReadOnlyList<ContextEntry> GetEntries()
    {
        var result = new List<ContextEntry>();
        foreach (var skill in _skills.SourceGroups.SelectMany(group => group.Skills)
                     .Where(skill => skill.IsValid && skill.IsEnabled))
        {
            var id = "skill:" + skill.Id;
            _skillCatalog[id] = skill;
            result.Add(new ContextEntry(id, skill.Name, skill.Description ?? string.Empty, false));
        }
        foreach (var plugin in _plugins.McpPlugins)
        {
            var configuration = plugin.TransportConfiguration;
            if (configuration == null || !configuration.Validate())
            {
                continue;
            }
            result.Add(new ContextEntry(plugin.Key, configuration.Name, configuration.Description ?? string.Empty, true));
        }
        return result.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public ConversationSelection Get(Guid id)
    {
        return _conversations.TryGetValue(id, out var selection)
            ? selection
            : new ConversationSelection([], false);
    }

    public void Add(Guid conversationId, ContextEntry entry)
    {
        var current = Get(conversationId);
        if (!current.Entries.Any(item => item.Id == entry.Id))
        {
            _conversations[conversationId] = new ConversationSelection(
                [.. current.Entries, entry], current.HasMcpSelection || entry.IsMcp);
        }
        _recent.Remove(entry.Id);
        _recent.Insert(0, entry.Id);
        if (_recent.Count > 30)
        {
            _recent.RemoveRange(30, _recent.Count - 30);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_recentPath) ?? ".");
        var temporaryPath = _recentPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_recent, RecentJsonContext.Default.ListString));
        File.Move(temporaryPath, _recentPath, true);
    }

    public void Remove(Guid conversationId, string id)
    {
        var current = Get(conversationId);
        _conversations[conversationId] = current with
        {
            Entries = current.Entries.Where(entry => entry.Id != id).ToArray()
        };
    }

    public string AppendSkills(ChatContext? context, string systemPrompt)
    {
        if (context == null)
        {
            return systemPrompt;
        }
        var entries = Get(context.Root.Data.Metadata.Id).Entries;
        var builder = new StringBuilder();
        foreach (var entry in entries.Where(entry => !entry.IsMcp))
        {
            if (!_skillCatalog.TryGetValue(entry.Id, out var skill) || !skill.IsEnabled)
            {
                continue;
            }
            builder.AppendLine();
            builder.AppendLine($"## User-selected skill — {skill.Name}");
            builder.AppendLine($"Skill file: {skill.FilePath}");
            builder.AppendLine($"Resolve relative references from: {Path.GetDirectoryName(skill.FilePath)}");
            builder.AppendLine(skill.MarkdownBody);
        }
        if (builder.Length == 0)
        {
            return systemPrompt;
        }
        return systemPrompt + "\n\nThe user explicitly selected the following skills for this conversation. Apply their instructions to the current task.\n" + builder;
    }

    private List<string> ReadRecent()
    {
        try
        {
            return File.Exists(_recentPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_recentPath), RecentJsonContext.Default.ListString) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(exception, "Unable to read Slash Context recent items");
            return [];
        }
    }
}

[JsonSerializable(typeof(List<string>))]
internal partial class RecentJsonContext : JsonSerializerContext;