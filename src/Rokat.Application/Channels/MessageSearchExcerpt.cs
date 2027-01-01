using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Rokat.Application.Channels;

/// <summary>Produces inert, bounded search excerpts without loading links or rendering HTML.</summary>
public sealed partial class MessageSearchExcerpt
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline();
    private readonly StringBuilder _text = new();
    private readonly int _sourceIndex;
    private int _position;
    private (int Start, string Url)? _anchor;
    private string? _suppressed;
    private bool _suppressBlock;

    private MessageSearchExcerpt(int sourceIndex) => _sourceIndex = sourceIndex;

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder()
            .UseAutoLinks().UseEmphasisExtras().UsePipeTables().UseTaskLists().UsePreciseSourceLocation();
        // Parse tags individually so text inside a block remains searchable and markup inside code stays literal.
        builder.BlockParsers.TryRemove<HtmlBlockParser>();
        return builder.Build();
    }

    /// <summary>Matches the original content literally and crops the readable text around the same source location.</summary>
    public static string? Match(string content, string query, bool markdown)
    {
        var index = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var text = content;
        if (markdown)
        {
            var excerpt = new MessageSearchExcerpt(index);
            excerpt.AppendBlock(Markdown.Parse(content, Pipeline));
            text = excerpt._text.ToString().TrimEnd('\n');
            // A query can include delimiters removed from the visible text.
            index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) index = Math.Min(text.Length, excerpt._position);
        }

        var start = Math.Max(0, index - 60);
        // Leave space for the match in the card even when the prefix contains many short lines.
        var lines = 0;
        for (var i = index - 1; i >= start; i--)
            if (text[i] == '\n' && ++lines == 3)
            {
                start = i + 1;
                break;
            }
        var end = Math.Min(text.Length, start + 300);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }

    private void AppendBlock(Block block)
    {
        if (block.Span.Start <= _sourceIndex) _position = _text.Length;
        switch (block)
        {
            case CodeBlock code when _suppressed is null:
                _text.Append(code.Lines.ToString()).Append('\n');
                break;
            case LeafBlock { Inline: { } inline }:
                var start = _text.Length;
                AppendInline(inline);
                if (_text.Length > start && _text[^1] != '\n') _text.Append('\n');
                if (!_suppressBlock) _suppressed = null;
                _anchor = null;
                break;
            case ContainerBlock container:
                foreach (var child in container) AppendBlock(child);
                break;
        }
    }

    private void AppendInline(Inline inline)
    {
        if (inline.Span.Start <= _sourceIndex) _position = _text.Length;
        if (inline is HtmlInline markup)
        {
            AppendTag(markup);
            return;
        }
        if (_suppressed is not null && inline is not ContainerInline) return;
        switch (inline)
        {
            case LiteralInline literal:
                _text.Append(literal.Content.AsSpan());
                break;
            case HtmlEntityInline entity:
                _text.Append(entity.Transcoded.AsSpan());
                break;
            case CodeInline code:
                _text.Append(code.Content);
                break;
            case LineBreakInline:
                _text.Append('\n');
                break;
            case AutolinkInline link:
                _text.Append(link.Url);
                break;
            case LinkInline link:
                var start = _text.Length;
                for (var child = link.FirstChild; child is not null; child = child.NextSibling)
                    AppendInline(child);
                if (!link.IsAutoLink && !string.IsNullOrEmpty(link.Url)) AppendAddress(start, link.Url);
                break;
            case ContainerInline container:
                for (var child = container.FirstChild; child is not null; child = child.NextSibling)
                    AppendInline(child);
                break;
        }
    }

    private void AppendAddress(int start, string url)
    {
        if (_suppressed is not null) return;
        if (_text.Length == start) _text.Append(url);
        else if (_text.ToString(start, _text.Length - start) != url)
            _text.Append(" (").Append(url).Append(')');
    }

    private void AppendTag(HtmlInline markup)
    {
        var tag = markup.Tag;
        var end = tag.AsSpan().IndexOfAny(" \r\n\t>");
        if (end < 2) return;
        var name = tag[1..end].TrimEnd('/').ToLowerInvariant();
        if (_suppressed is not null)
        {
            if (name == "/" + _suppressed)
            {
                _suppressed = null;
                _suppressBlock = false;
            }
            return;
        }
        switch (name)
        {
            case "script" or "style":
                _suppressed = name;
                _suppressBlock = markup.Column < 4 && markup.Parent?.FirstChild == markup;
                break;
            case "br" or "hr" or "/p" or "/div" or "/summary" or "/h1" or "/h2" or "/h3" or "/h4" or "/h5" or "/h6":
                if (_text.Length > 0 && _text[^1] != '\n') _text.Append('\n');
                break;
            case "a":
                _anchor = null;
                foreach (Match attribute in TagAttribute().Matches(tag))
                {
                    if (!attribute.Groups[1].Value.Equals("href", StringComparison.OrdinalIgnoreCase)) continue;
                    var url = WebUtility.HtmlDecode(attribute.Groups[2].Value.Trim('"', '\''));
                    if (!string.IsNullOrWhiteSpace(url)) _anchor = (_text.Length, url);
                    break;
                }
                break;
            case "/a" when _anchor is { } link:
                AppendAddress(link.Start, link.Url);
                _anchor = null;
                break;
        }
    }

    [GeneratedRegex("""\s+([\w:.-]+)\s*=\s*("[^"]*"|'[^']*'|[^\s>]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex TagAttribute();
}
