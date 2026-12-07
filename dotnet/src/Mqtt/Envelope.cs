using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BackOffice.Mqtt;

/// <summary>
/// Enveloppe UMDD v2 signée. Le champ <c>sig</c> porte la signature RSA (PKCS#1 v1.5,
/// SHA-256, base64) du texte canonique :
/// <code>
/// UMDD-ENVELOPE
/// 2
/// &lt;id&gt;
/// &lt;from&gt;
/// &lt;to&gt;
/// &lt;ts&gt;
/// &lt;type&gt;
/// &lt;payload JSON canonique (clés triées, nombres normalisés)&gt;
/// </code>
/// La canonicalisation est indispensable : signer le JSON tel quel rendrait la
/// signature invalide dès que l'émetteur et le destinataire sérialisent différemment.
/// </summary>
public static class Envelope
{
    /// <summary>Version du protocole : v2 ajoute la signature obligatoire.</summary>
    public const int Version = 2;

    private const string CanonicalPrefix = "UMDD-ENVELOPE";

    /// <summary>Horodatage d'émission au format du contrat (<c>2026-12-07T09:14:02Z</c>).</summary>
    public static string Timestamp(DateTime utcNow)
        => utcNow.ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Construit l'enveloppe signée. <paramref name="payload"/> est sérialisé puis
    /// canonicalisé avant signature ; le JSON produit place <c>sig</c> en dernier.
    /// </summary>
    public static bool TrySign(
        string privateKeyPem,
        string id,
        string from,
        string to,
        string timestamp,
        string type,
        object payload,
        out byte[] envelope,
        out string? error)
    {
        envelope = Array.Empty<byte>();
        error = null;

        if (!IsSingleLine(id) || !IsSingleLine(from) || !IsSingleLine(to)
            || !IsSingleLine(timestamp) || !IsSingleLine(type))
        {
            error = "un champ d'enveloppe contient un saut de ligne (signature ambiguë).";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(payload));
            var payloadElement = document.RootElement;

            if (payloadElement.ValueKind != JsonValueKind.Object)
            {
                error = "la charge utile d'une enveloppe doit être un objet JSON.";
                return false;
            }

            var canonical = CanonicalText(id, from, to, timestamp, type, CanonicalJson(payloadElement));

            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem);
            var signature = Convert.ToBase64String(
                rsa.SignData(
                    Encoding.UTF8.GetBytes(canonical),
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1));

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("v", Version);
                writer.WriteString("id", id);
                writer.WriteString("from", from);
                writer.WriteString("to", to);
                writer.WriteString("ts", timestamp);
                writer.WriteString("type", type);
                writer.WritePropertyName("payload");
                payloadElement.WriteTo(writer);
                writer.WriteString("sig", signature);
                writer.WriteEndObject();
            }

            envelope = buffer.ToArray();
            return true;
        }
        catch (Exception exception)
        {
            error = $"signature de l'enveloppe impossible ({exception.Message}).";
            return false;
        }
    }

    /// <summary>
    /// Vérifie une enveloppe v2 : version, champs, présence dans l'annuaire de
    /// l'émetteur, puis signature RSA. Toute enveloppe v1 (non signée) est refusée.
    /// <paramref name="signer"/> reçoit le <c>from</c> même en cas d'échec, pour le diagnostic.
    /// </summary>
    public static bool TryVerify(
        string json,
        Func<string, string?> lookupPublicKey,
        out string? signer,
        out string reason)
    {
        signer = null;
        reason = string.Empty;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            reason = "JSON illisible";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "enveloppe attendue (objet JSON)";
                return false;
            }

            if (!root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var protocolVersion))
            {
                reason = "enveloppe sans numéro de version";
                return false;
            }

            if (protocolVersion != Version)
            {
                reason = $"enveloppe v{protocolVersion} non signée (v{Version} exigée)";
                return false;
            }

            if (!TryReadString(root, "id", out var id)
                || !TryReadString(root, "from", out var from)
                || !TryReadString(root, "to", out var to)
                || !TryReadString(root, "ts", out var timestamp)
                || !TryReadString(root, "type", out var type))
            {
                reason = "enveloppe incomplète (id, from, to, ts ou type absent)";
                return false;
            }

            signer = from;

            if (!TryReadString(root, "sig", out var signature) || signature.Length == 0)
            {
                reason = "enveloppe sans signature";
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                reason = "charge utile absente ou non objet";
                return false;
            }

            if (!IsSingleLine(id) || !IsSingleLine(from) || !IsSingleLine(to)
                || !IsSingleLine(timestamp) || !IsSingleLine(type))
            {
                reason = "champ d'enveloppe avec saut de ligne";
                return false;
            }

            var publicKey = lookupPublicKey(from);
            if (string.IsNullOrWhiteSpace(publicKey))
            {
                reason = $"acteur « {from} » absent de l'annuaire";
                return false;
            }

            byte[] signatureBytes;
            try
            {
                signatureBytes = Convert.FromBase64String(signature);
            }
            catch (FormatException)
            {
                reason = "signature base64 illisible";
                return false;
            }

            var canonical = CanonicalText(id, from, to, timestamp, type, CanonicalJson(payload));

            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(publicKey);
                var valid = rsa.VerifyData(
                    Encoding.UTF8.GetBytes(canonical),
                    signatureBytes,
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1);

                reason = valid ? "signature valide" : "signature invalide";
                return valid;
            }
            catch (Exception exception)
            {
                reason = $"clé publique de « {from} » inutilisable ({exception.Message})";
                return false;
            }
        }
    }

    /// <summary>JSON canonique : clés triées, compact, nombres normalisés.</summary>
    public static string CanonicalJson(JsonElement element)
    {
        var builder = new StringBuilder();
        WriteCanonical(element, builder);
        return builder.ToString();
    }

    private static string CanonicalText(
        string id, string from, string to, string timestamp, string type, string payload)
        => string.Join(
            '\n',
            CanonicalPrefix,
            Version.ToString(CultureInfo.InvariantCulture),
            id,
            from,
            to,
            timestamp,
            type,
            payload);

    private static void WriteCanonical(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                builder.Append('{');
                var first = true;

                foreach (var property in element.EnumerateObject()
                             .OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonSerializer.Serialize(property.Name));
                    builder.Append(':');
                    WriteCanonical(property.Value, builder);
                }

                builder.Append('}');
                break;
            }

            case JsonValueKind.Array:
            {
                builder.Append('[');
                var first = true;

                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    WriteCanonical(item, builder);
                }

                builder.Append(']');
                break;
            }

            case JsonValueKind.String:
                builder.Append(JsonSerializer.Serialize(element.GetString()));
                break;

            case JsonValueKind.Number:
                builder.Append(CanonicalNumber(element));
                break;

            case JsonValueKind.True:
                builder.Append("true");
                break;

            case JsonValueKind.False:
                builder.Append("false");
                break;

            default:
                builder.Append("null");
                break;
        }
    }

    /// <summary>Entier invariant, sinon décimale normalisée (<c>24.50</c> → <c>24.5</c>).</summary>
    private static string CanonicalNumber(JsonElement element)
    {
        if (element.TryGetInt64(out var integer))
        {
            return integer.ToString(CultureInfo.InvariantCulture);
        }

        if (element.TryGetDecimal(out var real))
        {
            return real.ToString("0.############################", CultureInfo.InvariantCulture);
        }

        return element.GetRawText();
    }

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = string.Empty;

        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static bool IsSingleLine(string value)
        => value.IndexOfAny(new[] { '\n', '\r' }) < 0;
}
