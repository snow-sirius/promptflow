using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PromptFlow.Services;

public sealed class TranslationException : Exception
{
    public TranslationException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Talks to the anonymous Edge translation endpoint that the browser's built-in
/// translator uses. It needs no key, no cookie and no token: the request body is a
/// JSON array of texts and the response carries one translation per element in the
/// same order, which is exactly what line-by-line preview translation needs.
///
/// Only this provider is used on purpose. Falling back to a second service on
/// failure would silently send clipboard content to a different operator than the
/// one the user expects.
/// </summary>
public sealed class TranslationService
{
    private const int MaxRequestChars = 3800;
    private const int MaxLinesPerRequest = 25;
    private const int MaxCacheEntries = 800;

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);

    public static TranslationService Shared { get; } = new();

    public TranslationService() : this(SharedHttp) { }

    public TranslationService(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    /// <summary>Canonical target codes: the endpoint accepts zh-Hans/zh-Hant and plain language codes.</summary>
    public static string NormalizeTarget(string? language)
    {
        var code = (language ?? string.Empty).Trim().Replace('_', '-');
        if (code.Length == 0 || code.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "zh-Hans";
        var lower = code.ToLowerInvariant();
        return lower switch
        {
            "zh" or "zh-cn" or "zh-sg" or "zh-hans" or "zh-chs" => "zh-Hans",
            "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" or "zh-cht" => "zh-Hant",
            "en" or "en-us" or "en-gb" => "en",
            _ => code
        };
    }

    /// <summary>
    /// Picks the language a Chinese user most likely wants: Chinese content goes to
    /// English, everything else to Simplified Chinese. Used as the one-click default.
    /// </summary>
    public static string DetectTarget(string? text)
    {
        var cjk = 0;
        var latin = 0;
        foreach (var ch in text ?? string.Empty)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF') cjk++;
            else if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z') latin++;
        }
        var total = cjk + latin;
        return total > 0 && cjk / (double)total >= 0.35 ? "en" : "zh-Hans";
    }

    /// <summary>
    /// Translates one entry line by line. The returned array is aligned with
    /// <paramref name="lines"/>: blank lines stay empty, so callers can insert each
    /// translation directly under its source line.
    /// </summary>
    public async Task<string[]> TranslateLinesAsync(IReadOnlyList<string> lines, string targetLanguage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var target = NormalizeTarget(targetLanguage);
        var result = new string[lines.Count];

        // Every unit is one chunk that fits into a single request. A source line can
        // produce several units when it is longer than the request budget; the chunks
        // are concatenated again below so the caller still sees one line per line.
        var units = new List<Unit>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(line)) { result[i] = string.Empty; continue; }
            if (TryReadCache(target, line, out var cached)) { result[i] = cached; continue; }
            var chunkIndex = 0;
            var chunks = SplitLine(line, MaxRequestChars - 200).ToArray();
            foreach (var chunk in chunks)
                units.Add(new Unit(i, chunkIndex++, chunk, chunks.Length == 1));
        }

        var batches = new List<List<Unit>>();
        List<Unit>? current = null;
        var currentChars = 0;
        foreach (var unit in units)
        {
            if (current is null || current.Count >= MaxLinesPerRequest || currentChars + unit.Text.Length > MaxRequestChars)
            {
                current = new List<Unit>();
                batches.Add(current);
                currentChars = 0;
            }
            current.Add(unit);
            currentChars += unit.Text.Length;
        }

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var translated = await RequestAsync(batch.Select(unit => unit.Text).ToArray(), target, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].Translation = translated[i];
                if (batch[i].ChunkIndex == 0 && batch[i].IsWholeLine) StoreCache(target, batch[i].Text, translated[i]);
            }
        }

        // Reassemble chunks per source line, preserving their original order.
        foreach (var group in units.GroupBy(unit => unit.LineIndex))
            result[group.Key] = string.Concat(group.OrderBy(unit => unit.ChunkIndex).Select(unit => unit.Translation));

        return result;
    }

    public async Task<string> TranslateTextAsync(string text, string targetLanguage, CancellationToken cancellationToken = default)
    {
        var lines = SplitLines(text ?? string.Empty);
        var translated = await TranslateLinesAsync(lines, targetLanguage, cancellationToken).ConfigureAwait(false);
        return string.Join("\n", translated);
    }

    private async Task<string[]> RequestAsync(string[] texts, string target, CancellationToken cancellationToken)
    {
        var url = "https://edge.microsoft.com/translate/translatetext?to=" + Uri.EscapeDataString(target) + "&isEnterpriseClient=false";
        using var content = new StringContent(JsonSerializer.Serialize(texts, JsonOptions), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TranslationException("翻译超时，请稍后再试");
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException("无法连接微软翻译服务，请检查网络", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new TranslationException($"翻译服务返回 HTTP {(int)response.StatusCode}，请稍后再试");

            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != texts.Length)
                    throw new TranslationException("翻译服务返回的数据不完整，请稍后再试");

                var output = new string[texts.Length];
                for (var i = 0; i < texts.Length; i++)
                {
                    output[i] = texts[i];
                    if (root[i].TryGetProperty("translations", out var translations) &&
                        translations.ValueKind == JsonValueKind.Array && translations.GetArrayLength() > 0 &&
                        translations[0].TryGetProperty("text", out var textElement) &&
                        textElement.GetString() is { Length: > 0 } value)
                    {
                        output[i] = value;
                    }
                }
                return output;
            }
            catch (JsonException ex)
            {
                throw new TranslationException("翻译服务返回了无法解析的内容", ex);
            }
        }
    }

    private bool TryReadCache(string target, string text, out string translation)
    {
        translation = string.Empty;
        return _cache.TryGetValue(CacheKey(target, text), out translation!);
    }

    private void StoreCache(string target, string text, string translation)
    {
        if (translation.Length == 0) return;
        if (_cache.Count >= MaxCacheEntries) _cache.Clear();
        _cache[CacheKey(target, text)] = translation;
    }

    private static string CacheKey(string target, string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return target + "|" + Convert.ToHexString(hash);
    }

    /// <summary>Splits a long line on a whitespace boundary when possible, never inside a surrogate pair.</summary>
    internal static IEnumerable<string> SplitLine(string line, int limit)
    {
        if (line.Length <= limit) { yield return line; yield break; }
        var start = 0;
        while (start < line.Length)
        {
            var length = Math.Min(limit, line.Length - start);
            if (start + length < line.Length)
            {
                var boundary = -1;
                for (var i = start + length - 1; i > start + limit / 2; i--)
                {
                    if (char.IsWhiteSpace(line[i]) || char.IsPunctuation(line[i])) { boundary = i + 1; break; }
                }
                if (boundary > start) length = boundary - start;
                if (length > 0 && char.IsHighSurrogate(line[start + length - 1])) length--;
                if (length <= 0) length = Math.Min(limit, line.Length - start);
            }
            yield return line.Substring(start, length);
            start += length;
        }
    }

    internal static string[] SplitLines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return client;
    }

    private sealed class Unit
    {
        public Unit(int lineIndex, int chunkIndex, string text, bool isWholeLine)
        {
            LineIndex = lineIndex;
            ChunkIndex = chunkIndex;
            Text = text;
            IsWholeLine = isWholeLine;
        }

        public int LineIndex { get; }
        public int ChunkIndex { get; }
        public string Text { get; }
        public string Translation { get; set; } = string.Empty;
        public bool IsWholeLine { get; }
    }
}
