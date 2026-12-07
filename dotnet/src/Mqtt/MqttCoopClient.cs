using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BackOffice.Io;
using BackOffice.Model;

namespace BackOffice.Mqtt;

/// <summary>
/// Échanges signés avec SERV-Coop (<c>envelope.schema.json</c>, <c>command.schema.json</c>,
/// <c>bp.schema.json</c>) : <c>register</c>, <c>setStatus</c> et la récupération de
/// l'annuaire des clés publiques. Les enveloppes sont en v2 et signées par la clé
/// privée de la BP :
/// <code>
/// {
///   "v": 2,
///   "id": "…",
///   "from": "COM-0042",
///   "to": "SERV-coop",
///   "ts": "2026-12-07T10:00:00Z",
///   "type": "command",
///   "payload": {
///     "command": "register",
///     "status": "pending",
///     "args": { "bp": { "Id": "COM-0042", "Name": "…", "Logo": "data:…",
///                       "PublicKey": "-----BEGIN PUBLIC KEY-----…",
///                       "Special": { "Id": "PROD-XXXX", "Name": "…", "Picture": "data:…", "Price": 650 } } }
///   },
///   "sig": "…"
/// }
/// </code>
/// Les images sont embarquées en data URI base64 et le prix de la spécialité est en centimes.
/// Une image introuvable est remplacée par <see cref="ImageLoader.PlaceholderDataUri"/> :
/// le contrat <c>image</c> exige un data URI, un logo absent ne doit pas bloquer l'envoi.
/// </summary>
public static class MqttCoopClient
{
    /// <summary>Topic de la coopérative (requêtes et réponses).</summary>
    public const string DefaultTopic = "umddcmid3b/coop";

    /// <summary>Nœud destinataire des commandes.</summary>
    public const string CoopNode = "SERV-coop";

    /// <summary>Commande demandant l'annuaire complet des acteurs confirmés.</summary>
    public const string DirectoryCommand = "directory";

    /// <summary>Réponse à <see cref="DirectoryCommand"/>.</summary>
    public const string DirectoryReply = "directoryReply";

    /// <summary>
    /// Lit le broker comme <see cref="MqttPublisher"/> et le topic dans
    /// BACKOFFICE_MQTT_COOP_TOPIC (défaut : <see cref="DefaultTopic"/>).
    /// Renvoie null si aucun broker n'est configuré.
    /// </summary>
    public static MqttConfig? ConfigFromEnvironment()
    {
        var config = MqttConfig.FromEnvironment("BACKOFFICE_MQTT_COOP_TOPIC");
        if (config is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(config.Topic))
        {
            config.Topic = DefaultTopic;
        }

        return config;
    }

