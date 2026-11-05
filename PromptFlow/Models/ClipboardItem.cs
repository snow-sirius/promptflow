namespace PromptFlow.Models;

public sealed record ClipboardItem
{
    public long Id { get; init; }
    public string? TextContent { get; set; }
    public string? HtmlContent { get; set; }
    public string? RtfContent { get; set; }
    public byte[]? ImagePng { get; set; }
    public bool HasImage { get; set; }
    public string? ExtraFormatsJson { get; set; }
    public string DisplayText { get; set; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime LastCopiedAt { get; set; }
    public DateTime LocalLastCopiedAt => LastCopiedAt.ToLocalTime();
    public bool IsFavorite { get; set; }
    public int? SortOrder { get; set; }

    public string Preview => string.IsNullOrWhiteSpace(DisplayText)
        ? (TextContent ?? (ImagePng is not null ? "图片" : "无文本内容"))
        : DisplayText;

    /// <summary>列表查询中统计的正文字符数（不含换行），避免为了字数把整段正文读进列表。</summary>
    public int TextLength { get; init; }

    /// <summary>列表查询中统计的图片字节数：SQLite 只取长度，不读图片内容。</summary>
    public long ImageSize { get; init; }

    public string TextLengthText => TextLength > 0 ? $"{TextLength:N0} 字" : string.Empty;

    /// <summary>时间后面的那条补充信息：文字词条显示字数，图片词条显示文件大小。</summary>
    public string MetaText => HasImage
        ? (ImageSize > 0 ? FormatByteSize(ImageSize) : string.Empty)
        : TextLengthText;

    public bool HasMetaText => MetaText.Length > 0;

    private static string FormatByteSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.#} GB"
    };
}
