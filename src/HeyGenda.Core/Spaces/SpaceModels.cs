using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeyGenda.Core.Cloud;

namespace HeyGenda.Core.Spaces;

/// <summary>
/// One enabled Todelora Space (BL-091, backend ADR 0010; cloud space-configs-v1): a dashboard over the one task engine,
/// not the tenant "space" records live in. A task is in the Space exactly when it has a live tag link to <see cref="TagId"/>.
/// Predefined Spaces have the derived id "sp_" + template, so two devices enabling the same Space offline converge.
/// </summary>
public sealed class SpaceConfig
{
    public string Id { get; set; } = "";
    public string Template { get; set; } = "";
    /// <summary>Set by the cloud from the template: free, or private for a Private Space (BL-094; premium is reserved).</summary>
    public string? Kind { get; set; }
    /// <summary>Optional display name; null shows the template's name.</summary>
    public string? Name { get; set; }
    public string TagId { get; set; } = "";
    public List<SpaceCategory> Categories { get; set; } = [];
    public string State { get; set; } = SpaceRules.Active;
    public bool Pinned { get; set; }
    public double Position { get; set; }
    public bool ShowProgress { get; set; }
    public string? OnboardingCompletedUtc { get; set; }
    public string CreatedUtc { get; set; } = "";
    public string ModifiedUtc { get; set; } = "";

    /// <summary>Fields of a later contract version: kept and sent back unchanged, never dropped by a patch.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public bool IsActive => State == SpaceRules.Active;

    public SpaceConfig Clone()
    {
        var copy = (SpaceConfig)MemberwiseClone();
        copy.Categories = Categories.Select(c => new SpaceCategory { Key = c.Key, TagId = c.TagId }).ToList();
        copy.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return copy;
    }
}

public sealed class SpaceCategory
{
    public string Key { get; set; } = "";
    public string TagId { get; set; } = "";
}

/// <summary>My Year plans and reflections: a year, optionally a quarter or a month (not both).</summary>
public sealed class SpacePeriod
{
    public int Year { get; set; }
    public int? Quarter { get; set; }
    public int? Month { get; set; }

    public SpacePeriod Clone() => (SpacePeriod)MemberwiseClone();
}

public sealed class SpaceSource
{
    public string Kind { get; set; } = "manual";
    public string? Ref { get; set; }
}

/// <summary>
/// Typed non-task information of a Space (cloud space-items-v1): goal, milestone, routine, metric, measurement or
/// reflection. Items link canonical tasks by id and are never completable copies of tasks; progress comes from the
/// linked tasks. Ids of tasks this PC does not have (deleted since) are skipped, never shown.
/// </summary>
public sealed class SpaceItem
{
    public string Id { get; set; } = "";
    public string SpaceId { get; set; } = "";
    public string ItemType { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public string? ParentId { get; set; }
    public List<string> TaskIds { get; set; } = [];
    public string? CategoryKey { get; set; }
    public SpacePeriod? Period { get; set; }
    public string? Date { get; set; }
    public string? AchievedUtc { get; set; }
    public string? Unit { get; set; }
    public double? Target { get; set; }
    public double? Value { get; set; }
    public bool TrackConsistency { get; set; }
    public string? CarriedFromId { get; set; }
    public SpaceSource? Source { get; set; }
    public string CreatedUtc { get; set; } = "";
    public string ModifiedUtc { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public SpaceItem Clone()
    {
        var copy = (SpaceItem)MemberwiseClone();
        copy.TaskIds = [.. TaskIds];
        copy.Period = Period?.Clone();
        copy.Source = Source is null ? null : new SpaceSource { Kind = Source.Kind, Ref = Source.Ref };
        copy.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return copy;
    }
}

/// <summary>A predefined Space as the cloud describes it (contract/fixtures/space-templates-v1.json).</summary>
public sealed class SpaceTemplate
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "free";
    public List<string> Categories { get; set; } = [];
    public List<string> ItemTypes { get; set; } = [];
    /// <summary>My Life: no productivity pressure, so no overdue counters.</summary>
    public bool PressureFree { get; set; }
    /// <summary>Health and every Private Space: stays out of analytics, notification previews and suggestions.</summary>
    public bool Sensitive { get; set; }

    public bool Allows(string itemType) => ItemTypes.Contains(itemType);
}

public sealed class SpaceSnapshot
{
    public List<SpaceConfig> Configs { get; } = [];
    public List<SpaceItem> Items { get; } = [];
}

/// <summary>
/// One local change to Spaces. Upserts and deletes are queued for Cloud Sync when it records; <see cref="DropItems"/> are
/// removed on this PC only (the cloud removes them itself: the items of a deleted Space, the children of a deleted goal).
/// </summary>
public sealed class SpaceChangeSet
{
    public List<SpaceConfig> UpsertConfigs { get; } = [];
    public List<string> DeleteConfigs { get; } = [];
    public List<SpaceItem> UpsertItems { get; } = [];
    public List<string> DeleteItems { get; } = [];
    public List<string> DropItems { get; } = [];

