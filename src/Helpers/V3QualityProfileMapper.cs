using System.Text.Json;
using Sportarr.Api.Models;

namespace Sportarr.Api.Helpers;

/// <summary>
/// Translates quality profiles between the stored model and the v3 API shape.
/// The v3 API lists qualities lowest first. The stored model lists them highest first.
/// </summary>
public static class V3QualityProfileMapper
{
    private const int FirstGroupId = 1000;
    private const int FirstFallbackQualityId = 2000;

    private sealed class WireItem
    {
        public int Id { get; set; }
        // The id the client sent. It can differ from ours when the name decides.
        public int? SentId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool Allowed { get; set; }
        public List<WireItem> Children { get; set; } = new();
        public bool IsGroup => Children.Count > 0;
    }

    public static Dictionary<string, object?> ToV3(
        QualityProfile profile,
        IReadOnlyCollection<QualityDefinition> definitions,
        IReadOnlyCollection<CustomFormat> formats)
    {
        var (items, cutoff) = ToWire(profile, definitions);
        var scores = new Dictionary<int, int>();
        foreach (var item in profile.FormatItems)
        {
            scores[item.FormatId] = item.Score;
        }

        return new Dictionary<string, object?>
        {
            ["id"] = profile.Id,
            ["name"] = profile.Name,
            ["upgradeAllowed"] = profile.UpgradesAllowed,
            ["cutoff"] = cutoff,
            ["items"] = items.Select(ToV3Item).ToList(),
            ["minFormatScore"] = profile.MinFormatScore ?? 0,
            ["cutoffFormatScore"] = profile.CutoffFormatScore ?? 0,
            ["minUpgradeFormatScore"] = Math.Max(1, profile.FormatScoreIncrement),
            ["formatItems"] = formats
                .Select(f => new { format = f.Id, name = f.Name, score = scores.GetValueOrDefault(f.Id) })
                .OrderByDescending(f => f.score)
                .ThenBy(f => f.name, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    /// <summary>
    /// Builds the blank profile that clients use as a starting point.
    /// </summary>
    public static QualityProfile CreateBlank(IEnumerable<QualityDefinition> definitions) => new()
    {
        Name = string.Empty,
        Items = definitions
            // The seeded rows go from worst to best. The quality number is not a rank.
            .OrderByDescending(d => d.Id)
            .Select(d => new QualityItem { Name = d.Title, Quality = d.Quality, Allowed = false })
            .ToList()
    };

    /// <summary>
    /// Applies a v3 request body to a profile. Fields that the body omits keep their stored value.
    /// Returns an error message, or null when the body is valid.
    /// Throws JsonException when a field has the wrong JSON type.
    /// </summary>
    public static string? Apply(
        JsonElement root,
        QualityProfile profile,
        bool isNew,
        IReadOnlyCollection<QualityDefinition> definitions,
        IReadOnlySet<int> formatIds,
        out List<int> unknownFormatIds)
    {
        unknownFormatIds = new List<int>();
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The body must be an object.");
        }

        var name = ReadString(root, "name") ?? profile.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Quality profile name is required";
        }

        var hasItems = TryGetArray(root, "items", out var itemsElement);
        var cutoff = ReadInt(root, "cutoff");

        // A profile edit stops the ascending-import handling, so the stored order must change with it.
        if (hasItems || cutoff.HasValue || QualityProfileRanker.UsesAscendingImportedOrder(profile))
        {
            var (storedItems, storedCutoff) = ToWire(profile, definitions);
            var items = storedItems;
            if (hasItems)
            {
                items = itemsElement.EnumerateArray()
                    .Select(e => ParseItem(e, definitions, inheritedAllowed: false))
                    .OfType<WireItem>()
                    .ToList();

                if (itemsElement.GetArrayLength() == 0 ? !isNew : !items.Any(i => i.Allowed))
                {
                    return "At least one quality must be allowed";
                }
            }

            var error = StoreItems(profile, items, cutoff ?? storedCutoff);
            if (error != null)
            {
                return error;
            }
        }

        profile.Name = name;
        profile.UpgradesAllowed = ReadBool(root, "upgradeAllowed") ?? (!isNew && profile.UpgradesAllowed);
        profile.MinFormatScore = ReadInt(root, "minFormatScore") ?? profile.MinFormatScore;
        profile.CutoffFormatScore = ReadInt(root, "cutoffFormatScore") ?? profile.CutoffFormatScore;
        if (ReadInt(root, "minUpgradeFormatScore") is { } increment)
        {
            profile.FormatScoreIncrement = Math.Max(1, increment);
        }

        ApplyFormatItems(root, profile, isNew, formatIds, unknownFormatIds);
        return null;
    }

    private static void ApplyFormatItems(
        JsonElement root, QualityProfile profile, bool isNew, IReadOnlySet<int> formatIds, List<int> unknownFormatIds)
    {
        var hasFormats = TryGetArray(root, "formatItems", out var formatsElement);
        if (!hasFormats && !isNew)
        {
            return;
        }

        var merged = profile.FormatItems
            .Select(f => new ProfileFormatItem { Id = f.Id, FormatId = f.FormatId, Score = f.Score })
            .ToList();

        if (hasFormats)
        {
            foreach (var element in formatsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object || ReadInt(element, "format") is not { } formatId)
                {
                    continue;
                }

                if (!formatIds.Contains(formatId))
                {
                    unknownFormatIds.Add(formatId);
                    continue;
                }

                if (ReadInt(element, "score") is not { } score)
                {
                    continue;
                }

                var existing = merged.Where(f => f.FormatId == formatId).ToList();
                if (existing.Count == 0)
                {
                    merged.Add(new ProfileFormatItem { FormatId = formatId, Score = score });
                }

                foreach (var item in existing)
                {
                    item.Score = score;
                }
            }
        }

        if (isNew)
        {
            var listed = merged.Select(f => f.FormatId).ToHashSet();
            merged.AddRange(formatIds.Where(id => !listed.Contains(id))
                .Select(id => new ProfileFormatItem { FormatId = id, Score = 0 }));
        }

        profile.FormatItems = merged;
    }

