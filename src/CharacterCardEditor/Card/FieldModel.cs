using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace CharacterCardEditor.Card;

public sealed record FieldDef(
    string Key,
    string Label,
    string Info,
    string Kind = "text",          // text | multiline | list | rawjson
    bool RequiresV3 = false,
    bool Guarded = false);         // provenance metadata: View by default, explicit Edit

/// <summary>
/// Field definitions in the logical order the editor presents them.
/// Info strings feed the info bar above the edit pane.
/// </summary>
public static class FieldModel
{
    public static readonly FieldDef[] Fields =
    {
        new("Raw JSON", "Raw JSON",
            "The entire card as JSON. Every field below is also visible here; use Find/Replace for bulk edits. " +
            "Changes apply on Save. Careless edits can break the card.", "rawjson"),
        new("Name", "Name",
            "The character's name. Used for {{char}} substitution in prompts unless a v3 nickname is set. " +
            "Shown in character lists. Costs no tokens on its own."),
        new("Nickname", "Nickname", "v3 only. If present, {{char}} resolves to this instead of Name.", "text", true),
        new("Description", "Description",
            "Core character definition: personality, appearance, background. Injected near the top of every prompt " +
            "and the single biggest token cost on most cards. Decorator and macro syntax is allowed."),
        new("Personality", "Personality",
            "Short trait list (e.g. \"confident, sarcastic, loyal\"). Injected with the description; keep it terse."),
        new("Scenario", "Scenario",
            "The situation or setting the roleplay starts in. Injected once per conversation."),
        new("First Message", "First Message",
            "The greeting message shown when the chat opens. Greeting index 0. " +
            "Decorators like @@is_greeting apply here."),
        new("Alternate Greetings", "Alternate Greetings",
            "Additional greeting options the user can swipe to (index 1+). In v3, group greetings live separately.",
            "list"),
        new("Group-Only Greetings", "Group-Only Greetings",
            "v3 only. Greetings used only in group chats. Must exist in v3 (empty array is fine).", "list", true),
        new("Example Dialogue", "Example Dialogue",
            "mes_example. Shows the model the character's voice. Blocks separated by <START>. " +
            "Trimmed from prompts as chat history fills the context. Can be token-heavy."),
        new("Creator Notes", "Creator Notes",
            "Notes for the card's creator/user, NOT intended for the prompt. Frontends should keep it out of prompts."),
        new("Creator Notes (multilingual)", "creator_notes_multilingual",
            "v3 only. Map of ISO 639-1 language code to note (e.g. \"en\", \"es\"). The plain Creator Notes acts as the 'en' note.",
            "rawjson", true),
        new("System Prompt", "System Prompt",
            "Replaces the user's system prompt by default. Empty string falls back to the user's setting. " +
            "Must support the {{original}} placeholder so the app's own prompt can be merged in."),
        new("Post-History Instructions", "post_history_instructions",
            "Appended after conversation history. Same {{original}} rules as System Prompt. " +
            "Useful for style reinforcement without touching the main description."),
        new("Tags", "Tags", "Short labels for card discovery. Must not be used for prompt engineering.", "list"),
        new("Creator", "Creator", "Author name. Metadata only.", "text"),
        new("Character Version", "Character Version", "Card version string. Metadata only.", "text"),
        new("Character Book (Lorebook)", "character_book",
            "Lorebook: keyword-triggered entries injected into context. Keys, content, order, depth, decorators. " +
            "Edit as JSON here; entries are objects with keys[], content, enabled, insertion_order, and more.",
            "rawjson"),
        new("Extensions", "extensions",
            "App-specific data. Must default to {}. Never destroyed by well-behaved editors. " +
            "Our v2 conversion stashes v3-only fields here under 'ccv3'.", "rawjson"),
        new("Avatar / Misc", "avatar",
            "Legacy V1 field: URL of the character's avatar. Kept for compatibility; v3 uses assets instead.", "text"),
        // Provenance metadata last: View by default, explicit Edit unlocks the pane.
        new("Source", "Source", "v3 only. List of sources/links for this card. SHOULD NOT be user-edited; append only.",
            "list", true, true),
        new("Creation Date", "creation_date",
            "v3 only. Unix timestamp in seconds (UTC). 0 = unknown.", "text", true, true),
        new("Modification Date", "modification_date",
            "v3 only. Unix timestamp in seconds (UTC), updated on export. 0 = unknown.", "text", true, true),
    };