    public bool IsEmpty => UpsertConfigs.Count == 0 && DeleteConfigs.Count == 0 && UpsertItems.Count == 0 && DeleteItems.Count == 0 && DropItems.Count == 0;
}

/// <summary>Persistence of Spaces (implemented by SqliteTaskStore in todo.db, next to tags and the Cloud Sync outbox).</summary>
public interface ISpaceStore
{
    Task<SpaceSnapshot> LoadSpacesAsync(CancellationToken cancellationToken);
    /// <summary>Writes the changes in one transaction; queued for Cloud Sync when recording.</summary>
    Task ApplySpacesAsync(SpaceChangeSet changes, CancellationToken cancellationToken);
    /// <summary>Writes changes from the cloud and their versions in one transaction, without queueing them.</summary>
    Task ApplyRemoteSpacesAsync(SpaceChangeSet changes, IReadOnlyCollection<SyncVersion> versions, CancellationToken cancellationToken);
}

public sealed class SpaceException(string message) : Exception(message);

/// <summary>The rules shared with the cloud (space-configs-v1, space-items-v1) and the other apps.</summary>
public static class SpaceRules
{
    public const string Active = "active";
    public const string Archived = "archived";

    public const string Free = "free";
    /// <summary>A Private Space (BL-094, backend ADR 0011): provisioned by an operator assignment and claimed; never created here.</summary>
    public const string Private = "private";
    public const string PrivateIdPrefix = "spp_";

    public const string Goal = "goal";
    public const string Milestone = "milestone";
    public const string Routine = "routine";
    public const string Metric = "metric";
    public const string Measurement = "measurement";
    public const string Reflection = "reflection";

    public const int MaxConfigs = 50;
    public const int MaxItems = 20_000;
    public const int MaxTaskIds = 50;
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 10_000;

    /// <summary>The derived id of a predefined Space: 'sp_' + template.</summary>
    public static string ConfigId(string template) => "sp_" + template;

    private static IReadOnlyList<SpaceTemplate>? _templates;

    /// <summary>
    /// The six free Spaces, bundled (the cloud's space-templates-v1 fixture, copied unchanged), so Spaces work offline
    /// and without an account. Premium candidates are not listed.
    /// </summary>
    public static IReadOnlyList<SpaceTemplate> Templates => _templates ??= LoadTemplates();

    public static SpaceTemplate? Template(string id) => Templates.FirstOrDefault(t => t.Id == id);

    /// <summary>
    /// The approved private templates this version knows (backend tasks.PrivateSpaceTemplates; not in the public
    /// catalogue, never offered for enabling). Private Spaces are owner-only, so they are sensitive like Health.
    /// </summary>
    public static IReadOnlyList<SpaceTemplate> PrivateTemplates { get; } =
    [
        new SpaceTemplate
        {
            Id = "todelora", Kind = Private, Sensitive = true,
            Categories = ["product_development", "production_readiness", "marketing_research", "commercial_readiness", "security_infrastructure"],
            ItemTypes = [Goal, Milestone, Metric, Measurement, Reflection],
        },
    ];

