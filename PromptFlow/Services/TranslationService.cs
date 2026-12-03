using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PromptFlow.Services;

public enum TranslationProvider
{
    Edge,
    Google,
    MyMemory
}

public sealed class TranslationException : Exception
{
    public TranslationException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Talks to the anonymous, key-less translation endpoints used by browsers. All
/// three providers accept plain text and need no account; only the request shape
/// differs. Edge accepts a JSON array (one translation per element), Google takes a
/// single form field per request and returns sentence fragments, MyMemory takes a
/// query string and is limited to about 500 characters per call.
///
/// A failure never falls back to another provider on its own: the user picked the
/// engine in Settings, and clipboard content must not silently be sent to a
/// different operator.
/// </summary>
public sealed class TranslationService
{
    private const int EdgeMaxChars = 3800;
    private const int EdgeMaxLines = 25;
    private const int GoogleMaxChars = 4500;
    private const int MyMemoryMaxChars = 480;
    private const int MaxCacheEntries = 800;

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);

    public static TranslationService Shared { get; } = new();

    public TranslationService() : this(SharedHttp) { }

    public TranslationService(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    public static TranslationProvider ParseProvider(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "google" => TranslationProvider.Google,
        "mymemory" or "my-memory" or "my_memory" => TranslationProvider.MyMemory,
        _ => TranslationProvider.Edge
    };

    public static string ProviderName(TranslationProvider provider) => provider switch
    {
        TranslationProvider.Google => "Google 翻译",
        TranslationProvider.MyMemory => "MyMemory",
        _ => "Microsoft Edge"
    };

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
    /// English, everything else to Simplified Chinese. Used when Settings leaves the
    /// target on "auto".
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
    public async Task<string[]> TranslateLinesAsync(
        IReadOnlyList<string> lines,
        string targetLanguage,
        TranslationProvider provider = TranslationProvider.Edge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var requested = (targetLanguage ?? string.Empty).Trim();
        var target = string.IsNullOrEmpty(requested) || requested.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? DetectTarget(string.Join("\n", lines))
            : NormalizeTarget(requested);
        var result = new string[lines.Count];

        var chunkLimit = provider switch
        {
            TranslationProvider.Google => GoogleMaxChars,
            TranslationProvider.MyMemory => MyMemoryMaxChars,
            _ => EdgeMaxChars - 200
        };

        // Every unit is one chunk that fits into a single request. A source line can
        // produce several units when it is longer than the request budget; the chunks
        // are concatenated again below so the caller still sees one line per line.
        var units = new List<Unit>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(line)) { result[i] = string.Empty; continue; }
            if (TryReadCache(provider, target, line, out var cached)) { result[i] = cached; continue; }
            var chunks = SplitLine(line, chunkLimit).ToArray();
            for (var c = 0; c < chunks.Length; c++)
                units.Add(new Unit(i, c, chunks[c], chunks.Length == 1));
        }

        if (provider == TranslationProvider.Edge)
            await TranslateEdgeAsync(units, target, cancellationToken).ConfigureAwait(false);
        else
            await TranslatePerLineAsync(units, target, provider, cancellationToken).ConfigureAwait(false);

        // Reassemble chunks per source line, preserving their original order.
        foreach (var group in units.GroupBy(unit => unit.LineIndex))
            result[group.Key] = string.Concat(group.OrderBy(unit => unit.ChunkIndex).Select(unit => unit.Translation));

