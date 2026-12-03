using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using PromptFlow.Services;
// The project enables both WPF and Windows Forms, which makes several short type
// names ambiguous; pin the WPF ones.
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace PromptFlow.Controls;

public sealed class TranslationRequestedEventArgs : EventArgs
{
    public TranslationRequestedEventArgs(IReadOnlyList<string> lines, string targetLanguage, TranslationProvider provider)
    {
        Lines = lines;
        TargetLanguage = targetLanguage;
        Provider = provider;
    }

    public IReadOnlyList<string> Lines { get; }
    public string TargetLanguage { get; }
    public TranslationProvider Provider { get; }
}

public sealed class CopyRequestedEventArgs : EventArgs
{
    public CopyRequestedEventArgs(string text, int lineCount)
    {
        Text = text;
        LineCount = lineCount;
    }

    public string Text { get; }
    public int LineCount { get; }
}

/// <summary>
/// Body of the hover preview for text entries, with an optional line-by-line
/// translation.
///
/// Every source line is rendered on its own, and a translation is inserted directly
/// below its line, so the panel reads as "original, translation, original, ...".
/// Only translated lines take part in selection: the source TextBlocks are not
/// hit-testable, and a drag that crosses an original line keeps extending over the
/// translated lines only. That makes it possible to select two translations that
/// belong to different source lines and copy them without the originals.
/// </summary>
public sealed class TranslationPreview : Grid
{
    private const int MaxLines = 400;
    private const int MaxChars = 20000;
    private const double CompactScrollHeight = 142;
    private const double ExpandedScrollHeight = 274;
    private const double FooterHeight = 26;

