namespace BackOffice.Mqtt;

/// <summary>
/// Publication d'un log MQTT au contrat d'enveloppe UMDD v2 signée
/// (<c>envelope.schema.json</c> et <c>log.schema.json</c>) :
/// <code>
/// {
///   "v": 2,
///   "id": "…",
///   "from": "COM-0112",
///   "to": "*",
///   "ts": "2026-11-23T09:14:02Z",
///   "type": "log",
///   "payload": { "level": "info", "text": "ma boutique est ouverte" },
///   "sig": "…"
/// }
/// </code>
/// La signature RSA SHA-256 couvre la forme canonique de l'enveloppe
/// (voir <see cref="Envelope"/>). Sans clé privée, le log n'est pas envoyé :
/// un log non signé serait de toute façon marqué « uncertified origin ».
/// </summary>
public static class MqttLogPublisher
{
    /// <summary>Topic d'archivage des logs de Dousville.</summary>
    public const string DefaultTopic = "umddcmid3b/log";

    /// <summary>
    /// Lit le broker comme <see cref="MqttPublisher"/> et le topic dans
    /// BACKOFFICE_MQTT_LOG_TOPIC (défaut : <see cref="DefaultTopic"/>).
    /// Renvoie null si aucun broker n'est configuré.
    /// </summary>
    public static MqttConfig? ConfigFromEnvironment()
    {
        var config = MqttConfig.FromEnvironment("BACKOFFICE_MQTT_LOG_TOPIC");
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

    /// <summary>Publie un log d'information signé dans une enveloppe UMDD v2 valide.</summary>
    public static bool Publish(
        MqttConfig config,
        string from,
        string text,
        string baseDir,
        out string? error,
        string level = "info")
        => Publish(config, from, text, baseDir, DateTime.UtcNow, out error, level);

    /// <summary>
    /// Variante à horodatage imposé : le log et le statut d'une même bascule
    /// partagent ainsi le même <c>ts</c>.
    /// </summary>
    public static bool Publish(
        MqttConfig config,
        string from,
        string text,
        string baseDir,
        DateTime utcNow,
        out string? error,
        string level = "info")
    {
        error = null;

        var keys = Io.BpKey.LoadOrCreate(baseDir, out var keyError);
        if (keys is null)
        {
            error = keyError ?? "Clés de la BP indisponibles : log non signé, non envoyé.";
            return false;
        }

        if (!Envelope.TrySign(
                keys.PrivatePem,
                Guid.NewGuid().ToString(),
                from,
                "*",
                Envelope.Timestamp(utcNow),
                "log",
                new { level, text },
                out var envelope,
                out var signError))
        {
            error = $"signature impossible : {signError}";
            return false;
        }

        return MqttPublisher.Publish(config, envelope, out error);
    }
}
