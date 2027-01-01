using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

/// <summary>Validates native input declarations and transport budgets; user field rules belong to the client.</summary>
internal static partial class BotNativeInputValidation
{
    internal static bool IsResource(string type)
    {
        return type is "user" or "role" or "channel";
    }

    private static bool IsCollection(string type)
    {
        return IsResource(type) || type is "select" or "attachment";
    }

    internal static BotRuleException Invalid(string? key = null)
    {
        return new BotRuleException("BotInputInvalid", "The native bot input or definition is invalid.", key);
    }

    internal static void RequireEnvelope(object value)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value)) > 65536) throw Invalid();
        }
        catch (JsonException)
        {
            throw Invalid();
        }
    }

    internal static void ValidateFilter(BotSelectionFilterDto? filter)
    {
        if (filter is null) return;
        if (!ValidIds(filter.AllowedIds) || !ValidIds(filter.RoleIds) ||
            filter.ChannelTypes is { Count: > 5 } || filter.ChannelTypes?.Any(x => !Enum.IsDefined(x)) == true ||
            filter.ChannelTypes?.Distinct().Count() != filter.ChannelTypes?.Count) throw Invalid();
    }

    private static bool ValidIds(IReadOnlyList<Guid>? ids) =>
        ids is null || ids.Count <= 256 && !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Count;

    internal static void ValidateCommand(BotCommandDefinitionDto command)
    {
        if (command.Parameters is { Count: > 25 } ||
            command.Parameters?.Any(x => x is null) == true ||
            command.Parameters?.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() !=
            command.Parameters?.Count)
            throw Invalid();
        foreach (var parameter in command.Parameters ?? [])
        {
            if (!Key().IsMatch(parameter.Name ?? "") || string.IsNullOrWhiteSpace(parameter.Description) ||
                parameter.Description.Length > 300 ||
                parameter.Type is not ("string" or "integer" or "number" or "boolean" or "datetime" or "user" or "role"
                    or "channel" or "attachment") ||
                parameter.Choices is { Count: > 25 } || parameter.Choices?.Any(x =>
                    x is null || string.IsNullOrWhiteSpace(x.Label) || x.Label.Length > 128) == true)
                throw Invalid(parameter.Name);
            Bounds(parameter.MinLength, parameter.MaxLength, parameter.MinNumber, parameter.MaxNumber,
                parameter.MinValues, parameter.MaxValues);
            ValidateFilter(parameter.SelectionFilter);
            if ((parameter.SelectionFilter is not null && !IsResource(parameter.Type)) ||
                (parameter.MaxValues > 1 && !IsCollection(parameter.Type))) throw Invalid(parameter.Name);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var choice in parameter.Choices ?? [])
            {
                if (choice.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                    IsCollection(parameter.Type) || !seen.Add(choice.Value.GetRawText())) throw Invalid(parameter.Name);
                Primitive(choice.Value, parameter.Type, parameter.MinLength, parameter.MaxLength,
                    parameter.MinNumber, parameter.MaxNumber);
            }
        }
    }

    internal static void ValidateForm(BotFormDto form)
    {
        if (string.IsNullOrWhiteSpace(form.Title) || form.Title.Length > 128 || form.SubmitLabel?.Length > 128 ||
            form.CallbackData?.Length > 128 ||
            form.Fields is null || form.Fields.Count is < 1 or > 10 || form.Fields.Any(x => x is null) ||
            form.Fields.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != form.Fields.Count)
            throw Invalid();
        RequireEnvelope(form);
        foreach (var field in form.Fields)
        {
            if (!Key().IsMatch(field.Key ?? "") || string.IsNullOrWhiteSpace(field.Label) || field.Label.Length > 128 ||
                field.Description?.Length > 300 || field.Placeholder?.Length > 300 || field.Type is not
                    ("text" or "multiline" or "integer" or "number" or "boolean" or "datetime" or "select" or "user"
                    or "role" or "channel" or "attachment")) throw Invalid(field.Key);
            Bounds(field.MinLength, field.MaxLength, field.MinNumber, field.MaxNumber, field.MinValues,
                field.MaxValues);
            ValidateFilter(field.SelectionFilter);
            if (field.SelectionFilter is not null && !IsResource(field.Type)) throw Invalid(field.Key);
            if (field.Type == "select")
            {
                if (field.Options is not { Count: > 0 and <= 25 } || field.Options.Any(x => x is null ||
                        string.IsNullOrWhiteSpace(x.Label) ||
                        x.Label.Length > 128 || x.Value is null or { Length: > 128 } || x.Description?.Length > 300) ||
                    field.Options.Select(x => x.Value).Distinct(StringComparer.Ordinal).Count() != field.Options.Count)
                    throw Invalid(field.Key);
            }
            else if (field.Options is not null)
            {
                throw Invalid(field.Key);
            }
        }
    }

    private static void Bounds(int? minLength, int? maxLength, double? minNumber, double? maxNumber, int minValues,
        int maxValues)
    {
        if (minLength < 0 || maxLength < 0 || minLength > 4000 || maxLength > 4000 || minLength > maxLength ||
            minValues < 0 || maxValues < Math.Max(1, minValues) || maxValues > 25 ||
            (minNumber is { } min && !double.IsFinite(min)) || (maxNumber is { } max && !double.IsFinite(max)) ||
            minNumber > maxNumber) throw Invalid();
    }

    internal static Guid GuidValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id) ||
            id == Guid.Empty) throw Invalid();
        return id;
    }

    private static void Primitive(JsonElement value, string type, int? minLength, int? maxLength,
        double? minNumber, double? maxNumber)
    {
        switch (type)
        {
            case "string":
            case "text":
            case "multiline":
                if (value.ValueKind != JsonValueKind.String) throw Invalid();
                var text = value.GetString()!;
                if (text.Length < (minLength ?? 0) ||
                    text.Length > (maxLength ?? 4000)) throw Invalid();
                break;
            case "integer":
            case "number":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) ||
                    !double.IsFinite(number) ||
                    (type == "integer" && !value.TryGetInt64(out _)) || number < minNumber ||
                    number > maxNumber) throw Invalid();
                break;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
                break;
            case "datetime":
                if (value.ValueKind != JsonValueKind.String || !Offset().IsMatch(value.GetString()!) ||
                    !value.TryGetDateTimeOffset(out _)) throw Invalid();
                break;
            default: throw Invalid();
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex("(?:[zZ]|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex Offset();
}
