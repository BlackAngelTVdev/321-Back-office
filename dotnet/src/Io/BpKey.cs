using System.Security.Cryptography;

namespace BackOffice.Io;

/// <summary>
/// Clé publique de la BP au format PEM (SubjectPublicKeyInfo), requise par le contrat
/// <c>bp</c> de SERV-Coop. Elle est lue dans BACKOFFICE_BP_PUBLIC_KEY (PEM, les « \n »
/// littéraux sont acceptés) ou dans un fichier (BACKOFFICE_BP_PUBLIC_KEY_FILE, défaut
/// <c>bp-public-key.pem</c> à côté des données). Si aucune clé n'existe, une paire RSA 2048
/// est créée une fois : la clé publique et la clé privée sont écrites dans le même dossier.
/// </summary>
public static class BpKey
{
    public const string PublicFileName = "bp-public-key.pem";
    public const string PrivateFileName = "bp-private-key.pem";

    /// <summary>PEM de la clé publique, ou null avec le motif dans <paramref name="error"/>.</summary>
    public static string? LoadOrCreate(string directory, out string? error)
    {
        error = null;

        var fromEnvironment = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PUBLIC_KEY");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            var pem = fromEnvironment.Replace("\\n", "\n").Trim();
            if (!IsPublicKeyPem(pem))
            {
                error = "BACKOFFICE_BP_PUBLIC_KEY ne contient pas une clé publique PEM "
                    + "(-----BEGIN PUBLIC KEY----- … -----END PUBLIC KEY-----).";
                return null;
            }

            return pem;
        }

        var configuredPath = Environment.GetEnvironmentVariable("BACKOFFICE_BP_PUBLIC_KEY_FILE");
        var publicPath = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(directory, PublicFileName)
            : configuredPath;

        if (File.Exists(publicPath))
        {
            try
            {
                var pem = File.ReadAllText(publicPath).Trim();
                if (IsPublicKeyPem(pem))
                {
                    return pem;
                }

                error = $"Clé publique invalide dans {publicPath} (PEM attendu).";
                return null;
            }
            catch (Exception exception)
            {
                error = $"Clé publique illisible ({publicPath}) : {exception.Message}.";
                return null;
            }
        }

        var privatePath = Path.Combine(directory, PrivateFileName);

        try
        {
            using var rsa = RSA.Create(2048);
            var publicPem = rsa.ExportSubjectPublicKeyInfoPem();

            Directory.CreateDirectory(directory);
            File.WriteAllText(publicPath, publicPem);

            // La clé privée servira aux échanges signés ; elle n'est jamais publiée.
            if (!File.Exists(privatePath))
            {
                File.WriteAllText(privatePath, rsa.ExportPkcs8PrivateKeyPem());
            }

            return publicPem;
        }
        catch (Exception exception)
        {
            error = $"Impossible de créer la clé publique dans {directory} ({exception.Message}).";
            return null;
        }
    }

    private static bool IsPublicKeyPem(string pem)
        => pem.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)
            && pem.Contains("-----END PUBLIC KEY-----", StringComparison.Ordinal);
}
