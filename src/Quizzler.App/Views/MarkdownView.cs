using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Quizzler.App.Services;

namespace Quizzler.App.Views;

/// <summary>
/// Renders block markdown for Claude's explanations: prose paragraphs (with <see cref="InlineText"/>'s `code`,
/// **bold** and *italic*) and ``` fenced code blocks, shown as highlighted <see cref="CodeViewer"/>s (csharp, sql,
/// or plain text for diagrams). Built for streaming: each update reuses the blocks it already has, so the text
/// grows in place and an unclosed fence already shows as code.
/// </summary>
public sealed partial class MarkdownView : StackPanel
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", (d, e) => ((MarkdownView)d).Render((string?)e.NewValue ?? "")));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public sealed record Block(bool IsCode, string Text, CodeLanguage Language);

    // A fence line: ``` plus an optional language tag, on its own line.
    [GeneratedRegex(@"^[ \t]*```[ \t]*(?<lang>[A-Za-z#+-]*)[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex Fence();

    /// <summary>Splits text into prose and code blocks. An unclosed fence (still streaming) runs to the end.</summary>
    public static IReadOnlyList<Block> Parse(string text)
    {
        var blocks = new List<Block>();
        var pos = 0;
        var inCode = false;
        var language = CodeLanguage.PlainText;
        foreach (Match m in Fence().Matches(text))
        {
            Add(text[pos..m.Index]);
            if (!inCode) language = LanguageOf(m.Groups["lang"].Value);
            inCode = !inCode;
            pos = m.Index + m.Length;
        }
        Add(text[pos..]);
        return blocks;

        void Add(string piece)
        {
            piece = inCode ? piece.Trim('\r', '\n').TrimEnd() : piece.Trim();
            if (piece.Length > 0) blocks.Add(new Block(inCode, piece, inCode ? language : CodeLanguage.PlainText));
        }
    }

    private static CodeLanguage LanguageOf(string tag) => tag.ToLowerInvariant() switch
    {
        "csharp" or "cs" or "c#" or "csharp-fragment" => CodeLanguage.CSharp,
        "sql" or "sqlite" => CodeLanguage.Sql,
        _ => CodeLanguage.PlainText,
    };

    private void Render(string text)
    {
        var blocks = Parse(text);
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (i < Children.Count && Matches(Children[i], b))
            {
                Update(Children[i], b);
                continue;
            }
            while (Children.Count > i) Children.RemoveAt(i);
            Children.Add(Create(b, first: i == 0));
        }
        while (Children.Count > blocks.Count) Children.RemoveAt(Children.Count - 1);
    }

    private static bool Matches(UIElement element, Block b) =>
        b.IsCode ? element is Border { Child: CodeViewer v } && v.Syntax == b.Language : element is TextBlock;

    private static void Update(UIElement element, Block b)
    {
        if (element is Border { Child: CodeViewer viewer }) { if (viewer.Code != b.Text) viewer.Code = b.Text; }
        else if (element is TextBlock block && InlineText.GetMarkdown(block) != b.Text) InlineText.SetMarkdown(block, b.Text);
    }

    private UIElement Create(Block b, bool first)
    {
        var margin = new Thickness(0, first ? 0 : 10, 0, 0);
        if (!b.IsCode)
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = FontSize, LineHeight = FontSize * 1.5, Margin = margin };
            InlineText.SetMarkdown(block, b.Text);
            return block;
        }
        var frame = new Border { Margin = margin, Child = new CodeViewer { Syntax = b.Language, Code = b.Text, FontSize = 13 } };
        frame.SetResourceReference(StyleProperty, "CodeFrame");
        return frame;
    }

    /// <summary>Prose size (TextBlock.FontSize, inherited); code blocks use 13.</summary>
    public double FontSize
    {
        get => (double)GetValue(TextBlock.FontSizeProperty);
        set => SetValue(TextBlock.FontSizeProperty, value);
    }
}