    private static readonly Brush SourceBrush = new SolidColorBrush(Color.FromRgb(0x93, 0xA3, 0xB8));
    private static readonly Brush NoticeBrush = new SolidColorBrush(Color.FromRgb(0x9F, 0xB3, 0xCB));
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0x9A, 0x9A));
    // Selection is painted by the control itself: a read-only TextBox that never
    // takes focus does not render its own selection, so the highlight rectangles are
    // drawn under the text and the copied text is taken from the same spans.
    private static readonly Brush SelectionBrush = new SolidColorBrush(Color.FromArgb(0x8C, 0x3E, 0x93, 0xA6));

    private readonly ScrollViewer _scroll;
    private readonly StackPanel _linePanel;
    private readonly Canvas _highlightLayer;
    private readonly Button _translateButton;
    private readonly Button _engineButton;
    private readonly Button _languageButton;
    private readonly TextBlock _notice;
    private readonly string? _configuredTarget;
    private TranslationProvider _provider;
    private string? _targetOverride;
    private static readonly Style TranslateButtonStyle = BuildTranslateButtonStyle();
    private static readonly Style FooterButtonStyle = BuildFooterButtonStyle();
    private readonly List<string> _lines = new();
    private readonly List<TextBox> _boxes = new();
    private List<string> _translationTexts = new();
    private SelectionSpan[]? _spans;
    private TextBox? _anchorBox;
    private TextBox? _focusBox;
    private int _anchorIndex;
    private int _focusIndex;
    private bool _selecting;
    private bool _busy;
    private bool _translated;
    private bool _truncated;
    private ContextMenu? _menu;
    private DispatcherTimer? _noticeTimer;

    public TranslationPreview(string text, string? targetLanguage = null, TranslationProvider provider = TranslationProvider.Edge)
    {
        Background = Brushes.Transparent;
        Focusable = true;
        FocusVisualStyle = null;
        _configuredTarget = targetLanguage;
        _provider = provider;

        LoadLines(text);

        _linePanel = new StackPanel { Background = Brushes.Transparent };
        _highlightLayer = new Canvas { IsHitTestVisible = false };
        var content = new Grid();
        content.Children.Add(_highlightLayer);
        content.Children.Add(_linePanel);
        _scroll = new ScrollViewer
        {
            MaxHeight = CompactScrollHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false,
            Content = content
        };

        _translateButton = new Button
        {
            Content = "译",
            Style = TranslateButtonStyle,
            Margin = new Thickness(8, 0, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "翻译这段话（右键选择语言或复制）"
        };
        _translateButton.Click += (_, _) => RequestTranslation();
        _translateButton.PreviewMouseRightButtonDown += (_, e) => { ShowMenu(); e.Handled = true; };

        // Engine and language switches only make sense once a translation exists, so
        // they stay hidden until the preview enters the translated state.
        _engineButton = CreateFooterButton("Edge ▾", "切换翻译引擎", (_, _) => ShowEngineMenu());
        _languageButton = CreateFooterButton("中文 ▾", "切换目标语言", (_, _) => ShowLanguageMenu());

        _notice = new TextBlock
        {
            FontSize = 11,
            Foreground = NoticeBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed
        };
        // The controls live in their own footer row, so the scrollbar ends above them
        // and the text column is never covered or squeezed.
        var footer = new Grid { Height = FooterHeight };
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_notice, 0);
        Grid.SetColumn(_engineButton, 1);
        Grid.SetColumn(_languageButton, 2);
        Grid.SetColumn(_translateButton, 3);
        footer.Children.Add(_notice);
        footer.Children.Add(_engineButton);
        footer.Children.Add(_languageButton);
        footer.Children.Add(_translateButton);

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_scroll, 0);
        Grid.SetRow(footer, 1);
        Children.Add(_scroll);
        Children.Add(footer);

        PreviewMouseLeftButtonDown += OnPreviewMouseDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseLeftButtonUp += OnPreviewMouseUp;
        PreviewMouseRightButtonDown += (_, e) => { ShowMenu(); e.Handled = true; };
        PreviewKeyDown += OnPreviewKeyDown;

        RebuildRows();
        UpdateButtonState();
    }

    public IReadOnlyList<string> SourceLines => _lines;

    /// <summary>
    /// Default target: the language configured in Settings, or an automatic choice
    /// when it is left on "auto" (Chinese content goes to English, anything else to
    /// Simplified Chinese).
    /// </summary>
    public string DefaultTarget
    {
        get
        {
            var configured = (_targetOverride ?? _configuredTarget)?.Trim();
            if (string.IsNullOrEmpty(configured) || configured.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return TranslationService.DetectTarget(string.Join("\n", _lines));
            return TranslationService.NormalizeTarget(configured);
        }
    }

    /// <summary>True while the user is dragging a selection or a menu/request is active; the popup must not auto-close then.</summary>
    public bool IsInteracting => _selecting || _busy || _menu?.IsOpen == true;

    public event EventHandler<TranslationRequestedEventArgs>? TranslationRequested;
    public event EventHandler<CopyRequestedEventArgs>? CopyRequested;

    public void RequestTranslation(string? targetLanguage = null)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtonState();
        var target = TranslationService.NormalizeTarget(targetLanguage ?? DefaultTarget);
        TranslationRequested?.Invoke(this, new TranslationRequestedEventArgs(_lines, target, _provider));
    }

    public void ShowTranslations(IReadOnlyList<string> translations)
    {
        _busy = false;
        _translationTexts = new List<string>(_lines.Count);
        for (var i = 0; i < _lines.Count; i++)
        {
            var text = i < translations.Count ? translations[i] ?? string.Empty : string.Empty;
            _translationTexts.Add(string.IsNullOrWhiteSpace(_lines[i]) ? string.Empty : text);
        }
        _translated = true;
        _engineButton.Visibility = Visibility.Visible;
        _languageButton.Visibility = Visibility.Visible;
        UpdateFooterButtons();
        _scroll.MaxHeight = ExpandedScrollHeight;
        RebuildRows();
        UpdateButtonState();
    }

    public void ShowError(string message)
    {
        _busy = false;
        UpdateButtonState();
        ShowNotice(message, isError: true);
    }

    public void NotifyCopied(int lineCount) => ShowNotice(lineCount > 1 ? $"已复制 {lineCount} 行译文" : "已复制译文");

    private void UpdateButtonState()
    {
        _translateButton.IsEnabled = !_busy;
        _translateButton.Content = _busy ? "…" : "译";
        _translateButton.ToolTip = _translated
            ? "已翻译（右键可改语言或复制）"
            : $"翻译为{TargetName(DefaultTarget)}（译完可切换引擎或语言）";
    }

    private static string TargetName(string code) => code switch
    {
        "en" => "英文",
        "zh-Hant" => "繁体中文",
        "ja" => "日文",
        "ko" => "韩文",
        "fr" => "法文",
        "de" => "德文",
        "es" => "西班牙文",
        "ru" => "俄文",
        _ => "简体中文"
    };

    private static string ShortTargetName(string code) => code switch
    {
        "en" => "EN",
        "zh-Hant" => "繁中",
        "ja" => "日本語",
        "ko" => "한국어",
        "fr" => "FR",
        "de" => "DE",
        "es" => "ES",
        "ru" => "RU",
        _ => "中文"
    };

    private static string ShortProviderName(TranslationProvider provider) => provider switch
    {
        TranslationProvider.Google => "Google",
        TranslationProvider.MyMemory => "MyMemory",
        _ => "Edge"
    };

    private void UpdateFooterButtons()
    {
        _engineButton.Content = ShortProviderName(_provider) + " ▾";
        _languageButton.Content = ShortTargetName(DefaultTarget) + " ▾";
        _engineButton.ToolTip = $"翻译引擎：{TranslationService.ProviderName(_provider)}（点击切换）";
        _languageButton.ToolTip = $"目标语言：{TargetName(DefaultTarget)}（点击切换）";
    }

    private static Button CreateFooterButton(string text, string toolTip, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Content = text,
            Style = FooterButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = toolTip,
            Visibility = Visibility.Collapsed
        };
        button.Click += onClick;
        return button;
    }

    private void ShowEngineMenu()
    {
        var menu = new ContextMenu();
        foreach (var provider in Enum.GetValues<TranslationProvider>())
        {
            var item = new MenuItem { Header = (provider == _provider ? "✓ " : "   ") + TranslationService.ProviderName(provider) };
            var chosen = provider;
            item.Click += (_, _) =>
            {
                if (chosen == _provider) return;
                _provider = chosen;
                UpdateFooterButtons();
                RequestTranslation(_targetOverride);
            };
            menu.Items.Add(item);
        }
        OpenFooterMenu(menu, _engineButton);
    }

    private void ShowLanguageMenu()
    {
        var menu = new ContextMenu();
        var languages = new (string Code, string Name)[]
        {
            ("zh-Hans", "简体中文"),
            ("zh-Hant", "繁体中文"),
            ("en", "英文"),
            ("ja", "日文"),
            ("ko", "韩文"),
            ("fr", "法文"),
            ("de", "德文"),
            ("es", "西班牙文"),
            ("ru", "俄文")
        };
        var current = DefaultTarget;
        foreach (var (code, name) in languages)
        {
            var item = new MenuItem { Header = (code == current ? "✓ " : "   ") + name };
            var chosen = code;
            item.Click += (_, _) =>
            {
                _targetOverride = chosen;
                UpdateFooterButtons();
                RequestTranslation(chosen);
            };
            menu.Items.Add(item);
        }
        OpenFooterMenu(menu, _languageButton);
    }

    private void OpenFooterMenu(ContextMenu menu, FrameworkElement target)
    {
        CloseMenu();
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Top;
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        _menu = menu;
        menu.IsOpen = true;
    }

    private void LoadLines(string text)
    {
        var normalized = (text ?? string.Empty).ReplaceLineEndings("\n");
        var chars = 0;
        foreach (var line in normalized.Split('\n'))
        {
            if (_lines.Count >= MaxLines || chars >= MaxChars)
            {
                _truncated = true;
                break;
            }
            var clipped = line.Length > MaxChars - chars ? line[..(MaxChars - chars)] : line;
            if (clipped.Length != line.Length) _truncated = true;
            _lines.Add(clipped);
            chars += clipped.Length;
        }
        while (_lines.Count > 0 && _lines[^1].Trim().Length == 0) _lines.RemoveAt(_lines.Count - 1);
        if (_lines.Count == 0) _lines.Add(string.Empty);
    }

    private void RebuildRows()
    {
        _linePanel.Children.Clear();
        _boxes.Clear();
        _spans = null;
        _highlightLayer.Children.Clear();
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var original = new TextBlock
            {
                Text = line.Length == 0 ? " " : line,
                TextWrapping = TextWrapping.Wrap,
                FontSize = _translated ? 12 : 13,
                Foreground = _translated ? SourceBrush : Brushes.White,
                Margin = new Thickness(0, 0, 0, _translated ? 1 : 2),
                IsHitTestVisible = false
            };
            if (line.Length == 0) original.Height = _translated ? 7 : 9;
            _linePanel.Children.Add(original);

            if (_translated && i < _translationTexts.Count && _translationTexts[i].Length > 0)
            {
                var box = CreateTranslationBox(_translationTexts[i]);
                _linePanel.Children.Add(box);
                _boxes.Add(box);
            }
        }

        if (_truncated)
        {
            _linePanel.Children.Add(new TextBlock
            {
                Text = $"…… 内容较长，仅显示前 {_lines.Count} 行",
                FontSize = 11,
                Foreground = NoticeBrush,
                Margin = new Thickness(0, 6, 0, 0),
                IsHitTestVisible = false
            });
        }
    }

    private TextBox CreateTranslationBox(string text)
    {
        var box = new TextBox
        {
            Text = text,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 7),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF7, 0xFC)),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            IsReadOnly = true,
            Focusable = false,
            IsTabStop = false,
            IsHitTestVisible = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        return box;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (IsWithinFooterButton(e.OriginalSource as DependencyObject)) return;
        Focus();
        if (_boxes.Count == 0) return;
        var hit = Locate(e.GetPosition(_linePanel));
        if (hit.Box is null) return;
        _anchorBox = hit.Box;
        _anchorIndex = hit.Index;
        _focusBox = hit.Box;
        _focusIndex = hit.Index;
        _selecting = true;
        ClearSelection();
        CaptureMouse();
        e.Handled = true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_selecting || _anchorBox is null) return;
        AutoScroll(e.GetPosition(this));
        var hit = Locate(e.GetPosition(_linePanel));
        if (hit.Box is null) return;
        _focusBox = hit.Box;
        _focusIndex = hit.Index;
        ApplySelection();
        e.Handled = true;
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_selecting) return;
        _selecting = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if (ComposeSelection() is { Text.Length: > 0 } selection)
        {
            CopyRequested?.Invoke(this, new CopyRequestedEventArgs(selection.Text, selection.LineCount));
            e.Handled = true;
        }
    }

    private void AutoScroll(Point point)
    {
        const double edge = 12;
        const double step = 24;
        if (point.Y < edge) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - step);
        else if (point.Y > ActualHeight - edge) _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + step);
    }

    private (TextBox? Box, int Index) Locate(Point pointInPanel)
    {
        if (_boxes.Count == 0) return (null, 0);
        var chosen = _boxes[^1];
        foreach (var box in _boxes)
        {
            var top = box.TranslatePoint(new Point(0, 0), _linePanel).Y;
            if (pointInPanel.Y <= top + box.ActualHeight)
            {
                chosen = box;
                break;
            }
        }

        var boxTop = chosen.TranslatePoint(new Point(0, 0), _linePanel).Y;
        var localX = Math.Clamp(pointInPanel.X, 0, Math.Max(0, chosen.ActualWidth - 1));
        var localY = Math.Clamp(pointInPanel.Y - boxTop, 0, Math.Max(0, chosen.ActualHeight - 1));
        var index = chosen.GetCharacterIndexFromPoint(new Point(localX, localY), true);
        if (index < 0) index = pointInPanel.Y > boxTop + chosen.ActualHeight / 2 ? chosen.Text.Length : 0;
        return (chosen, Math.Clamp(index, 0, chosen.Text.Length));
    }

    private void ClearSelection()
    {
        _spans = null;
        _highlightLayer.Children.Clear();
    }

    private void ApplySelection()
    {
        if (_anchorBox is null || _focusBox is null) return;
        var anchor = _boxes.IndexOf(_anchorBox);
        var focus = _boxes.IndexOf(_focusBox);
        if (anchor < 0 || focus < 0) return;

        var lengths = _boxes.Select(box => box.Text.Length).ToArray();
        _spans = TranslationSelection.Compute(lengths, anchor, _anchorIndex, focus, _focusIndex);
        DrawHighlights();
    }

    private bool HasSelection => _spans is not null && _spans.Any(span => span.Count > 0);

    private void DrawHighlights()
    {
        _highlightLayer.Children.Clear();
        if (_spans is null) return;
        for (var i = 0; i < _boxes.Count && i < _spans.Length; i++)
        {
            var span = _spans[i];
            if (span.Count <= 0) continue;
            var box = _boxes[i];
            if (box.Text.Length == 0) continue;
            var offset = box.TranslatePoint(new Point(0, 0), _linePanel);
            foreach (var rect in GetHighlightRects(box, span))
            {
                var highlight = new Rectangle
                {
                    Width = Math.Max(0, rect.Width),
                    Height = Math.Max(0, rect.Height),
                    Fill = SelectionBrush,
                    RadiusX = 2,
                    RadiusY = 2,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(highlight, offset.X + rect.X);
                Canvas.SetTop(highlight, offset.Y + rect.Y);
                _highlightLayer.Children.Add(highlight);
            }
        }
    }

    private static IEnumerable<Rect> GetHighlightRects(TextBox box, SelectionSpan span)
    {
        var start = Math.Clamp(span.Start, 0, box.Text.Length - 1);
        var end = Math.Clamp(span.Start + span.Count - 1, start, box.Text.Length - 1);
        var startRect = box.GetRectFromCharacterIndex(start, false);
        var endRect = box.GetRectFromCharacterIndex(end, true);
        if (startRect.IsEmpty || endRect.IsEmpty) yield break;

        if (Math.Abs(endRect.Top - startRect.Top) < 1)
        {
            yield return new Rect(startRect.Left, startRect.Top, Math.Max(0, endRect.Right - startRect.Left), startRect.Height);
            yield break;
        }

        var lineHeight = startRect.Height > 0 ? startRect.Height : box.ActualHeight;
        var lineCount = Math.Max(1, (int)Math.Round((endRect.Top - startRect.Top) / lineHeight));
        yield return new Rect(startRect.Left, startRect.Top, Math.Max(0, box.ActualWidth - startRect.Left), lineHeight);
        for (var line = 1; line < lineCount; line++)
            yield return new Rect(0, startRect.Top + line * lineHeight, box.ActualWidth, lineHeight);
        yield return new Rect(0, endRect.Top, Math.Max(0, endRect.Right), lineHeight);
    }

    private (string Text, int LineCount)? ComposeSelection()
    {
        if (_spans is null) return null;
        var parts = new List<string>();
        for (var i = 0; i < _boxes.Count && i < _spans.Length; i++)
        {
            var span = _spans[i];
            if (span.Count <= 0) continue;
            var text = _boxes[i].Text.Substring(span.Start, span.Count);
            if (text.Length > 0) parts.Add(text);
        }
        while (parts.Count > 0 && parts[^1].Trim().Length == 0) parts.RemoveAt(parts.Count - 1);
        return parts.Count == 0 ? null : (string.Join("\r\n", parts), parts.Count);
    }

    private string ComposeAllTranslations()
        => string.Join("\r\n", _translationTexts.Where(text => text.Length > 0));

    private string ComposeInterleaved()
    {
        var parts = new List<string>(_lines.Count * 2);
        for (var i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Trim().Length == 0) continue;
            parts.Add(_lines[i]);
            if (i < _translationTexts.Count && _translationTexts[i].Length > 0) parts.Add(_translationTexts[i]);
        }
        return string.Join("\r\n", parts);
    }

    private void ShowMenu()
    {
        CloseMenu();
        var menu = new ContextMenu();
        var selection = ComposeSelection();

        var copySelection = new MenuItem { Header = "复制选中", IsEnabled = selection is not null };
        copySelection.Click += (_, _) =>
        {
            if (ComposeSelection() is { } current)
                CopyRequested?.Invoke(this, new CopyRequestedEventArgs(current.Text, current.LineCount));
        };
        menu.Items.Add(copySelection);

        var copyAll = new MenuItem { Header = "复制全部译文", IsEnabled = _translated };
        copyAll.Click += (_, _) =>
        {
            var text = ComposeAllTranslations();
            if (text.Length > 0) CopyRequested?.Invoke(this, new CopyRequestedEventArgs(text, _translationTexts.Count(t => t.Length > 0)));
        };
        menu.Items.Add(copyAll);

        var copyBoth = new MenuItem { Header = "复制原文 + 译文（逐行交错）", IsEnabled = _translated };
        copyBoth.Click += (_, _) =>
        {
            var text = ComposeInterleaved();
            if (text.Length > 0) CopyRequested?.Invoke(this, new CopyRequestedEventArgs(text, _lines.Count));
        };
        menu.Items.Add(copyBoth);

        // Engine and language switching live in the footer buttons once translated;
        // this menu stays focused on copying.
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.MousePoint;
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        _menu = menu;
        menu.IsOpen = true;
    }

    private void CloseMenu()
    {
        var menu = _menu;
        _menu = null;
        menu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
    }

    private void ShowNotice(string message, bool isError = false)
    {
        _notice.Text = message;
        _notice.Foreground = isError ? ErrorBrush : NoticeBrush;
        _notice.Visibility = Visibility.Visible;
        _noticeTimer?.Stop();
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer?.Stop();
            _notice.Visibility = Visibility.Collapsed;
        };
        _noticeTimer.Start();
    }

    private bool IsWithinFooterButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, _translateButton) || ReferenceEquals(source, _engineButton) ||
                ReferenceEquals(source, _languageButton)) return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private static Style BuildTranslateButtonStyle() => (Style)XamlReader.Parse("""
<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
    <Setter Property="Width" Value="28"/>
    <Setter Property="Height" Value="22"/>
    <Setter Property="Padding" Value="0"/>
    <Setter Property="FontSize" Value="11"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="Background" Value="#2A3A50"/>
    <Setter Property="Foreground" Value="#D7E3F2"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
    <Setter Property="VerticalContentAlignment" Value="Center"/>
    <Setter Property="Template">
        <Setter.Value>
            <ControlTemplate TargetType="Button">
                <Border x:Name="Chrome" Background="{TemplateBinding Background}" CornerRadius="4" SnapsToDevicePixels="True">
                    <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Chrome" Property="Background" Value="#3B5069"/>
                    </Trigger>
                    <Trigger Property="IsPressed" Value="True">
                        <Setter TargetName="Chrome" Property="Background" Value="#1D2937"/>
                    </Trigger>
                    <Trigger Property="IsEnabled" Value="False">
                        <Setter TargetName="Chrome" Property="Opacity" Value="0.55"/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>
        </Setter.Value>
    </Setter>
</Style>
""");

    private static Style BuildFooterButtonStyle() => (Style)XamlReader.Parse("""
<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
    <Setter Property="Height" Value="22"/>
    <Setter Property="MinWidth" Value="34"/>
    <Setter Property="Padding" Value="9,0"/>
    <Setter Property="FontSize" Value="11"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="Foreground" Value="#9FB3CB"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
    <Setter Property="VerticalContentAlignment" Value="Center"/>
    <Setter Property="Template">
        <Setter.Value>
            <ControlTemplate TargetType="Button">
                <Border x:Name="Chrome" Background="{TemplateBinding Background}" CornerRadius="4" SnapsToDevicePixels="True">
                    <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Center" VerticalAlignment="Center" Margin="{TemplateBinding Padding}"/>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Chrome" Property="Background" Value="#3B5069"/>
                        <Setter Property="Foreground" Value="#E6EEF8"/>
                    </Trigger>
                    <Trigger Property="IsPressed" Value="True">
                        <Setter TargetName="Chrome" Property="Background" Value="#1D2937"/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>
        </Setter.Value>
    </Setter>
</Style>
""");
}
