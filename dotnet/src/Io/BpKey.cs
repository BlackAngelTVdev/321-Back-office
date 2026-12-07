using System.Security.Cryptography;

namespace BackOffice.Io;

/// <summary>
/// Paire de clés RSA 2048 de la BP au format PEM. La clé publique part dans
/// l'enregistrement SERV-Coop (contrat <c>bp</c>) et sert d'annuaire aux autres
/// acteurs ; la clé privée signe chaque enveloppe v2 et n'est jamais publiée.
/// Elle est lue dans BACKOFFICE_BP_PUBLIC_KEY / BACKOFFICE_BP_PRIVATE_KEY (PEM, les
/// « \n » littéraux sont acceptés) ou dans un fichier (BACKOFFICE_BP_*_KEY_FILE,
/// défaut <c>bp-public-key.pem</c> / <c>bp-private-key.pem</c> à côté des données).
/// Si aucune clé n'existe, une paire est créée une fois et écrite dans ce dossier.
/// </summary>
public sealed class BpKeyPair
{
    public BpKeyPair(string publicPem, string privatePem)
    {
        PublicPem = publicPem;
        PrivatePem = privatePem;
    }

    /// <summary>Clé publique (SubjectPublicKeyInfo), à publier dans la BP.</summary>
    public string PublicPem { get; }

    /// <summary>Clé privée (PKCS#8), jamais transmise : elle signe les enveloppes.</summary>
    public string PrivatePem { get; }
}

public static class BpKey
{
    public const string PublicFileName = "bp-public-key.pem";
    public const string PrivateFileName = "bp-private-key.pem";

    /// <summary>
    /// Paire de clés de la BP, ou null avec le motif dans <paramref name="error"/>.
    /// Une clé publique seule ne suffit pas : sans clé privée, aucune enveloppe ne
    /// peut être signée et l'acteur ne peut plus émettre.
    /// </summary>
    public static BpKeyPair? LoadOrCreate(string directory, out string? error)
    {
        error = null;

        try
        {
            var publicPem = ReadPublic(directory, out var publicError);
            var privatePem = ReadPrivate(directory, out var privateError);

            if (privatePem is not null)
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(privatePem);
                var derivedPublicPem = rsa.ExportSubjectPublicKeyInfoPem();

                if (publicPem is not null && !SameKey(publicPem, derivedPublicPem))
                {
                    error = "La clé publique et la clé privée de la BP ne correspondent pas.";
                    return null;
                }

                EnsurePublicFile(directory, derivedPublicPem);
                return new BpKeyPair(derivedPublicPem, privatePem);
            }

            if (publicPem is not null)
            {
                error = publicError
                    ?? privateError
                    ?? "Clé privée de la BP introuvable : signature impossible "
                        + "(restaurez bp-private-key.pem ou définissez BACKOFFICE_BP_PRIVATE_KEY).";
                return null;
            }

            using var created = RSA.Create(2048);
            var createdPublicPem = created.ExportSubjectPublicKeyInfoPem();
            var createdPrivatePem = created.ExportPkcs8PrivateKeyPem();

            Directory.CreateDirectory(directory);
            File.WriteAllText(PublicPath(directory), createdPublicPem);
            File.WriteAllText(PrivatePath(directory), createdPrivatePem);

            return new BpKeyPair(createdPublicPem, createdPrivatePem);
        }
        catch (Exception exception)
        {
            error = $"Clés de la BP inutilisables ({exception.Message}).";
            return null;
        }
    }

    /// <summary>Clé publique seule (enregistrement), ou null avec le motif.</summary>
    public static string? LoadOrCreatePublic(string directory, out string? error)
        => LoadOrCreate(directory, out error)?.PublicPem;

    private static string? ReadPublic(string directory, out string? error)
    {
        error = null;

        var fromEnvironment = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PUBLIC_KEY");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            var pem = Unescape(fromEnvironment);
            if (!IsPublicKeyPem(pem))
            {
                error = "BACKOFFICE_BP_PUBLIC_KEY ne contient pas une clé publique PEM "
                    + "(-----BEGIN PUBLIC KEY----- … -----END PUBLIC KEY-----).";
                return null;
            }

            return pem;
        }

        var path = PublicPath(directory);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var pem = File.ReadAllText(path).Trim();
            if (!IsPublicKeyPem(pem))
            {
                error = $"Clé publique invalide dans {path} (PEM attendu).";
                return null;
            }

            return pem;
        }
        catch (Exception exception)
        {
            error = $"Clé publique illisible ({path}) : {exception.Message}.";
            return null;
        }
    }

    private static string? ReadPrivate(string directory, out string? error)
    {
        error = null;

        var fromEnvironment = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PRIVATE_KEY");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            var pem = Unescape(fromEnvironment);
            if (!IsPrivateKeyPem(pem))
            {
                error = "BACKOFFICE_BP_PRIVATE_KEY ne contient pas une clé privée PEM "
                    + "(-----BEGIN PRIVATE KEY----- … -----END PRIVATE KEY-----).";
                return null;
            }

            return pem;
        }

        var path = PrivatePath(directory);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var pem = File.ReadAllText(path).Trim();
            if (!IsPrivateKeyPem(pem))
            {
                error = $"Clé privée invalide dans {path} (PEM attendu).";
                return null;
            }

            return pem;
        }
        catch (Exception exception)
        {
            error = $"Clé privée illisible ({path}) : {exception.Message}.";
            return null;
        }
    }

    private static void EnsurePublicFile(string directory, string publicPem)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BACKOFFICE_BP_PUBLIC_KEY")))
        {
            return;
        }

        var path = PublicPath(directory);
        if (File.Exists(path))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(path, publicPem);
    }

    private static string PublicPath(string directory)
    {
        var configured = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PUBLIC_KEY_FILE");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(directory, PublicFileName)
            : configured;
    }

    private static string PrivatePath(string directory)
    {
        var configured = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PRIVATE_KEY_FILE");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(directory, PrivateFileName)
            : configured;
    }

    private static string Unescape(string pem) => pem.Replace("\\n", "\n").Trim();

    private static bool SameKey(string left, string right)
        => Normalize(left) == Normalize(right);

    private static string Normalize(string pem)
        => new(pem.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static bool IsPublicKeyPem(string pem)
        => pem.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)
            && pem.Contains("-----END PUBLIC KEY-----", StringComparison.Ordinal);

    private static bool IsPrivateKeyPem(string pem)
        => pem.StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal)
            && pem.Contains("-----END PRIVATE KEY-----", StringComparison.Ordinal);
}
