using System.IO;
using System.Text;
using PromptFlow.Services;

namespace PromptFlow.Tests;

public sealed class ClipboardFileExportTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "promptflow-paste-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // A leftover temp folder must not fail the suite.
        }
    }

    [Theory]
    [InlineData("hello world", ".txt", "hello world.txt")]
    [InlineData("第一行\r\n第二行", ".md", "第一行.md")]
    [InlineData("  \t  ", ".txt", "剪贴板文本.txt")]
    [InlineData("a/b:c*d?e\"f<g>h|i", ".txt", "abcdefghi.txt")]
    [InlineData("report...", ".md", "report.md")]
    [InlineData("CON", ".txt", "_CON.txt")]
    [InlineData("con", ".md", "_con.md")]
    [InlineData("多    空格", ".txt", "多 空格.txt")]
    public void SuggestFileNameSanitizesTheHint(string hint, string extension, string expected)
    {
        Assert.Equal(expected, ClipboardFileExport.SuggestFileName(hint, extension));
    }

    [Fact]
    public void SuggestFileNameBoundsTheLength()
    {
        var name = ClipboardFileExport.SuggestFileName(new string('a', 400), ".txt");

        Assert.Equal(40 + ".txt".Length, name.Length);
        Assert.EndsWith(".txt", name, StringComparison.Ordinal);
    }

    [Fact]
    public void SuggestFileNameDoesNotSplitASurrogatePair()
    {
        // The cut would land between the two halves of the emoji, so the name stops one
        // char earlier instead of ending in a lone surrogate.
        var name = ClipboardFileExport.SuggestFileName(new string('a', 39) + "😀tail", ".md");

        Assert.Equal(39, name.Length - ".md".Length);
        Assert.DoesNotContain(name, character => char.IsSurrogate(character));
    }

    [Fact]
    public void ExportWritesTextWithABom()
    {
        var path = ClipboardFileExport.ExportTo(_directory, "中文内容\nline 2", ClipboardFileExport.TextExtension);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("中文内容\nline 2", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public void ExportWritesMarkdownWithoutABom()
    {
        var path = ClipboardFileExport.ExportTo(_directory, "# 标题\n\n正文", ClipboardFileExport.MarkdownExtension);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Encoding.UTF8.GetBytes("# 标题\n\n正文"), bytes);
        Assert.EndsWith(".md", path, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportNamesTheFileAfterTheEntryTitle()
    {
        var path = ClipboardFileExport.ExportTo(_directory, "{\"a\":1}", ClipboardFileExport.MarkdownExtension, "请求体");

        Assert.Equal("请求体.md", Path.GetFileName(path));
    }

    [Fact]
    public void ExportReusesTheFileWhenTheContentIsUnchanged()
    {
        var first = ClipboardFileExport.ExportTo(_directory, "same", ClipboardFileExport.TextExtension, "note");
        var second = ClipboardFileExport.ExportTo(_directory, "same", ClipboardFileExport.TextExtension, "note");

        Assert.Equal(first, second);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void ExportAddsASuffixWhenTheSameNameHoldsDifferentContent()
    {
        var first = ClipboardFileExport.ExportTo(_directory, "one", ClipboardFileExport.TextExtension, "note");
        var second = ClipboardFileExport.ExportTo(_directory, "two", ClipboardFileExport.TextExtension, "note");

        Assert.Equal("note.txt", Path.GetFileName(first));
        Assert.Equal("note-2.txt", Path.GetFileName(second));
        Assert.Equal("one", File.ReadAllText(first).TrimStart('\uFEFF'));
        Assert.Equal("two", File.ReadAllText(second).TrimStart('\uFEFF'));
    }

    [Fact]
    public void CleanupDeletesFilesPastRetentionAndKeepsRecentOnes()
    {
        var old = ClipboardFileExport.ExportTo(_directory, "old", ClipboardFileExport.TextExtension, "old");
        var recent = ClipboardFileExport.ExportTo(_directory, "recent", ClipboardFileExport.TextExtension, "recent");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));

        ClipboardFileExport.CleanupOldFiles(_directory, DateTime.UtcNow);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void CleanupCapsTheFolderAtTheOldestFiles()
    {
        for (var index = 0; index < 205; index++)
        {
            var path = Path.Combine(_directory, $"file-{index:D3}.txt");
            Directory.CreateDirectory(_directory);
            File.WriteAllText(path, "x");
            // Stagger the timestamps so "oldest first" is unambiguous.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-index));
        }

        ClipboardFileExport.CleanupOldFiles(_directory, DateTime.UtcNow);

        var remaining = Directory.GetFiles(_directory);
        Assert.Equal(200, remaining.Length);
        Assert.False(File.Exists(Path.Combine(_directory, "file-204.txt")));
        Assert.True(File.Exists(Path.Combine(_directory, "file-000.txt")));
    }
}