    /// <summary>
    /// Publie la commande <c>register</c> avec la BP complète (images, spécialité et
    /// clé publique) dans une enveloppe v2 signée. <paramref name="warning"/> signale
    /// une image remplacée par l'image neutre.
    /// </summary>
    public static bool Register(
        MqttConfig config,
        BusinessProfile business,
        string baseDir,
        out string? error,
        out string? warning)
    {
        error = null;
        warning = null;

        if (string.IsNullOrWhiteSpace(config.Topic))
        {
            error = "Aucun topic SERV-Coop configuré (BACKOFFICE_MQTT_COOP_TOPIC).";
            return false;
        }

        if (!Validation.IsValidBusinessId(business.Id))
        {
            error = $"ID de la BP invalide : « {business.Id} » (format attendu COM-XXXX).";
            return false;
        }

        var name = business.Name.Trim();
        if (name.Length < 4)
        {
            error = "Le nom de la BP doit contenir au moins 4 caractères (contrat bp).";
            return false;
        }

        var special = business.FindProduct(business.SpecialProductId);
        if (special is null)
        {
            error = "Aucune spécialité : le produit phare doit pointer un produit existant.";
            return false;
        }

        if (!Validation.IsValidProductId(special.Id) || special.Name.Trim().Length < 2)
        {
            error = $"Spécialité invalide : {special.Id} / « {special.Name} » (contrat specialty).";
            return false;
        }

        if (special.PriceCents < 0)
        {
            error = $"Prix de la spécialité invalide : {special.PriceCents} centimes.";
            return false;
        }

        var warnings = new List<string>();

        var logo = ContractImage(business.Logo, baseDir, "logo", 320, 180, warnings);
        var picture = ContractImage(
            special.Picture, baseDir, "image de la spécialité", 256, 256, warnings);

        if (warnings.Count > 0)
        {
            warning = string.Join(" · ", warnings) + " : image neutre envoyée";
        }

        var keys = BpKey.LoadOrCreate(baseDir, out var keyError);
        if (keys is null)
        {
            error = keyError ?? "Clés de la BP indisponibles.";
            return false;
        }

        var requestId = Guid.NewGuid().ToString();

        var payload = new
        {
            command = "register",
            status = "pending",
            args = new
            {
                bp = new
                {
                    Id = business.Id,
                    Name = name,
                    Logo = logo,
                    PublicKey = keys.PublicPem,
                    Special = new
                    {
                        Id = special.Id,
                        Name = special.Name.Trim(),
                        Picture = picture,
                        Price = special.PriceCents,
                    },
                },
            },
        };

        // Le register est signé comme les autres enveloppes : la coopérative ne peut
        // pas encore vérifier la signature (elle découvre la clé), c'est l'unique
        // exception tolérée ; l'acteur est enregistré en TBC jusqu'à confirmation.
        return SendCommand(
            config,
            baseDir,
            keys.PrivatePem,
            business.Id,
            requestId,
            payload,
            "registerReply",
            out _,
            out error);
    }

