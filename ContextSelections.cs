using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Chat.Plugins;
using Everywhere.Skills;

namespace SlashContext;

internal sealed class ContextSelections
{
    private readonly ISkillManager _skills;
    private readonly IChatPluginManager _plugins;
    private readonly string _recentPath;
    private readonly List<string> _recent;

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
            result.Add(new ContextEntry("skill:" + skill.Id, skill.Name, skill.Description ?? string.Empty, false));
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

    public void Remember(ContextEntry entry)
    {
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
