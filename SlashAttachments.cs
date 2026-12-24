using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Skills;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace SlashContext;

internal sealed record SkillAttachmentPayload(
    string SkillId,
    string Name,
    string? FilePath = null,
    string? ResolvedBody = null);

internal sealed record McpAttachmentPayload(string PluginKey, string Name);

[JsonSerializable(typeof(SkillAttachmentPayload))]
[JsonSerializable(typeof(McpAttachmentPayload))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SlashAttachmentJsonContext : JsonSerializerContext;

internal static class SlashAttachmentIds
{
    public const string SkillLocalTypeId = "skill";
    public const string McpLocalTypeId = "mcp";

    public static string SkillTypeId(IModAttachmentRegistry registry, IModContext context) =>
        registry.GetTypeId(context, SkillLocalTypeId);

    public static string McpTypeId(IModAttachmentRegistry registry, IModContext context) =>
        registry.GetTypeId(context, McpLocalTypeId);
}

internal sealed class SkillAttachmentHandler : ModAttachmentHandler<SkillAttachmentPayload>
{
    private readonly ISkillManager _skills;

    public SkillAttachmentHandler(ISkillManager skills)
    {
        _skills = skills;
    }

    public override string LocalTypeId => SlashAttachmentIds.SkillLocalTypeId;

    protected override JsonSerializerOptions SerializerOptions => SlashAttachmentJsonContext.Default.Options;

    protected override ValueTask PrepareAsync(
        ModAttachment attachment,
        SkillAttachmentPayload payload,
        ModAttachmentPrepareContext context,
        CancellationToken cancellationToken)
    {
        var skill = FindSkill(payload.SkillId);
        if (skill == null)
        {
            var missing = $"The selected skill '{payload.Name}' is unavailable.";
            UpdatePayload(context, payload with { ResolvedBody = missing, FilePath = payload.FilePath });
            context.SetFallbackPrompt(missing);
            return ValueTask.CompletedTask;
        }

        var body = BuildSkillPrompt(skill);
        UpdatePayload(context, payload with
        {
            Name = skill.Name,
            FilePath = skill.FilePath,
            ResolvedBody = body
        });
        context.SetFallbackPrompt(body);
        return ValueTask.CompletedTask;
    }

    protected override void BuildModelContent(
        ModAttachment attachment,
        SkillAttachmentPayload payload,
        IList<MEAI.AIContent> contents)
    {
        var body = payload.ResolvedBody;
        if (string.IsNullOrWhiteSpace(body))
        {
            body = attachment.FallbackPrompt;
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        contents.Add(new MEAI.TextContent(body));
    }

    protected override string GetSummaryText(ModAttachment attachment, SkillAttachmentPayload payload) =>
        "Skill: " + payload.Name;

    internal SkillDescriptor? FindSkill(string skillId) =>
        _skills.SourceGroups.SelectMany(group => group.Skills)
            .FirstOrDefault(skill => skill.Id == skillId && skill.IsValid && skill.IsEnabled);

    internal static string BuildSkillPrompt(SkillDescriptor skill)
    {
        var directory = Path.GetDirectoryName(skill.FilePath);
        return
            $"## User-selected skill — {skill.Name}\n" +
            $"Skill file: {skill.FilePath}\n" +
            $"Resolve relative references from: {directory}\n" +
            skill.MarkdownBody;
    }
}

internal sealed class McpAttachmentHandler : ModAttachmentHandler<McpAttachmentPayload>
{
    public override string LocalTypeId => SlashAttachmentIds.McpLocalTypeId;

    protected override JsonSerializerOptions SerializerOptions => SlashAttachmentJsonContext.Default.Options;

    protected override void BuildModelContent(
        ModAttachment attachment,
        McpAttachmentPayload payload,
        IList<MEAI.AIContent> contents)
    {
        contents.Add(new MEAI.TextContent(
            $"The user selected MCP server '{payload.Name}' ({payload.PluginKey}) for this conversation."));
    }

    protected override string GetSummaryText(ModAttachment attachment, McpAttachmentPayload payload) =>
        "MCP: " + payload.Name;
}

internal sealed class SlashAttachmentFactory
{
    private readonly IModContext _context;
    private readonly SkillAttachmentHandler _skills;
    private readonly McpAttachmentHandler _mcp;

    public SlashAttachmentFactory(IModContext context, SkillAttachmentHandler skills, McpAttachmentHandler mcp)
    {
        _context = context;
        _skills = skills;
        _mcp = mcp;
    }

    public SkillAttachmentHandler Skills => _skills;
    public McpAttachmentHandler Mcp => _mcp;

    public ModAttachment Create(ContextEntry entry)
    {
        if (entry.IsMcp)
        {
            return _mcp.Create(
                _context,
                new DirectLocaleKey(entry.Name),
                TablerIconKind.Plug,
                new McpAttachmentPayload(entry.Id, entry.Name),
                fallbackPrompt: $"Use MCP server {entry.Name}.",
                deduplicationKey: entry.Id);
        }

        var skillId = entry.Id.StartsWith("skill:", StringComparison.Ordinal) ? entry.Id["skill:".Length..] : entry.Id;
        var skill = _skills.FindSkill(skillId);
        var fallback = skill == null
            ? $"Use skill {entry.Name}."
            : SkillAttachmentHandler.BuildSkillPrompt(skill);
        return _skills.Create(
            _context,
            new DirectLocaleKey(entry.Name),
            TablerIconKind.Bulb,
            new SkillAttachmentPayload(skillId, entry.Name, skill?.FilePath, skill == null ? null : fallback),
            fallbackPrompt: fallback,
            deduplicationKey: entry.Id);
    }

    public ModAttachment? Recreate(ModAttachment attachment)
    {
        if (_skills.TryReadPayload(attachment, out var skillPayload) && skillPayload != null)
        {
            return _skills.Create(
                _context,
                new DirectLocaleKey(skillPayload.Name),
                TablerIconKind.Bulb,
                skillPayload,
                fallbackPrompt: attachment.FallbackPrompt,
                deduplicationKey: attachment.DeduplicationKey ?? ("skill:" + skillPayload.SkillId));
        }

        if (_mcp.TryReadPayload(attachment, out var mcpPayload) && mcpPayload != null)
        {
            return _mcp.Create(
                _context,
                new DirectLocaleKey(mcpPayload.Name),
                TablerIconKind.Plug,
                mcpPayload,
                fallbackPrompt: attachment.FallbackPrompt,
                deduplicationKey: attachment.DeduplicationKey ?? mcpPayload.PluginKey);
        }

        return null;
    }
}

internal sealed class SelectedMcpRulesets(HashSet<string> allowed) : IToolRulesets
{
    public bool? GetPluginRule(IChatPluginKey plugin) =>
        plugin.Key.StartsWith("mcp.", StringComparison.Ordinal) ? allowed.Contains(plugin.Key) : null;

    public bool? GetFunctionRule(IChatPluginKey plugin, ChatFunction function) => null;
}

internal static class SlashAttachmentQueries
{
    public static HashSet<string> CollectMcpPluginKeys(
        ChatToolRulesetContext context,
        string mcpTypeId,
        McpAttachmentHandler handler)
    {
        return CollectFromMessage(context.UserMessage, mcpTypeId, handler);
    }

    private static HashSet<string> CollectFromMessage(
        UserChatMessage? message,
        string mcpTypeId,
        McpAttachmentHandler handler)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (message == null)
        {
            return selected;
        }

        foreach (var attachment in message.Attachments.OfType<ModAttachment>())
        {
            if (!string.Equals(attachment.TypeId, mcpTypeId, StringComparison.Ordinal))
            {
                continue;
            }

            if (handler.TryReadPayload(attachment, out var payload) && payload != null &&
                !string.IsNullOrWhiteSpace(payload.PluginKey))
            {
                selected.Add(payload.PluginKey);
            }
            else if (!string.IsNullOrWhiteSpace(attachment.DeduplicationKey))
            {
                selected.Add(attachment.DeduplicationKey);
            }
        }

        return selected;
    }
}
