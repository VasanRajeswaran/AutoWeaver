using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace AutoWeaver;

/// <summary>
/// The text of one AI answer in the conversation, built for streaming (0.20.5). A streamed answer used to live in one
/// TextBlock whose whole text was replaced on every flush (<c>Text += delta</c>): each flush copied the answer so far and
/// laid all of it out again, so a long answer slowed down as it grew (a 60,000-character answer took about 6 s with UI
/// stalls over 100 ms). Here the answer is a column of TextBlocks: finished parts (cut at a line break) are sealed in
/// their own blocks and never laid out again; only the short tail changes when text arrives.
/// </summary>
internal sealed class AiAnswerText : StackPanel
{
    /// <summary>The tail is sealed at a line break once it is longer than this.</summary>
    internal const int SealAt = 2048;
    /// <summary>A paragraph without any line break is sealed at a space once it is longer than this (rare: a very long paragraph).</summary>
    internal const int SealHardAt = 8192;

    private readonly StringBuilder _all = new();
    private readonly StringBuilder _tail = new();
    private TextBlock _tailBlock;
    private readonly double _fontSize, _lineHeight;

    public AiAnswerText(string text, double fontSize = 13, double lineHeight = 19)
    {
        _fontSize = fontSize; _lineHeight = lineHeight;
        _tailBlock = NewBlock();
        Children.Add(_tailBlock);
        if (text.Length > 0) Append(text);
    }

    /// <summary>Sealed blocks plus the tail (checks and measurements).</summary>
    internal int Blocks => Children.Count;

    /// <summary>The whole answer. Setting the text it already has changes nothing; a text that continues it is appended.</summary>
    public string Text
    {
        get => _all.ToString();
        set
        {
            value ??= "";
            if (value.Length >= _all.Length && Continues(value))
            {
                if (value.Length > _all.Length) Append(value[_all.Length..]);
                return;
            }
            _all.Clear(); _tail.Clear();
            Children.Clear();
            _tailBlock = NewBlock();
            Children.Add(_tailBlock);
            Append(value);
        }
    }

    private bool Continues(string value)
    {
        if (_all.Length == 0) return true;
        var i = 0;
        foreach (var chunk in _all.GetChunks())
        {
            if (!value.AsSpan(i, chunk.Length).SequenceEqual(chunk.Span)) return false;
            i += chunk.Length;
        }
        return true;
    }

    /// <summary>Adds streamed text: only the tail block's text changes (its length stays bounded).</summary>
    public void Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _all.Append(delta);
        _tail.Append(delta);
        while (_tail.Length > SealAt)
        {
            var (end, next) = Cut(_tail);
            if (end < 0) break;
            // The sealed block ends before the line break and the new tail starts after it: the same lines as one block.
            _tailBlock.Text = _tail.ToString(0, end);
            _tail.Remove(0, next);
            _tailBlock = NewBlock();
            Children.Add(_tailBlock);
        }
        _tailBlock.Text = _tail.ToString();
    }

    /// <summary>Where to seal the tail: (end of the sealed text, start of the new tail), or -1 to keep growing.</summary>
    private static (int, int) Cut(StringBuilder tail)
    {
        static (int, int) At(StringBuilder t, int i) => (i > 0 && t[i - 1] == '\r' ? i - 1 : i, i + 1);
        // A line break near the limit (never the last character, so the new tail is never empty), else the next one, so a
        // long text set at once is sealed in parts of about the same size.
        for (var i = Math.Min(tail.Length - 2, SealAt); i >= SealAt / 2; i--)
            if (tail[i] == '\n') return At(tail, i);
        for (var i = SealAt + 1; i <= Math.Min(tail.Length - 2, SealHardAt); i++)
            if (tail[i] == '\n') return At(tail, i);
        if (tail.Length <= SealHardAt) return (-1, -1);
        for (var i = SealHardAt; i >= SealAt; i--)
            if (tail[i] == ' ') return (i, i + 1);
        return (SealHardAt, SealHardAt);
    }

    private TextBlock NewBlock() => new() { TextWrapping = TextWrapping.Wrap, FontSize = _fontSize, LineHeight = _lineHeight };
}
