using System.Text.Json;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Core.Settings;
using ResoDrive.Core.Validation;

namespace ResoDrive.Windows;

public sealed record SettingsDriveIssue(int EntryNumber, string Message);

public sealed record RuntimeSettings(ManagerSettings Settings, IReadOnlyList<SettingsDriveIssue> DriveIssues);

public sealed partial class AtomicSettingsStore
{
    private async Task<(OperationResult<RuntimeSettings> Result, bool RecoveredFromBackup)> LoadRuntimeCoreAsync(
        CancellationToken token)
    {
        var primaryExists = File.Exists(_path);
        var backupPath = _path + ".bak";
        var backupExists = File.Exists(backupPath);
        if (!primaryExists && !backupExists)
            return (Result.Success(new RuntimeSettings(new ManagerSettings(), [])), false);

        var primary = primaryExists ? await ReadRuntimeSettingsAsync(_path, token).ConfigureAwait(false) : null;
        if (IsLoadable(primary)) return (primary!, false);
        var backup = backupExists ? await ReadRuntimeSettingsAsync(backupPath, token).ConfigureAwait(false) : null;
        if (IsLoadable(backup)) return (backup!, true);
        return (Result.Failure<RuntimeSettings>("settings.corrupt",
            "Both settings.json and its backup are unreadable or invalid. Automatic mount and sync are disabled."), false);
    }

    private static bool IsLoadable(OperationResult<RuntimeSettings>? result) =>
        result is not null && (result.Succeeded || result.Error?.Code == "settings.unsupported_schema");

    private static async Task<OperationResult<RuntimeSettings>?> ReadRuntimeSettingsAsync(string path, CancellationToken token)
    {
        var document = await TryReadAsync<SettingsDocument>(path, token).ConfigureAwait(false);
        if (document is null) return null;
        var envelope = new ManagerSettings
        {
            SchemaVersion = document.SchemaVersion,
            Revision = document.Revision,
            Application = document.Application,
            Mounts = document.Mounts is null ? null! : [],
        };
        var validation = ValidateSettings(envelope);
        if (!validation.Succeeded)
            return Result.Failure<RuntimeSettings>(validation.Error!.Code, validation.Error.Message);

        // A parseable current document remains authoritative even when individual
        // drives are invalid. Falling back here could re-enable removed mounts.
        var entries = document.Mounts!;
        var repeatedIds = entries.Select(ReadMountId).Where(id => id != Guid.Empty).GroupBy(id => id)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        var candidates = new List<(MountSettings Settings, MountDefinition Definition, int EntryNumber)>();
        var issues = new Dictionary<int, string>();
        for (var index = 0; index < entries.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var entryNumber = index + 1;
            if (repeatedIds.Contains(ReadMountId(entries[index])))
            {
                issues.Add(entryNumber, "The drive identifier is shared by more than one entry.");
                continue;
            }
            var settings = ReadDriveSettings(entries[index]);
            if (settings is null)
            {
                issues.Add(entryNumber, "The drive settings are incomplete or malformed.");
                continue;
            }
            var mapped = MountDefinitionMapper.ToDomain(settings);
            if (mapped.Value is { } definition)
                candidates.Add((settings, definition, entryNumber));
            else
                issues.Add(entryNumber, mapped.Error!.Message);
        }

        var catalog = new MountDefinitionValidator().ValidateCatalog(candidates.Select(candidate => candidate.Definition));
        foreach (var issue in catalog.Issues)
        {
            issues.TryAdd(candidates[CatalogIndex(issue.Field!)].EntryNumber,
                issue.RelatedField is null ? issue.Message : "The drive conflicts with another entry in the settings.");
            if (issue.RelatedField is { } related)
                issues.TryAdd(candidates[CatalogIndex(related)].EntryNumber, "The drive conflicts with another entry in the settings.");
        }

        var usable = candidates.Where(candidate => !issues.ContainsKey(candidate.EntryNumber))
            .Select(candidate => candidate.Settings).ToArray();
        var driveIssues = issues.OrderBy(issue => issue.Key)
            .Select(issue => new SettingsDriveIssue(issue.Key, issue.Value)).ToArray();
        return Result.Success(new RuntimeSettings(envelope with { Mounts = usable }, driveIssues));
    }

    private static int CatalogIndex(string field)
    {
        var end = field.IndexOf(']');
        return int.Parse(field.AsSpan("mounts[".Length, end - "mounts[".Length), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Guid ReadMountId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return Guid.Empty;
        var id = Guid.Empty;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
                id = property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetGuid(out var parsed) ? parsed : Guid.Empty;
        }
        return id;
    }

    private static MountSettings? ReadDriveSettings(JsonElement element)
    {
        try { return element.Deserialize<MountSettings>(SerializerOptions); }
        catch (JsonException) { return null; }
    }

    private sealed record SettingsDocument
    {
        public int SchemaVersion { get; init; } = ManagerSettings.CurrentSchemaVersion;
        public long Revision { get; init; }
        public ApplicationSettings Application { get; init; } = new();
        public JsonElement[]? Mounts { get; init; } = [];
    }
}