    /// <summary>Fields actually present (or relevant) for a given spec.</summary>
    public static IEnumerable<FieldDef> Visible(CardDocument doc)
    {
        var v3 = doc.IsV3;
        var data = doc.Data;
        return Fields.Where(f =>
        {
            if (f.RequiresV3 && !v3) return false;
            // Hide optional fields that are absent AND only meaningful if non-default.
            return true;
        });
    }

    public static string ValueText(CardDocument doc, FieldDef f)
    {
        var data = doc.Data;
        var node = f.Key == "Raw JSON" ? doc.Root :
                   f.Key == "Tags" || f.Key == "Alternate Greetings" || f.Key == "Group-Only Greetings" || f.Key == "Source"
                       ? GetArray(data, f.Key)
                       : data[f.KeyName()];

        if (node is null) return "";
        if (f.Kind is "rawjson" or "list") return Pretty(node);
        return CardDocument.Text(node);
    }

    private static JsonNode? GetArray(JsonObject data, string key)
    {
        var real = key switch
        {
            "Tags" => "tags",
            "Alternate Greetings" => "alternate_greetings",
            "Group-Only Greetings" => "group_only_greetings",
            "Source" => "source",
            _ => key,
        };
        return data[real];
    }

    public static void SetValue(CardDocument doc, FieldDef f, string text)
    {
        var data = doc.Data;
        switch (f.Kind)
        {
            case "rawjson" when f.Key == "Raw JSON":
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException("The card JSON cannot be empty.");
                doc.Root = ParseJson(text, f.Label);
                break;

            case "rawjson":
                // Optional object field (extensions, character_book, creator_notes_multilingual…).
                // Empty text REMOVES the field; it must never replace the card root.
                if (string.IsNullOrWhiteSpace(text))
                    data[f.KeyName()] = null;
                else
                    data[f.KeyName()] = ParseJson(text, f.Label);
                break;

            case "list":
                {
                    var real = GetRealKey(f.Key);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        // empty: remove if the field didn't exist, else normalize to []
                        if (data[real] is null) data[real] = null;
                        else data[real] = new JsonArray();
                    }
                    else
                    {
                        data[real] = JsonNode.Parse(text) as JsonArray ?? ParseArrayLenient(text);
                    }
                    break;
                }

            case "text" when f.Guarded:
                // Provenance fields: keep the spec's number type when the text parses
                // as an integer; anything else is stored verbatim (user's risk).
                if (long.TryParse(text.Trim(), out var n)) data[f.KeyName()] = n;
                else data[f.KeyName()] = text;
                break;

            default:
                data[f.KeyName()] = text;
                break;
        }
    }

    private static JsonNode ParseJson(string text, string label)
    {
        try
        {
            return JsonNode.Parse(text) ?? throw new InvalidDataException("value is null");
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"{ex.Message}");
        }
    }

    private static string GetRealKey(string key) => key switch
    {
        "Tags" => "tags",
        "Alternate Greetings" => "alternate_greetings",
        "Group-Only Greetings" => "group_only_greetings",
        "Source" => "source",
        _ => key,
    };

    private static JsonArray ParseArrayLenient(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return new JsonArray();
        try { return JsonNode.Parse(trimmed) as JsonArray ?? new JsonArray(); }
        catch { return new JsonArray(); }
    }

    public static string Pretty(JsonNode node)
    {
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms,
                   new System.Text.Json.JsonWriterOptions { Indented = true }))
            node.WriteTo(w);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string KeyName(this FieldDef f) => f.Key switch
    {
        "First Message" => "first_mes",
        "Example Dialogue" => "mes_example",
        "Post-History Instructions" => "post_history_instructions",
        "Character Book (Lorebook)" => "character_book",
        "Creator Notes" => "creator_notes",
        "Creator Notes (multilingual)" => "creator_notes_multilingual",
        "System Prompt" => "system_prompt",
        "Character Version" => "character_version",
        "Avatar / Misc" => "avatar",
        "Creation Date" => "creation_date",
        "Modification Date" => "modification_date",
        "Raw JSON" => "",
        _ => f.Key.ToLowerInvariant(),
    };

    /// <summary>Very rough token estimate (chars/4) for the info bar.</summary>
    public static int EstimateTokens(string text) => (int)Math.Ceiling(text.Length / 4.0);
}