        return result;
    }

    public async Task<string> TranslateTextAsync(string text, string targetLanguage, TranslationProvider provider = TranslationProvider.Edge, CancellationToken cancellationToken = default)
    {
        var lines = SplitLines(text ?? string.Empty);
        var translated = await TranslateLinesAsync(lines, targetLanguage, provider, cancellationToken).ConfigureAwait(false);
        return string.Join("\n", translated);
    }

    private async Task TranslateEdgeAsync(List<Unit> units, string target, CancellationToken cancellationToken)
    {
        var batches = new List<List<Unit>>();
        List<Unit>? current = null;
        var currentChars = 0;
        foreach (var unit in units)
        {
            if (current is null || current.Count >= EdgeMaxLines || currentChars + unit.Text.Length > EdgeMaxChars)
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
            var translated = await RequestEdgeAsync(batch.Select(unit => unit.Text).ToArray(), target, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].Translation = translated[i];
                if (batch[i].ChunkIndex == 0 && batch[i].IsWholeLine) StoreCache(TranslationProvider.Edge, target, batch[i].Text, translated[i]);
            }
        }
    }

    private async Task TranslatePerLineAsync(List<Unit> units, string target, TranslationProvider provider, CancellationToken cancellationToken)
    {
        foreach (var unit in units)
        {
            cancellationToken.ThrowIfCancellationRequested();
            unit.Translation = provider == TranslationProvider.Google
                ? await RequestGoogleAsync(unit.Text, target, cancellationToken).ConfigureAwait(false)
                : await RequestMyMemoryAsync(unit.Text, target, cancellationToken).ConfigureAwait(false);
            if (unit.IsWholeLine) StoreCache(provider, target, unit.Text, unit.Translation);
        }
    }

    private async Task<string[]> RequestEdgeAsync(string[] texts, string target, CancellationToken cancellationToken)
    {
        var url = "https://edge.microsoft.com/translate/translatetext?to=" + Uri.EscapeDataString(target) + "&isEnterpriseClient=false";
        using var content = new StringContent(JsonSerializer.Serialize(texts, JsonOptions), Encoding.UTF8, "application/json");
        var raw = await SendAsync(() => _http.PostAsync(url, content, cancellationToken), cancellationToken).ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != texts.Length)
                throw new TranslationException("翻译服务返回的数据不完整，请稍后再试");

            var output = new string[texts.Length];
            for (var i = 0; i < texts.Length; i++)
            {
                output[i] = string.Empty;
                if (root[i].ValueKind == JsonValueKind.Object &&
                    root[i].TryGetProperty("translations", out var translations) &&
                    translations.ValueKind == JsonValueKind.Array && translations.GetArrayLength() > 0 &&
                    translations[0].ValueKind == JsonValueKind.Object &&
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

    private async Task<string> RequestGoogleAsync(string text, string target, CancellationToken cancellationToken)
    {
        // Google answers with one array per sentence: [[["译文","原文",...],...], null, "en", ...].
        var url = "https://translate.googleapis.com/translate_a/single";
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("client", "gtx"),
            new KeyValuePair<string, string>("sl", "auto"),
            new KeyValuePair<string, string>("tl", ProviderTarget(TranslationProvider.Google, target)),
            new KeyValuePair<string, string>("dt", "t"),
            new KeyValuePair<string, string>("q", text)
        });
        var raw = await SendAsync(() => _http.PostAsync(url, content, cancellationToken), cancellationToken).ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
                throw new TranslationException("翻译服务返回了无法解析的内容");

            var builder = new StringBuilder();
            foreach (var segment in root[0].EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0 &&
                    segment[0].ValueKind == JsonValueKind.String)
                {
                    builder.Append(segment[0].GetString());
                }
            }
            if (builder.Length == 0) throw new TranslationException("翻译服务没有返回译文");
            return builder.ToString();
        }
        catch (JsonException ex)
        {
            throw new TranslationException("翻译服务返回了无法解析的内容", ex);
        }
    }

    private async Task<string> RequestMyMemoryAsync(string text, string target, CancellationToken cancellationToken)
    {
        var langPair = "Autodetect|" + ProviderTarget(TranslationProvider.MyMemory, target);
        var url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text) + "&langpair=" + Uri.EscapeDataString(langPair);
        var raw = await SendAsync(() => _http.GetAsync(url, cancellationToken), cancellationToken).ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.TryGetProperty("responseStatus", out var status) && status.ValueKind == JsonValueKind.Number && status.GetInt32() != 200)
                throw new TranslationException("MyMemory 暂时不可用，请改用其它翻译引擎");
            if (root.TryGetProperty("quotaFinished", out var quota) && quota.ValueKind == JsonValueKind.True)
                throw new TranslationException("MyMemory 今日免费额度已用完，请改用其它翻译引擎");
            if (!root.TryGetProperty("responseData", out var data) || !data.TryGetProperty("translatedText", out var translated))
                throw new TranslationException("翻译服务返回了无法解析的内容");

            var value = WebUtility.HtmlDecode(translated.GetString() ?? string.Empty).Trim();
            if (value.Length == 0) throw new TranslationException("翻译服务没有返回译文");
            if (value.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("QUERY LENGTH LIMIT", StringComparison.OrdinalIgnoreCase))
                throw new TranslationException("MyMemory 暂时不可用，请改用其它翻译引擎");
            return value;
        }
        catch (JsonException ex)
        {
            throw new TranslationException("翻译服务返回了无法解析的内容", ex);
        }
    }

    private async Task<string> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await send().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TranslationException("翻译超时，请稍后再试");
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException("无法连接翻译服务，请检查网络或代理设置", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new TranslationException($"翻译服务返回 HTTP {(int)response.StatusCode}，请稍后再试");
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ProviderTarget(TranslationProvider provider, string target) => provider switch
    {
        TranslationProvider.Google or TranslationProvider.MyMemory => target switch
        {
            "zh-Hans" => "zh-CN",
            "zh-Hant" => "zh-TW",
            _ => target
        },
        _ => target
    };

    private bool TryReadCache(TranslationProvider provider, string target, string text, out string translation)
    {
        translation = string.Empty;
        return _cache.TryGetValue(CacheKey(provider, target, text), out translation!);
    }

    private void StoreCache(TranslationProvider provider, string target, string text, string translation)
    {
        if (translation.Length == 0) return;
        if (_cache.Count >= MaxCacheEntries) _cache.Clear();
        _cache[CacheKey(provider, target, text)] = translation;
    }

    private static string CacheKey(TranslationProvider provider, string target, string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return provider + "|" + target + "|" + Convert.ToHexString(hash);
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
