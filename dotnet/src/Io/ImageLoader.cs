using System.Runtime.InteropServices;
using Avalonia;
using SkiaSharp;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace BackOffice.Io;

public static class ImageLoader
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".gif"] = "image/gif",
    };

    /// <summary>
    /// Data URI PNG neutre 480×270 (#1B212B), envoyé quand une image du business est
    /// introuvable : le contrat UMDD <c>image</c> exige un data URI.
    /// </summary>
    public const string PlaceholderDataUri =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAeAAAAEOCAIAAADe+FMwAAAC7klEQVR42u3UMQ0AAAgEsffBxIx/f7ggDE2q4IZL9QDwUCQAMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwbAoAEMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGsCgATBoAAwawKABMGgAgwbAoAEwaAAMGsCgATBoAAwawKABMGgAgwbAoAEwaACDBsCgATBoAAwawKABMGgAgwbAoAEwaAAMGgCDBjBoAAwawKABMGgAgwbAoAEMGgCDBsCgAQwaAIMGMGgADBoAgwYwaAAMGsCgATBoAAwawKABMGgAgwbAoAEwaACDBsCgAQwaAIMGMGgADBoAgwYwaAAMGsCgATBoAAwawKABMGgAgwbAoAEwaACDBsCgAQwaAIMGMGgADBrAoFUAMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwbAoAEMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBsCgATBoAIMGwKABDBoAgwYwaAAMGgCDBjBoAAwawKABMGgAgwbAoAEwaAAMGsCgATBoAAwawKABMGgAgwbAoAEwaACDBsCgATBoAAwawKABMGgAgwbAoAEMGgCDBsCgAQwaAIMGMGgADBoAgwYwaAAMGsCgATBoAAwawKABMGgAgwbAoAEMGgCDBsCgAQwaAIMGMGgADBoAgwYwaAAMGsCgATBoAAwawKABMGgAgwbAoAEMGgCDBsCgAQwaAIMGMGgADBrAoAEwaAAMGsCgATBoAIMGwKABMGgAgwbAoAEMGgCDBjBoCQAMGgCDBjBoAAwawKABMGgADBrAoAEwaACDBuDaAnQLu6bsd7p8AAAAAElFTkSuQmCC";

    public static bool IsDataUri(string? reference)
        => reference is not null && reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Chemin absolu utilisable pour la lecture (data URI et chemins absolus rendus tels quels).
    /// Si le chemin relatif n'existe pas, on tente le dossier parent : c'est ce qui permet à
    /// data/business.json de référencer assets/... situé à la racine du dépôt.
    /// </summary>
    public static string? ResolveForRead(string? reference, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        return IsDataUri(reference) ? reference : ResolveFile(reference, baseDir);
    }

    public static bool Exists(string? reference, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        if (IsDataUri(reference))
        {
            var comma = reference.IndexOf(',');
            if (comma < 0)
            {
                return false;
            }

            try
            {
                return Convert.FromBase64String(reference[(comma + 1)..]).Length > 0;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        return File.Exists(ResolveFile(reference, baseDir));
    }

    /// <summary>Charge une image référencée par un chemin (relatif à baseDir) ou un data URI base64.</summary>
    public static Bitmap? Load(string? reference, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        try
        {
            if (IsDataUri(reference))
            {
                var comma = reference.IndexOf(',');
                if (comma < 0)
                {
                    return null;
                }

                var bytes = Convert.FromBase64String(reference[(comma + 1)..]);
                if (bytes.Length == 0)
                {
                    return null;
                }

                using var memory = new MemoryStream(bytes);
                return new Bitmap(memory);
            }

            var path = ResolveFile(reference, baseDir);
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Taille base64 maximale d'une image embarquée dans un message MQTT : au-delà,
    /// le broker peut refuser le message (la BP n'arrive alors jamais à SERV-Coop).
    /// </summary>
    public const int MaxEmbeddedLength = 300_000;

    /// <summary>
    /// Data URI du contrat UMDD <c>image</c> : l'image d'origine si elle est assez
    /// petite, sinon une version réduite en PNG sous <see cref="MaxEmbeddedLength"/>.
    /// </summary>
    public static string? ToContractDataUri(
        string? reference,
        string baseDir,
        int maxWidth,
        int maxHeight)
    {
        var resolved = ResolveForRead(reference, baseDir);
        if (resolved is null)
        {
            return null;
        }

        var direct = ToDataUri(resolved);
        if (direct is not null && direct.Length <= MaxEmbeddedLength)
        {
            return direct;
        }

        return ResizeToDataUri(resolved, maxWidth, maxHeight);
    }

    private static string? ResizeToDataUri(string reference, int maxWidth, int maxHeight)
    {
        try
        {
            using var source = Decode(reference);
            if (source is null || source.Width == 0 || source.Height == 0)
            {
                return null;
            }

            var scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
            if (scale > 1)
            {
                scale = 1;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                var height = Math.Max(1, (int)Math.Round(source.Height * scale));

                using var resized = source.Resize(
                    new SKImageInfo(width, height), SKFilterQuality.Medium);
                if (resized is null)
                {
                    return null;
                }

                using var image = SKImage.FromBitmap(resized);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                if (data is null)
                {
                    return null;
                }

                var uri = $"data:image/png;base64,{Convert.ToBase64String(data.ToArray())}";
                if (uri.Length <= MaxEmbeddedLength)
                {
                    return uri;
                }

                scale /= 2;
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static SKBitmap? Decode(string reference)
    {
        if (IsDataUri(reference))
        {
            var comma = reference.IndexOf(',');
            if (comma < 0)
            {
                return null;
            }

            var bytes = Convert.FromBase64String(reference[(comma + 1)..]);
            using var memory = new MemoryStream(bytes);
            return SKBitmap.Decode(memory);
        }

        return File.Exists(reference) ? SKBitmap.Decode(reference) : null;
    }

    /// <summary>Convertit un fichier image en data URI base64 (null si illisible).</summary>
    public static string? ToDataUri(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        if (IsDataUri(reference))
        {
            return reference;
        }

        try
        {
            if (!File.Exists(reference))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(reference);
            if (bytes.Length == 0)
            {
                return null;
            }

            var mime = MimeTypes.TryGetValue(Path.GetExtension(reference), out var known)
                ? known
                : "application/octet-stream";
            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Image neutre utilisée quand la référence est absente ou introuvable.</summary>
    public static Bitmap Placeholder(int width, int height)
    {
        var pixelWidth = Math.Max(1, width);
        var pixelHeight = Math.Max(1, height);
        var bitmap = new WriteableBitmap(
            new PixelSize(pixelWidth, pixelHeight),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var buffer = bitmap.Lock())
        {
            var pixels = new byte[buffer.RowBytes * pixelHeight];
            for (var offset = 0; offset + 3 < pixels.Length; offset += 4)
            {
                pixels[offset] = 0x2B;     // bleu  (#1B212B)
                pixels[offset + 1] = 0x21; // vert
                pixels[offset + 2] = 0x1B; // rouge
                pixels[offset + 3] = 0xFF; // alpha
            }

            Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);
        }

        return bitmap;
    }

    private static string ResolveFile(string reference, string baseDir)
    {
        if (Path.IsPathRooted(reference))
        {
            return reference;
        }

        var direct = Path.GetFullPath(Path.Combine(baseDir, reference));
        if (File.Exists(direct))
        {
            return direct;
        }

        try
        {
            var parent = Path.GetFullPath(Path.Combine(baseDir, "..", reference));
            if (File.Exists(parent))
            {
                return parent;
            }
        }
        catch (Exception)
        {
            // Chemin impossible à normaliser : on garde la résolution directe.
        }

        return direct;
    }
}
