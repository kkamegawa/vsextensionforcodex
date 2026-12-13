using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Codex.VisualStudio.Extension;

public sealed partial class SafeMarkdownService
{
    private readonly MarkdownPipeline pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .Build();
    private readonly Func<MarkdownActionDescriptor, MarkdownActionViewModel>? createAction;

    public SafeMarkdownService()
    {
    }

    internal SafeMarkdownService(Func<MarkdownActionDescriptor, MarkdownActionViewModel> createAction)
    {
        this.createAction = createAction ?? throw new ArgumentNullException(nameof(createAction));
    }

    public string ToSafeText(string value)
    {
        string withoutControlCharacters = Sanitize(value);
        string plainText = Markdown.ToPlainText(withoutControlCharacters, pipeline);
        return CjkSpace().Replace(StripHtmlTags(plainText), string.Empty);
    }

    public static string ToSafeLiteralText(string value)
        => Sanitize(value);

    public IReadOnlyList<ChatBlockViewModel> ToBlocks(string value)
        => ToSafeTextAndBlocks(value).Blocks;

    public SafeMarkdownRenderResult ToSafeTextAndBlocks(string value)
    {
        string safeMarkdown = Sanitize(value);
        if (string.IsNullOrWhiteSpace(safeMarkdown))
        {
            return new(string.Empty, []);
        }

        MarkdownDocument document = Markdown.Parse(safeMarkdown, pipeline);
        var blocks = new List<ChatBlockViewModel>();
        var safeTextBuilder = new StringBuilder();
        foreach (Block block in document)
        {
            AppendBlock(block, blocks, 0, safeTextBuilder);
        }

        if (blocks.Count == 0)
        {
            string fallback = NormalizeText(StripHtmlTags(Markdown.ToPlainText(safeMarkdown, pipeline)));
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                blocks.Add(ChatBlockViewModel.Paragraph(fallback));
                AppendSafeTextSegment(safeTextBuilder, fallback);
            }
        }