    /// <summary>
    /// Récupère l'annuaire complet des acteurs confirmés auprès de SERV-Coop.
    /// La réponse n'est vérifiable qu'à partir du deuxième échange (la clé de la
    /// coopérative vient de l'annuaire lui-même : confiance au premier usage).
    /// </summary>
    public static bool FetchDirectory(
        MqttConfig config,
        string businessId,
        string baseDir,
        out CoopDirectory? directory,
        out string? error)
    {
        directory = null;
        error = null;

        if (string.IsNullOrWhiteSpace(config.Topic))
        {
            error = "Aucun topic SERV-Coop configuré (BACKOFFICE_MQTT_COOP_TOPIC).";
            return false;
        }

        if (!Validation.IsValidBusinessId(businessId))
        {
            error = $"ID de la BP invalide : « {businessId} » (format attendu COM-XXXX).";
            return false;
        }

        var keys = BpKey.LoadOrCreate(baseDir, out var keyError);
        if (keys is null)
        {
            error = keyError ?? "Clés de la BP indisponibles.";
            return false;
        }

        var requestId = Guid.NewGuid().ToString();
        var payload = new
        {
            command = DirectoryCommand,
            status = "pending",
            args = new { },
        };

        if (!SendCommand(
                config,
                baseDir,
                keys.PrivatePem,
                businessId,
                requestId,
                payload,
                DirectoryReply,
                out var replyJson,
                out error))
        {
            return false;
        }

        directory = CoopDirectory.Parse(replyJson ?? string.Empty, out var parseError);
        if (directory is null)
        {
            error = parseError ?? "Réponse d'annuaire illisible.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Annonce l'état ouvert / fermé de la BP avec la commande <c>setStatus</c> signée.
    /// La BP doit déjà être enregistrée (faire <c>register</c> d'abord).
    /// </summary>
    public static bool SetStatus(
        MqttConfig config,
        string businessId,
        bool isOpen,
        string baseDir,
        out string? error)
        => SetStatus(config, businessId, isOpen, baseDir, DateTime.UtcNow, out error);

    /// <summary>Variante à horodatage imposé : le statut partage le <c>ts</c> du log de la bascule.</summary>
    public static bool SetStatus(
        MqttConfig config,
        string businessId,
        bool isOpen,
        string baseDir,
        DateTime utcNow,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(config.Topic))
        {
            error = "Aucun topic SERV-Coop configuré (BACKOFFICE_MQTT_COOP_TOPIC).";
            return false;
        }

        if (!Validation.IsValidBusinessId(businessId))
        {
            error = $"ID de la BP invalide : « {businessId} » (format attendu COM-XXXX).";
            return false;
        }

        var keys = BpKey.LoadOrCreate(baseDir, out var keyError);
        if (keys is null)
        {
            error = keyError ?? "Clés de la BP indisponibles.";
            return false;
        }

        var requestId = Guid.NewGuid().ToString();
        var payload = new
        {
            command = "setStatus",
            status = "pending",
            args = new
            {
                status = isOpen ? "open" : "closed",
            },
        };

        if (!Envelope.TrySign(
                keys.PrivatePem,
                requestId,
                businessId,
                CoopNode,
                Envelope.Timestamp(utcNow),
                "command",
                payload,
                out var envelope,
                out var signError))
        {
            error = $"signature impossible : {signError}";
            return false;
        }

        return PublishAwaitReply(
            config, envelope, requestId, "setStatusReply", out _, out error);
    }

    private static bool SendCommand(
        MqttConfig config,
        string baseDir,
        string privateKeyPem,
        string from,
        string requestId,
        object payload,
        string expectedReply,
        out string? replyJson,
        out string? error)
    {
        replyJson = null;
        error = null;

        if (string.IsNullOrWhiteSpace(config.Topic))
        {
            error = "Aucun topic SERV-Coop configuré (BACKOFFICE_MQTT_COOP_TOPIC).";
            return false;
        }

        if (!Envelope.TrySign(
                privateKeyPem,
                requestId,
                from,
                CoopNode,
                Envelope.Timestamp(DateTime.UtcNow),
                "command",
                payload,
                out var envelope,
                out var signError))
        {
            error = $"signature impossible : {signError}";
            return false;
        }

        if (!PublishAwaitReply(config, envelope, requestId, expectedReply, out replyJson, out error))
        {
            return false;
        }

        // La clé de SERV-coop vient de l'annuaire : au premier échange elle est
        // inconnue, seule la corrélation par <c>ref</c> rattache la réponse à la requête.
        var coopKey = CoopDirectory.Load(baseDir).PublicKeyOf(CoopNode);
        if (coopKey is not null
            && !Envelope.TryVerify(
                replyJson ?? string.Empty,
                id => string.Equals(id, CoopNode, StringComparison.Ordinal) ? coopKey : null,
                out _,
                out var reason))
        {
            error = $"réponse {expectedReply} de SERV-coop invalide ({reason}).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Publie une commande et attend sa réponse sur le même topic : la réponse porte
    /// <c>payload.ref</c> = l'id de la requête, ce qui permet de relier les deux.
    /// Sans cette attente, un refus de SERV-Coop resterait invisible.
    /// </summary>
    private static bool PublishAwaitReply(
        MqttConfig config,
        byte[] payload,
        string requestId,
        string expectedReply,
        out string? replyJson,
        out string? error,
        int timeoutMs = 6000)
    {
        replyJson = null;
        error = null;

        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync(config.Host, config.Port).Wait(3000))
            {
                error = $"connexion à {config.Host}:{config.Port} impossible (délai dépassé).";
                return false;
            }

            using var stream = client.GetStream();
            stream.WriteTimeout = 3000;
            stream.ReadTimeout = timeoutMs;

            stream.Write(MqttWire.ConnectPacket(config.ClientId, config.Username, config.Password));
            stream.Flush();

            var connack = MqttWire.ReadExact(stream, 4);
            if (connack is null || connack[0] != 0x20)
            {
                error = $"réponse CONNACK absente du broker {config.Host}:{config.Port}.";
                return false;
            }

            if (connack[3] != 0x00)
            {
                error = $"le broker a refusé la connexion (code {connack[3]}).";
                return false;
            }

            stream.Write(MqttWire.SubscribePacket(config.Topic, 1));
            stream.Flush();

            var subscribed = false;
            for (var attempt = 0; attempt < 5 && !subscribed; attempt++)
            {
                var body = MqttWire.ReadPacket(stream, out var header);
                if (body is null)
                {
                    break;
                }

                if ((header & 0xF0) != 0x90 || body.Length < 3)
                {
                    continue;
                }

                if (body[^1] == 0x80)
                {
                    error = $"le broker refuse l'abonnement à {config.Topic}.";
                    return false;
                }

                subscribed = true;
            }

            if (!subscribed)
            {
                error = $"abonnement à {config.Topic} non confirmé par le broker.";
                return false;
            }

            stream.Write(MqttWire.PublishPacket(config.Topic, payload));
            stream.Flush();

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                var remaining = Math.Max(1, timeoutMs - (int)stopwatch.ElapsedMilliseconds);
                stream.ReadTimeout = remaining;

                byte[]? body;
                try
                {
                    body = MqttWire.ReadPacket(stream, out var header);
                    if (body is null || (header & 0xF0) != 0x30)
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    break;
                }

                var publish = MqttWire.ReadPublish(body);
                if (publish is null)
                {
                    continue;
                }

                if (!TryGetReply(
                        publish.Value.Payload,
                        expectedReply,
                        requestId,
                        out var ok,
                        out var message,
                        out var json))
                {
                    continue;
                }

                if (!ok)
                {
                    error = message ?? $"SERV-Coop a refusé la commande {expectedReply}.";
                }
                else
                {
                    replyJson = json;
                }

                stream.Write(new byte[] { 0xE0, 0x00 }); // DISCONNECT
                stream.Flush();
                return ok;
            }

            error = $"aucune réponse de SERV-Coop sur {config.Topic} (réponse attendue : {expectedReply}).";
            return false;
        }
        catch (Exception exception)
        {
            error = $"échange avec {config.Host}:{config.Port} impossible ({exception.Message}).";
            return false;
        }
    }