    private static string? StoreItems(QualityProfile profile, List<WireItem> items, int cutoff)
    {
        WireItem? cutoffItem = null;
        if (cutoff != 0)
        {
            // Resolve the cutoff before a group can get a new id.
            cutoffItem = items.FirstOrDefault(i => i.SentId == cutoff)
                ?? items.FirstOrDefault(i => i.Children.Any(c => c.SentId == cutoff))
                ?? items.FirstOrDefault(i => i.Id == cutoff)
                ?? items.FirstOrDefault(i => i.Children.Any(c => c.Id == cutoff));
            if (cutoffItem == null)
            {
                return "Cutoff must be one of the qualities or groups in the profile";
            }
        }

        AssignGroupIds(items);

        profile.CutoffQuality = cutoffItem?.Id;
        profile.Items = items
            .Select(i => i.IsGroup
                ? new QualityItem
                {
                    Id = i.Id,
                    Name = i.Name,
                    Quality = 0,
                    Allowed = i.Allowed,
                    Items = i.Children.Select(ToStoredLeaf).Reverse().ToList()
                }
                : ToStoredLeaf(i))
            .Reverse()
            .ToList();
        return null;
    }

    private static QualityItem ToStoredLeaf(WireItem item) => new()
    {
        Name = item.Name,
        Quality = item.Id,
        Allowed = item.Allowed
    };

    private static (List<WireItem> Items, int Cutoff) ToWire(
        QualityProfile profile, IReadOnlyCollection<QualityDefinition> definitions)
    {
        // Keep the known ids free, so an unknown name cannot take one of them.
        var usedIds = profile.Items
            .SelectMany(i => i.IsGroup ? i.Items! : new List<QualityItem> { i })
            .Select(i => FindDefinition(i.Name, definitions)?.Quality)
            .OfType<int>()
            .ToHashSet();
        var nextFallbackId = FirstFallbackQualityId;

        WireItem ToLeaf(QualityItem item)
        {
            // Imported profiles store a position in Quality, so the name decides the id.
            var id = FindDefinition(item.Name, definitions)?.Quality;
            if (id == null)
            {
                id = item.Quality;
                while (usedIds.Contains(id.Value))
                {
                    id = nextFallbackId++;
                }
            }

            usedIds.Add(id.Value);
            return new WireItem { Id = id.Value, Name = item.Name, Allowed = item.Allowed };
        }

        var items = profile.Items.Select(item => item.IsGroup
            ? new WireItem
            {
                Id = item.Id ?? 0,
                Name = item.Name,
                Allowed = item.Allowed,
                Children = item.Items!.Select(ToLeaf).ToList()
            }
            : ToLeaf(item)).ToList();

        AssignGroupIds(items);

        var cutoff = 0;
        if (profile.CutoffQuality.HasValue)
        {
            var rank = QualityProfileRanker.GetCutoffRank(profile, profile.CutoffQuality.Value);
            if (rank > 0)
            {
                cutoff = items[items.Count - rank].Id;
            }
        }

        if (!QualityProfileRanker.UsesAscendingImportedOrder(profile))
        {
            items.Reverse();
            foreach (var item in items)
            {
                item.Children.Reverse();
            }
        }

        return (items, cutoff);
    }

