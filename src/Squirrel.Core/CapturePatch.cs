using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Squirrel.Core;

/// <summary>
/// Body of PATCH /api/captures/{id} (docs/capture-contract.md). An absent field stays unchanged:
/// HasNote is false, or Tags or Archived is null. A null Note with HasNote clears the note.
/// </summary>
public sealed record CapturePatch(bool HasNote, string? Note, IReadOnlyList<string>? Tags, bool? Archived)
{
    /// <summary>Reads the body. Unknown fields and fields that only the server sets are ignored.</summary>
    public static bool TryParse(string body, [NotNullWhen(true)] out CapturePatch? patch, [NotNullWhen(false)] out ErrorResponse? error)
    {
        patch = null;
        error = null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            root = default;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = InvalidBody("The body must be a JSON object.");
            return false;
        }

        var hasNote = false;
        string? note = null;
        IReadOnlyList<string>? tags = null;
        bool? archived = null;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name, property.Value.ValueKind)
            {
                case ("note", JsonValueKind.String or JsonValueKind.Null):
                    hasNote = true;
                    if (!TagRules.TryGetString(property.Value, out note))
                    {
                        error = InvalidBody("note must be valid text.");
                        return false;
                    }

                    note = CaptureValidator.StripNul(note);
                    break;
                case ("note", _):
                    error = InvalidBody("note must be a string or null.");
                    return false;
                case ("tags", _):
                    tags = TagRules.FromJson(property.Value);
                    if (tags is null)
                    {
                        error = TagRules.InvalidTags();
                        return false;
                    }

                    break;
                case ("archived", JsonValueKind.True or JsonValueKind.False):
                    archived = property.Value.GetBoolean();
                    break;
                case ("archived", _):
                    error = InvalidBody("archived must be true or false.");
                    return false;
            }
        }

        if (note is { Length: > CaptureValidator.MaxNoteLength })
        {
            error = CaptureValidator.NoteTooLong();
            return false;
        }

        patch = new CapturePatch(hasNote, note, tags, archived);
        return true;
    }

    /// <summary>
    /// The item after this patch at time <paramref name="now"/>. Archiving keeps an existing archivedAt.
    /// updatedAt moves only when a value changes, so a repeated patch is idempotent.
    /// </summary>
    public CaptureItem Apply(CaptureItem item, DateTimeOffset now)
    {
        var note = HasNote ? Note : item.Note;
        var tags = Tags ?? item.Tags;
        var archivedAt = Archived switch
        {
            true => item.ArchivedAt ?? CaptureValidator.FormatTimestamp(now),
            false => null,
            null => item.ArchivedAt,
        };
        if (note == item.Note && tags.SequenceEqual(item.Tags, StringComparer.Ordinal) && archivedAt == item.ArchivedAt)
        {
            return item;
        }

        return item with { Note = note, Tags = tags, ArchivedAt = archivedAt, UpdatedAt = CaptureValidator.FormatTimestamp(now) };
    }

    private static ErrorResponse InvalidBody(string message) => new("invalid-body", message);
}