        return new(CjkSpace().Replace(safeTextBuilder.ToString(), string.Empty), blocks);
    }

    private static string Sanitize(string value)
    {
        string withoutAnsi = AnsiEscape().Replace(value ?? string.Empty, string.Empty);
        return ControlCharacters().Replace(withoutAnsi, string.Empty);
    }

    private void AppendBlock(Block block, List<ChatBlockViewModel> blocks, int listDepth, StringBuilder safeTextBuilder)
    {
        switch (block)
        {
            case HeadingBlock heading:
                AddInlineTextBlock(blocks, heading.Inline, text => ChatBlockViewModel.Heading(text, heading.Level), safeTextBuilder);
                break;
            case ParagraphBlock paragraph:
                AddInlineTextBlock(blocks, paragraph.Inline, text => listDepth > 0
                    ? ChatBlockViewModel.ListItem(text, "•", listDepth)
                    : ChatBlockViewModel.Paragraph(text), safeTextBuilder);
                break;
            case FencedCodeBlock fenced:
                AddCodeBlock(blocks, GetCodeText(fenced), fenced.Info, safeTextBuilder);
                break;
            case CodeBlock code:
                AddCodeBlock(blocks, GetCodeText(code), string.Empty, safeTextBuilder);
                break;
            case ThematicBreakBlock:
                blocks.Add(ChatBlockViewModel.Separator());
                AppendSafeTextSegment(safeTextBuilder, string.Empty);
                break;
            case ListBlock list:
                AppendList(list, blocks, listDepth + 1, safeTextBuilder);
                break;
            case ContainerBlock container:
                foreach (Block child in container)
                {
                    AppendBlock(child, blocks, listDepth, safeTextBuilder);
                }
                break;
        }
    }

    private void AppendList(ListBlock list, List<ChatBlockViewModel> blocks, int listDepth, StringBuilder safeTextBuilder)
    {
        foreach (Block item in list)
        {
            if (item is ListItemBlock listItem)
            {
                // Ordered lists render their source number ("1.", "2."); unordered lists a bullet.
                // Only the first paragraph of an item carries the marker; continuation paragraphs
                // keep the indent without repeating it. Nested blocks recurse with the same depth
                // so deeper ListBlocks bump the indent one level further.
                string marker = list.IsOrdered
                    ? string.Concat(listItem.Order.ToString(System.Globalization.CultureInfo.InvariantCulture), ".")
                    : "•";
                bool isFirstParagraph = true;
                foreach (Block child in listItem)
                {
                    if (child is ParagraphBlock paragraph)
                    {
                        AddInlineTextBlock(
                            blocks,
                            paragraph.Inline,
                            text => ChatBlockViewModel.ListItem(text, isFirstParagraph ? marker : string.Empty, listDepth),
                            safeTextBuilder);
                        isFirstParagraph = false;
                    }
                    else
                    {
                        AppendBlock(child, blocks, listDepth, safeTextBuilder);
                    }
                }
            }
            else
            {
                AppendBlock(item, blocks, listDepth, safeTextBuilder);
            }
        }
    }

    private void AddInlineTextBlock(
        List<ChatBlockViewModel> blocks,
        ContainerInline? inline,
        Func<string, ChatBlockViewModel> createBlock,
        StringBuilder safeTextBuilder)
    {
        var visibleText = new StringBuilder();
        var citationText = new StringBuilder();
        var linkActions = new List<MarkdownActionDescriptor>();
        AppendInlineText(inline?.FirstChild, visibleText, citationText, linkActions);
        string normalizedText = NormalizeText(StripHtmlTags(visibleText.ToString()));
        if (string.IsNullOrWhiteSpace(normalizedText))
        {
            return;
        }

        ChatBlockViewModel block = createBlock(normalizedText);
        foreach (MarkdownActionDescriptor action in linkActions
                     .Concat(MarkdownNavigationParser.FindFileCitations(citationText.ToString()))
                     .DistinctBy(static action => (action.Kind, action.Target, action.StartLine, action.EndLine))
                     .Take(10))
        {
            if (createAction is not null)
            {
                block.Actions.Add(createAction(action));
            }
        }

        blocks.Add(block);
        AppendSafeTextSegment(safeTextBuilder, block.Text);
    }

    private static void AddCodeBlock(List<ChatBlockViewModel> blocks, string code, string? language, StringBuilder safeTextBuilder)
    {
        if (!string.IsNullOrEmpty(code))
        {
            blocks.Add(ChatBlockViewModel.CodeBlock(code, NormalizeLanguage(language)));
            AppendSafeTextSegment(safeTextBuilder, code);
        }
    }

    private static string GetCodeText(CodeBlock block)
        => NormalizeLineEndings(block.Lines.ToString()).TrimEnd('\n');

    private static string NormalizeText(string value)
    {
        string normalized = NormalizeLineEndings(value).Trim();
        return CjkSpace().Replace(normalized, string.Empty);
    }

    private static string NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = ControlCharacters().Replace(value, string.Empty).Trim();
        int firstWhitespace = normalized.IndexOfAny(LanguageWhitespace);
        return firstWhitespace >= 0 ? normalized[..firstWhitespace] : normalized;
    }

    private static string NormalizeLineEndings(string value)
        => value.Replace("\r\n", "\n").Replace('\r', '\n');

    private static void AppendSafeTextSegment(StringBuilder builder, string segment)
    {
        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(segment))
        {
            builder.Append(segment);
        }
    }

    private static string StripHtmlTags(string value)
        => HtmlTag().Replace(value, string.Empty);

    private static void AppendInlineText(
        Inline? inline,
        StringBuilder builder,
        StringBuilder citationText,
        List<MarkdownActionDescriptor> actions,
        bool allowPlainCitations = true)
    {
        for (Inline? current = inline; current is not null; current = current.NextSibling)
        {
            switch (current)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content);
                    if (allowPlainCitations)
                    {
                        citationText.Append(literal.Content);
                    }
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    if (allowPlainCitations)
                    {
                        // Inline code is visible text, but it must not join adjacent plain
                        // text into a file citation.
                        citationText.Append(' ');
                    }
                    break;
                case LineBreakInline lineBreak:
                    builder.Append(lineBreak.IsHard ? '\n' : ' ');
                    if (allowPlainCitations)
                    {
                        citationText.Append(lineBreak.IsHard ? '\n' : ' ');
                    }
                    break;
                case LinkInline link:
                    if (!link.IsImage
                        && MarkdownNavigationParser.TryParseLink(link.Url, GetInlinePlainText(link.FirstChild), out MarkdownActionDescriptor action))
                    {
                        actions.Add(action);
                    }
                    if (allowPlainCitations)
                    {
                        citationText.Append(' ');
                    }
                    AppendInlineText(link.FirstChild, builder, citationText, actions, allowPlainCitations: false);
                    if (allowPlainCitations)
                    {
                        citationText.Append(' ');
                    }
                    break;
                case ContainerInline container:
                    AppendInlineText(container.FirstChild, builder, citationText, actions, allowPlainCitations);
                    break;
            }
        }
    }

    private static string GetInlinePlainText(Inline? inline)
    {
        var builder = new StringBuilder();
        for (Inline? current = inline; current is not null; current = current.NextSibling)
        {
            switch (current)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content);
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    break;
                case LineBreakInline lineBreak:
                    builder.Append(lineBreak.IsHard ? '\n' : ' ');
                    break;
                case ContainerInline container:
                    builder.Append(GetInlinePlainText(container.FirstChild));
                    break;
            }
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharacters();

    [GeneratedRegex(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscape();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"(?<=[\u2E80-\u9FFF\uF900-\uFAFF\uFF00-\uFFEF\u3000-\u303F]) (?=[\u2E80-\u9FFF\uF900-\uFAFF\uFF00-\uFFEF\u3000-\u303F])", RegexOptions.CultureInvariant)]
    private static partial Regex CjkSpace();

    private static readonly char[] LanguageWhitespace = [' ', '\t', '\r', '\n'];
}

public readonly record struct SafeMarkdownRenderResult(string Text, IReadOnlyList<ChatBlockViewModel> Blocks);