    // A group id must not match a quality id, because the cutoff can hold either one.
    private static void AssignGroupIds(List<WireItem> items)
    {
        var used = items.Where(i => !i.IsGroup).Select(i => i.Id)
            .Concat(items.SelectMany(i => i.Children).Select(c => c.Id))
            .ToHashSet();

        var needsId = new List<WireItem>();
        foreach (var group in items.Where(i => i.IsGroup))
        {
            if (group.Id <= 0 || !used.Add(group.Id))
            {
                needsId.Add(group);
            }
        }

        var nextId = FirstGroupId;
        foreach (var group in needsId)
        {
            while (!used.Add(nextId))
            {
                nextId++;
            }

            group.Id = nextId;
        }
    }

    private static WireItem? ParseItem(
        JsonElement element, IReadOnlyCollection<QualityDefinition> definitions, bool inheritedAllowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("A quality item must be an object.");
        }

        var allowed = ReadBool(element, "allowed") ?? inheritedAllowed;

        if (element.TryGetProperty("quality", out var quality) && quality.ValueKind == JsonValueKind.Object)
        {
            var id = ReadInt(quality, "id");
            var name = ReadString(quality, "name");
            var definition = string.IsNullOrWhiteSpace(name)
                ? definitions.FirstOrDefault(d => d.Quality == id)
                : FindDefinition(name, definitions);

            return new WireItem
            {
                Id = definition?.Quality ?? id ?? 0,
                SentId = id,
                Name = string.IsNullOrWhiteSpace(name) ? definition?.Title ?? string.Empty : name,
                Allowed = allowed
            };
        }

        if (!TryGetArray(element, "items", out var children))
        {
            return null;
        }

        var group = new WireItem
        {
            Id = ReadInt(element, "id") ?? 0,
            Name = ReadString(element, "name") ?? string.Empty,
            Allowed = allowed,
            Children = children.EnumerateArray()
                .Select(c => ParseItem(c, definitions, allowed))
                .OfType<WireItem>()
                .Where(c => !c.IsGroup)
                .ToList()
        };

        return group.IsGroup ? group : null;
    }

    private static Dictionary<string, object?> ToV3Item(WireItem item)
    {
        if (!item.IsGroup)
        {
            return new Dictionary<string, object?>
            {
                ["quality"] = new { id = item.Id, name = item.Name, source = "unknown", resolution = 0 },
                ["items"] = Array.Empty<object>(),
                ["allowed"] = item.Allowed
            };
        }

        return new Dictionary<string, object?>
        {
            ["id"] = item.Id,
            ["name"] = item.Name,
            ["items"] = item.Children.Select(ToV3Item).ToList(),
            ["allowed"] = item.Allowed
        };
    }

    private static QualityDefinition? FindDefinition(string name, IEnumerable<QualityDefinition> definitions)
    {
        var normalized = Normalize(name);
        return definitions.FirstOrDefault(d => Normalize(d.Title) == normalized);
    }

    private static string Normalize(string name) =>
        name.ToLowerInvariant().Replace("-", string.Empty).Replace(" ", string.Empty);

    private static bool TryGetArray(JsonElement element, string property, out JsonElement value)
    {
        if (!element.TryGetProperty(property, out value) || value.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return value.ValueKind == JsonValueKind.Array
            ? true
            : throw new JsonException($"'{property}' must be an array.");
    }

    private static int? ReadInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new JsonException($"'{property}' must be a whole number.");
    }

    private static bool? ReadBool(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new JsonException($"'{property}' must be true or false.");
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new JsonException($"'{property}' must be text.");
    }
}