    /// <summary>A Private Space configuration: kind private, or the provisioned id (spp_ + 32 hex) if a record lacks the kind.</summary>
    public static bool IsPrivate(SpaceConfig config) =>
        config.Kind == Private || config.Id.StartsWith(PrivateIdPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The template of a configuration: a private template for a Private Space, a free one otherwise (a free record never
    /// borrows a private template and the other way round). Null when this version does not know it.
    /// </summary>
    public static SpaceTemplate? TemplateFor(SpaceConfig config) => IsPrivate(config)
        ? PrivateTemplates.FirstOrDefault(t => t.Id == config.Template)
        : Template(config.Template);

    /// <summary>Kept out of analytics, notification previews and suggestions: Health and every Private Space (known or not).</summary>
    public static bool IsSensitive(SpaceConfig config) => IsPrivate(config) || TemplateFor(config)?.Sensitive == true;

    private static List<SpaceTemplate> LoadTemplates()
    {
        using var stream = typeof(SpaceRules).Assembly.GetManifestResourceStream("HeyGenda.Core.Spaces.space-templates-v1.json")
            ?? throw new InvalidOperationException("The bundled Space templates are missing.");
        using var doc = JsonDocument.Parse(stream);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return doc.RootElement.GetProperty("templates").EnumerateArray()
            .Select(e => e.Deserialize<SpaceTemplate>(options)!)
            .Where(t => t.Kind == "free")
            .ToList();
    }

    /// <summary>The template's display name (shown when the configuration has no name of its own).</summary>
    public static string TemplateName(string template) => template switch
    {
        "my_life" => "My Life",
        "goals" => "Goals",
        "home" => "Home",
        "health" => "Health",
        "family" => "Family",
        "my_year" => "My Year",
        "todelora" => "Todelora",
        _ => Humanize(template),
    };

    /// <summary>The first-open poster's one or two short lines (01-product/SPACES_CATALOGUE.md).</summary>
    public static string Poster(string template) => template switch
    {
        "my_life" => "Be a little selfish. Make time for what makes you happy.",
        "goals" => "Dream it. Take the next step.",
        "home" => "Make home feel like home.",
        "health" => "Make room for wellbeing.",
        "family" => "More time together. Less to remember.",
        "my_year" => "Make this year yours. Live what you plan.",
        "todelora" => "Your private Space. Only you can see it.",
        _ => "",
    };

    /// <summary>What the dashboard is for, in one line (shown on the catalogue and the poster).</summary>
    public static string Description(string template) => template switch
    {
        "my_life" => "Wishes, experiences, hobbies and rest. No pressure and no overdue counts.",
        "goals" => "Your ambitions, their milestones and the next step for each.",
        "home" => "Recurring chores, upcoming maintenance, repairs and bills.",
        "health" => "Appointments, preventive checks and routines. Kept private: no previews, no suggestions.",
        "family" => "Shared chores, children, shopping and celebrations.",
        "my_year" => "Twelve months of plans, wishes, important dates and reflections.",
        "todelora" => "Private to you: the work of Todelora by workstream. Not shared, no previews, no suggestions.",
        _ => "",
    };

    public static string CategoryName(string key) => key switch
    {
        "home_finance" => "Home and finance",
        "preventive_checks" => "Preventive checks",
        "shared_chores" => "Shared chores",
        "personal_wishes" => "Personal wishes",
        "security_infrastructure" => "Security and infrastructure",
        _ when key.StartsWith("custom_", StringComparison.Ordinal) => Humanize(key["custom_".Length..]),
        _ => Humanize(key),
    };

    public static string ItemTypeName(string itemType) => itemType switch
    {
        Goal => "Goal",
        Milestone => "Milestone",
        Routine => "Routine",
        Metric => "Metric",
        Measurement => "Measurement",
        Reflection => "Reflection",
        _ => Humanize(itemType),
    };

    private static string Humanize(string key)
    {
        var text = key.Replace('_', ' ').Trim();
        return text.Length == 0 ? key : char.ToUpperInvariant(text[0]) + text[1..];
    }

    public static string DisplayName(SpaceConfig config) => string.IsNullOrWhiteSpace(config.Name) ? TemplateName(config.Template) : config.Name!;

    /// <summary>Whether this version knows the template (a later release's Space stays readable, synced and deletable).</summary>
    public static bool IsKnown(SpaceConfig config) => TemplateFor(config) is not null;
}
