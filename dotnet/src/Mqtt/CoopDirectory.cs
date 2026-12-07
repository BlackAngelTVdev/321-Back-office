using System.Globalization;
using System.Text.Json;

namespace BackOffice.Mqtt;

/// <summary>
/// Annuaire des clés publiques des acteurs confirmés, récupéré auprès de SERV-Coop
/// (commande <c>directory</c>, réponse <c>directoryReply</c>) :
/// <code>
/// {
///   "v": 2, "id": "…", "from": "SERV-coop", "to": "COM-0042",
///   "ts": "2026-12-07T10:00:00Z", "type": "command",
///   "payload": {
///     "command": "directoryReply",
///     "ref": "…",
///     "status": "ok",
///     "args": {
///       "actors": [
///         { "id": "SERV-time", "publicKey": "-----BEGIN PUBLIC KEY-----…", "status": "confirmed" }
///       ]
///     }
///   },
///   "sig": "…"
/// }
/// </code>
/// Les acteurs au statut <c>tbc</c> / <c>pending</c> / <c>unconfirmed</c> sont ignorés :
/// seule une clé confirmée peut valider une signature. L'annuaire est mémorisé dans
/// <c>coop-directory.json</c> (ou BACKOFFICE_COOP_DIRECTORY_FILE) pour rester utilisable
/// quand la coopérative est injoignable.
/// </summary>
public sealed class CoopDirectory
{
    public const string FileName = "coop-directory.json";

    private static readonly string[] IdKeys = { "id", "Id", "ID", "from", "actor" };

    private static readonly string[] PublicKeyKeys = { "publicKey", "PublicKey", "key", "Key" };

    private static readonly HashSet<string> UnconfirmedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "tbc", "pending", "unconfirmed", "rejected", "refused",
    };

    private readonly Dictionary<string, string> _publicKeys;

    private CoopDirectory(Dictionary<string, string> publicKeys, DateTime? updatedAt)
    {
        _publicKeys = publicKeys;
        UpdatedAt = updatedAt;
    }

    public DateTime? UpdatedAt { get; }

    public int Count => _publicKeys.Count;

    public bool IsEmpty => _publicKeys.Count == 0;

    public static CoopDirectory Empty { get; } =
        new(new Dictionary<string, string>(StringComparer.Ordinal), null);

    /// <summary>Clé publique d'un acteur confirmé, ou null s'il est absent de l'annuaire.</summary>
    public string? PublicKeyOf(string actorId)
        => _publicKeys.TryGetValue(actorId, out var publicKey) ? publicKey : null;

    public IEnumerable<KeyValuePair<string, string>> Actors => _publicKeys;

    public static string FilePath(string directory)
    {
        var configured = Environment.GetEnvironmentVariable("BACKOFFICE_COOP_DIRECTORY_FILE");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(directory, FileName)
            : configured;
    }

    /// <summary>Dernier annuaire mémorisé ; <see cref="Empty"/> s'il est absent ou illisible.</summary>
    public static CoopDirectory Load(string directory)
    {
        try
        {
            var path = FilePath(directory);
            if (!File.Exists(path))
            {
                return Empty;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return FromJson(document.RootElement) ?? Empty;
        }
        catch (Exception)
        {
            return Empty;
        }
    }

    /// <summary>
    /// Lit une réponse <c>directoryReply</c> (ou le fichier de cache) : tableau
    /// <c>actors</c> sous la racine, dans <c>payload</c>, <c>args</c> ou <c>payload.args</c>.
    /// null si le tableau est absent.
    /// </summary>
    public static CoopDirectory? Parse(string json, out string? error)
    {
        error = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var directory = FromJson(document.RootElement);
            if (directory is null)
            {
                error = "réponse d'annuaire sans tableau « actors ».";
            }

            return directory;
        }
        catch (JsonException)
        {
            error = "réponse d'annuaire illisible (JSON).";
            return null;
        }
    }

    /// <summary>Écriture atomique de l'annuaire (fichier temporaire puis renommage).</summary>
    public bool Save(string directory, out string? error)
    {
        error = null;

        try
        {
            var path = FilePath(directory);
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString(
                    "UpdatedAt",
                    (UpdatedAt ?? DateTime.UtcNow).ToUniversalTime()
                        .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                writer.WriteStartArray("Actors");

                foreach (var actor in _publicKeys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject();
                    writer.WriteString("Id", actor.Key);
                    writer.WriteString("PublicKey", actor.Value);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, buffer.ToArray());
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception exception)
        {
            error = $"annuaire non mémorisé ({exception.Message}).";
            return false;
        }
    }

    private static CoopDirectory? FromJson(JsonElement root)
    {
        var actors = FindActors(root);
        if (actors is null)
        {
            return null;
        }

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var actor in actors.Value.EnumerateArray())
        {
            if (actor.ValueKind != JsonValueKind.Object
                || !TryReadString(actor, IdKeys, out var id)
                || !TryReadString(actor, PublicKeyKeys, out var publicKey)
                || IsUnconfirmed(actor))
            {
                continue;
            }

            id = id.Trim();
            publicKey = publicKey.Trim();

            if (id.Length == 0 || !IsPublicKeyPem(publicKey))
            {
                continue;
            }

            keys[id] = publicKey;
        }

        DateTime? updatedAt = DateTime.UtcNow;
        if (root.TryGetProperty("UpdatedAt", out var updated)
            && updated.ValueKind == JsonValueKind.String
            && DateTime.TryParse(
                updated.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            updatedAt = parsed;
        }

        return new CoopDirectory(keys, updatedAt);
    }

    private static JsonElement? FindActors(JsonElement root)
    {
        if (TryFindArray(root, out var direct))
        {
            return direct;
        }

        foreach (var containerName in new[] { "payload", "args" })
        {
            if (!TryGetProperty(root, containerName, out var container)
                || container.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (TryFindArray(container, out var nested))
            {
                return nested;
            }

            if (TryGetProperty(container, "args", out var args)
                && args.ValueKind == JsonValueKind.Object
                && TryFindArray(args, out var deep))
            {
                return deep;
            }
        }

        return null;
    }

    private static bool TryFindArray(JsonElement element, out JsonElement actors)
        => (TryGetProperty(element, "actors", out actors) || TryGetProperty(element, "directory", out actors))
            && actors.ValueKind == JsonValueKind.Array;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadString(JsonElement element, string[] names, out string value)
    {
        foreach (var name in names)
        {
            if (TryGetProperty(element, name, out var property)
                && property.ValueKind == JsonValueKind.String)
            {
                value = property.GetString() ?? string.Empty;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool IsUnconfirmed(JsonElement actor)
    {
        if (!TryGetProperty(actor, "status", out var status)
            || status.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return UnconfirmedStatuses.Contains(status.GetString() ?? string.Empty);
    }

    private static bool IsPublicKeyPem(string value)
        => value.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)
            && value.Contains("-----END PUBLIC KEY-----", StringComparison.Ordinal);
}
