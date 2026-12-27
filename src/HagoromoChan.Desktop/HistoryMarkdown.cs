using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Input;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdownBlock = Markdig.Syntax.Block;
using MarkdownInline = Markdig.Syntax.Inlines.Inline;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfList = System.Windows.Documents.List;

namespace HagoromoChan.Desktop;

// Local presentation only. Web links can open the browser from explicit
// activation; rendering never navigates or loads external resources.
internal static class HistoryMarkdown
{
    private const int MaximumFormattedLength = 32_768;
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePreciseSourceLocation().Build();
    private static readonly FontFamily CodeFont = new("Consolas, Yu Gothic UI, Meiryo");

    private static readonly Brush LinkInk = new SolidColorBrush(Color.FromRgb(0x10, 0x47, 0x86));

    private sealed class RenderState(Action<Uri> openLink)
    {
        public bool Styled { get; set; }
        public bool HasLinks { get; set; }
        public Action<Uri> OpenLink { get; } = openLink;
    }

    public static FlowDocument? TryCreateDocument(string source, out bool hasLinks, Action<Uri>? openLink = null)
    {
        hasLinks = false;
        if (source.Length is 0 or > MaximumFormattedLength)
            return null;
        try
        {
            var tree = Markdown.Parse(source, Pipeline);
            var document = new FlowDocument { PagePadding = new Thickness(0) };
            var state = new RenderState(openLink ?? OpenInBrowser);
            foreach (var block in tree)
                document.Blocks.Add(ConvertBlock(block, source, state));
            hasLinks = state.HasLinks;
            return state.Styled ? document : null;
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // If any structure cannot be rendered accurately, keep the
            // original selectable in its existing plain history control.
            return null;
        }
    }

    private static WpfBlock ConvertBlock(MarkdownBlock block, string source, RenderState state)
    {
        switch (block)
        {
            case HeadingBlock heading:
                state.Styled = true;
                var headingParagraph = MakeParagraph(heading.Inline, source, state);
                headingParagraph.FontWeight = FontWeights.Bold;
                headingParagraph.FontSize = heading.Level switch { 1 => 19, 2 => 17, _ => 15 };
                return headingParagraph;
            case ParagraphBlock paragraph:
                return MakeParagraph(paragraph.Inline, source, state);
            case FencedCodeBlock code:
                state.Styled = true;
                return new Paragraph(new Run(code.Lines.ToString()))
                {
                    FontFamily = CodeFont, Background = Brushes.WhiteSmoke, Margin = new Thickness(0, 0, 0, 5)
                };
            case QuoteBlock quote:
                state.Styled = true;
                var section = new Section { BorderBrush = Brushes.LightSlateGray,
                    BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(6, 0, 0, 0),
                    Margin = new Thickness(0, 0, 0, 4) };
                foreach (var inner in quote)
                    section.Blocks.Add(ConvertBlock(inner, source, state));
                return section;
            case ListBlock list:
                state.Styled = true;
                var rendered = new WpfList
                {
                    MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    StartIndex = list.IsOrdered && int.TryParse(list.OrderedStart, out var start) && start > 0 ? start : 1,
                    Padding = new Thickness(18, 0, 0, 0), Margin = new Thickness(0, 0, 0, 3)
                };
                foreach (var inner in list)
                {
                    if (inner is not ListItemBlock item) throw new NotSupportedException();
                    var entry = new ListItem();
                    foreach (var paragraphBlock in item)
                        entry.Blocks.Add(ConvertBlock(paragraphBlock, source, state));
                    rendered.ListItems.Add(entry);
                }
                return rendered;
            default:
                throw new NotSupportedException();
        }
    }

    private static Paragraph MakeParagraph(ContainerInline? contents, string source, RenderState state)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
        Append(paragraph.Inlines, contents, source, state);
        return paragraph;
    }

    private static void Append(InlineCollection output, ContainerInline? contents, string source, RenderState state)
    {
        for (var token = contents?.FirstChild; token is not null; token = token.NextSibling)
        {
            WpfInline element;
            switch (token)
            {
                case LiteralInline literal:
                    element = new Run(literal.Content.ToString());
                    break;
                case LineBreakInline lineBreak:
                    element = lineBreak.IsHard ? new LineBreak() : new Run(" ");
                    break;
                case CodeInline code:
                    state.Styled = true;
                    element = new Run(code.Content) { FontFamily = CodeFont, Background = Brushes.WhiteSmoke };
                    break;
                case EmphasisInline { DelimiterChar: '*' or '_' } emphasis:
                    state.Styled = true;
                    Span span = emphasis.DelimiterCount == 2 ? new Bold() : new Italic();
                    Append(span.Inlines, emphasis, source, state);
                    element = span;
                    break;
                case LinkInline { IsImage: false } named when WebUri(named.Url) is { } target:
                    var hyperlink = MakeLink(target, state);
                    Append(hyperlink.Inlines, named, source, state);
                    if (hyperlink.Inlines.Count == 0)
                        hyperlink.Inlines.Add(new Run(target.AbsoluteUri));
                    element = hyperlink;
                    break;
                case AutolinkInline auto when WebUri(auto.Url) is { } target:
                    var automatic = MakeLink(target, state);
                    automatic.Inlines.Add(new Run(auto.Url));
                    element = automatic;
                    break;
                case LinkInline or AutolinkInline:
                    element = new Run(Original(source, token));
                    break;
                default:
                    throw new NotSupportedException();
            }
            output.Add(element);
        }
    }

    private static Uri? WebUri(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0)
            return null;
        return uri;
    }

    private static Hyperlink MakeLink(Uri target, RenderState state)
    {
        state.Styled = state.HasLinks = true;
        var link = new Hyperlink
        {
            Foreground = LinkInk, TextDecorations = TextDecorations.Underline,
            Cursor = Cursors.Hand, ToolTip = target.AbsoluteUri
        };
        // Do not set NavigateUri: the view itself has no navigation route.
        link.Click += (_, e) =>
        {
            e.Handled = true;
            state.OpenLink(target);
        };
        return link;
    }

    private static void OpenInBrowser(Uri target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show("既定のブラウザーでリンクを開けませんでした。", "HagoromoChan",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string Original(string source, MarkdownInline token)
    {
        if (token.Span.Start < 0 || token.Span.End < token.Span.Start || token.Span.End >= source.Length)
            throw new NotSupportedException();
        return source[token.Span.Start..(token.Span.End + 1)];
    }
}

internal sealed class ConversationRichTextBox : RichTextBox
{
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ContentHost") is ScrollViewer host)
            host.CanContentScroll = false;
    }
}
