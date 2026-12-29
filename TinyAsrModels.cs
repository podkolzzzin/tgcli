using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TgCli;

internal static class TinyAsrModels
{
    private const string BundledPack = "en-ru-uk.tzf.gz";
    private static readonly HttpClient Client = new();
    private static readonly Catalog Models = ReadCatalog();
    private static readonly Dictionary<string, (string Pack, string Code)> Languages = BuildLanguages();

    public static bool SupportsLanguage(string language) => Languages.ContainsKey(language);

    public static readonly string DetectionCandidates = string.Join(',', Languages.Values.Select(value => value.Code).Distinct());

    public static (string Pack, string Code) Select(string language) => Languages[language];

    public static byte[] ReadBundled(string directory, string file)
    {
        using var input = File.OpenRead(Path.Combine(directory, file));
        return Decompress(input);
    }

    public static async Task<byte[]> ReadPackAsync(string directory, string pack, CancellationToken cancellationToken)
    {
        if (pack == BundledPack)
            return ReadBundled(directory, pack);

        var entry = Models.Files[pack];
        var cache = Path.Combine(Path.GetDirectoryName(directory)!, "tinyasr-models", Models.Revision);
        Directory.CreateDirectory(cache);
        var path = Path.Combine(cache, pack);
        var bytes = new byte[entry.Size];
        if (File.Exists(path))
        {
            await using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (existing.Length == bytes.Length)
            {
                await existing.ReadExactlyAsync(bytes, cancellationToken);
                if (MatchesHash(bytes, entry.Sha256))
                    return Decompress(new MemoryStream(bytes, writable: false));
            }
        }

        var url = $"https://huggingface.co/TelegramMessenger/TinyASR/resolve/{Models.Revision}/models/{pack}";
        try
        {
            using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            await content.ReadExactlyAsync(bytes, cancellationToken);
            var extra = new byte[1];
            if (await content.ReadAsync(extra, cancellationToken) != 0 || !MatchesHash(bytes, entry.Sha256))
                throw new InvalidOperationException($"TinyASR package '{pack}' failed checksum verification.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Could not download the TinyASR package '{pack}'. First use of this language requires access to Hugging Face.", ex);
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }

        return Decompress(new MemoryStream(bytes, writable: false));
    }

    private static bool MatchesHash(byte[] data, string hash) =>
        Convert.ToHexString(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static byte[] Decompress(Stream input)
    {
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static Catalog ReadCatalog()
    {
        using var stream = typeof(TinyAsrModels).Assembly.GetManifestResourceStream("TgCli.Transcription.TinyAsrModels")
            ?? throw new InvalidOperationException("Missing TinyASR model catalog.");
        return JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private static Dictionary<string, (string Pack, string Code)> BuildLanguages()
    {
        var languages = new Dictionary<string, (string Pack, string Code)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, pack) in Models.Files)
            foreach (var code in pack.Languages)
                languages.Add(code, (name, code));

        languages.Add("zh", languages["zh-Hans"]);
        languages.Add("uz", languages["uz-Latn"]);
        languages.Add("no", languages["no-Bokmål"]);
        languages.Add("nn", languages["no-Nynorsk"]);
        languages.Add("nb", languages["no-Bokmål"]);
        languages.Add("kmr", languages["ku-Kurmanji"]);
        languages.Add("ckb", languages["ku-Sorani"]);
        return languages;
    }

    private sealed record Catalog(string Revision, Dictionary<string, ModelFile> Files);
    private sealed record ModelFile(string Sha256, int Size, string[] Languages);
}
