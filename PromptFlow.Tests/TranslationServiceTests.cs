using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PromptFlow.Services;

namespace PromptFlow.Tests;

public class TranslationServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _responder;

        public StubHandler(Func<string, HttpResponseMessage> responder) => _responder = responder;

        public List<string> Bodies { get; } = new();
        public List<string> Urls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            Urls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return _responder(body);
        }
    }

    private static HttpResponseMessage Echo(string body)
    {
        var input = JsonSerializer.Deserialize<string[]>(body) ?? [];
        var payload = input
            .Select(text => new { translations = new[] { new { text = "译:" + text, to = "zh-Hans" } } })
            .ToArray();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private static TranslationService Create(Func<string, HttpResponseMessage> responder, out StubHandler handler)
    {
        handler = new StubHandler(responder);
        return new TranslationService(new HttpClient(handler));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task Keeps_lines_aligned_and_leaves_blank_lines_empty()
    {
        var service = Create(Echo, out var handler);

        var result = await service.TranslateLinesAsync(["alpha", "", "  ", "beta"], "zh-CN");

        Assert.Equal(["译:alpha", "", "", "译:beta"], result);
        Assert.Single(handler.Bodies);
        Assert.Contains("to=zh-Hans", handler.Urls[0]);
    }

    [Fact]
    public async Task Splits_requests_by_line_count()
    {
        var service = Create(Echo, out var handler);
        var lines = Enumerable.Range(1, 60).Select(index => "line-" + index).ToArray();

        var result = await service.TranslateLinesAsync(lines, "zh-Hans");

        Assert.Equal(3, handler.Bodies.Count);
        foreach (var body in handler.Bodies)
            Assert.InRange(JsonSerializer.Deserialize<string[]>(body)!.Length, 1, 25);
        Assert.Equal("译:line-1", result[0]);
        Assert.Equal("译:line-60", result[59]);
    }

    [Fact]
    public async Task Reuses_cached_translations()
    {
        var service = Create(Echo, out var handler);

        await service.TranslateLinesAsync(["repeat me"], "zh-Hans");
        var second = await service.TranslateLinesAsync(["repeat me"], "zh-Hans");

        Assert.Single(handler.Bodies);
        Assert.Equal("译:repeat me", second[0]);
    }

    [Fact]
    public async Task Splits_a_line_longer_than_one_request()
    {
        var service = Create(body =>
        {
            var input = JsonSerializer.Deserialize<string[]>(body)!;
            var payload = input.Select(text => new { translations = new[] { new { text = text.ToUpperInvariant(), to = "en" } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        }, out var handler);
        var line = new string('a', 5000);

        var result = await service.TranslateLinesAsync([line], "en");

        Assert.True(handler.Bodies.Count > 1);
        Assert.Equal(line.ToUpperInvariant(), result[0]);
    }

    [Fact]
    public async Task Reports_http_failures()
    {
        var service = Create(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests), out _);

        var error = await Assert.ThrowsAsync<TranslationException>(() => service.TranslateLinesAsync(["hello"], "zh-Hans"));
        Assert.Contains("429", error.Message);
    }

    [Fact]
    public async Task Rejects_incomplete_responses()
    {
        var service = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }, out _);

        await Assert.ThrowsAsync<TranslationException>(() => service.TranslateLinesAsync(["a", "b"], "zh-Hans"));
    }

    [Theory]
    [InlineData("zh", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh_TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("en-US", "en")]
    [InlineData("auto", "zh-Hans")]
    [InlineData("ja", "ja")]
    public void Normalizes_language_codes(string input, string expected)
        => Assert.Equal(expected, TranslationService.NormalizeTarget(input));

    [Theory]
    [InlineData("这段内容需要翻译成英文", "en")]
    [InlineData("This sentence should become Chinese.", "zh-Hans")]
    [InlineData("", "zh-Hans")]
    public void Detects_the_default_target(string text, string expected)
        => Assert.Equal(expected, TranslationService.DetectTarget(text));

    [Fact]
    public async Task TranslateText_returns_newline_joined_translation()
    {
        var service = Create(Echo, out _);

        var result = await service.TranslateTextAsync("one\ntwo", "zh-Hans");

        Assert.Equal("译:one\n译:two", result);
    }

    [Theory]
    [InlineData("edge", TranslationProvider.Edge)]
    [InlineData("Google", TranslationProvider.Google)]
    [InlineData("my-memory", TranslationProvider.MyMemory)]
    [InlineData("unknown", TranslationProvider.Edge)]
    [InlineData(null, TranslationProvider.Edge)]
    public void Parses_the_configured_provider(string? value, TranslationProvider expected)
        => Assert.Equal(expected, TranslationService.ParseProvider(value));

    [Fact]
    public async Task Google_provider_uses_its_endpoint_and_joins_sentence_fragments()
    {
        var service = Create(_ => Json("[[[\"你好\",\"Hello\",null,null,10],[\"世界\",\" world\",null,null,10]],null,\"en\"]"), out var handler);

        var result = await service.TranslateLinesAsync(["Hello world"], "zh-CN", TranslationProvider.Google);

        Assert.Equal("你好世界", result[0]);
        Assert.Contains("translate.googleapis.com", handler.Urls[0]);
        Assert.Contains("tl=zh-CN", handler.Bodies[0]);
        Assert.Contains("q=Hello+world", handler.Bodies[0]);
    }

    [Fact]
    public async Task Google_provider_maps_traditional_chinese_to_zh_tw()
    {
        var service = Create(_ => Json("[[[\"你好\",\"Hello\",null,null,10]]]"), out var handler);

        await service.TranslateLinesAsync(["Hello"], "zh-Hant", TranslationProvider.Google);

        Assert.Contains("tl=zh-TW", handler.Bodies[0]);
    }

    [Fact]
    public async Task MyMemory_provider_decodes_entities_and_auto_detects_the_source()
    {
        var service = Create(_ => Json("{\"responseData\":{\"translatedText\":\"你好 &amp; 世界\"},\"responseStatus\":200}"), out var handler);

        var result = await service.TranslateLinesAsync(["Hello & world"], "zh-CN", TranslationProvider.MyMemory);

        Assert.Equal("你好 & 世界", result[0]);
        Assert.Contains("api.mymemory.translated.net", handler.Urls[0]);
        Assert.Contains("langpair=Autodetect|zh-CN", Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Fact]
    public async Task MyMemory_provider_reports_an_exhausted_quota()
    {
        var service = Create(_ => Json("{\"responseData\":{\"translatedText\":\"\"},\"responseStatus\":200,\"quotaFinished\":true}"), out _);

        var error = await Assert.ThrowsAsync<TranslationException>(
            () => service.TranslateLinesAsync(["Hello"], "zh-CN", TranslationProvider.MyMemory));
        Assert.Contains("额度", error.Message);
    }

    [Fact]
    public async Task Providers_do_not_share_cached_lines()
    {
        var service = Create(_ => Json("[[[\"你好\",\"Hello\",null,null,10]]]"), out var handler);

        await service.TranslateLinesAsync(["Hello"], "zh-CN", TranslationProvider.Edge);
        await service.TranslateLinesAsync(["Hello"], "zh-CN", TranslationProvider.Google);

        Assert.Equal(2, handler.Urls.Count);
    }
}