    private static bool TryGetReply(
        byte[] payload,
        string expectedCommand,
        string requestId,
        out bool ok,
        out string? message,
        out string? replyJson)
    {
        ok = true;
        message = null;
        replyJson = null;

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("payload", out var body)
                || body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("command", out var command)
                || command.ValueKind != JsonValueKind.String
                || !string.Equals(command.GetString(), expectedCommand, StringComparison.Ordinal)
                || !body.TryGetProperty("ref", out var reference)
                || reference.ValueKind != JsonValueKind.String
                || !string.Equals(reference.GetString(), requestId, StringComparison.Ordinal)
                || !body.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            ok = string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase);
            if (!ok && body.TryGetProperty("message", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                message = reason.GetString();
            }

            replyJson = Encoding.UTF8.GetString(payload);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ContractImage(
        string? reference,
        string baseDir,
        string label,
        int maxWidth,
        int maxHeight,
        List<string> warnings)
    {
        var image = ImageLoader.ToContractDataUri(reference, baseDir, maxWidth, maxHeight);

        if (image is null)
        {
            warnings.Add($"{label} introuvable ({reference})");
            return ImageLoader.PlaceholderDataUri;
        }

        if (!IsContractImage(image))
        {
            warnings.Add($"{label} non conforme ({reference})");
            return ImageLoader.PlaceholderDataUri;
        }

        return image;
    }

    private static bool IsContractImage(string reference)
    {
        foreach (var mime in new[] { "png", "jpeg", "webp", "gif", "svg+xml" })
        {
            if (reference.StartsWith($"data:image/{mime};base64,", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
