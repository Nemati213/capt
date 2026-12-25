using System.Globalization;
using System.Text;

namespace Capt.Core;

/// <summary>A question typed without a window. It lives in memory only and never reaches settings or messages.</summary>
public sealed class QuestionDraft
{
    private readonly StringBuilder _text = new();

    public string Text => _text.ToString();
    public bool IsEmpty => string.IsNullOrWhiteSpace(Text);

    public void Add(string text) => _text.Append(text);

    public void NewLine() => _text.Append('\n');

    /// <summary>Removes one visible character, even when it takes several UTF-16 units.</summary>
    public void Erase()
    {
        if (_text.Length > 0) _text.Length = StringInfo.ParseCombiningCharacters(Text)[^1];
    }

    public void EraseWord()
    {
        var end = _text.Length;
        while (end > 0 && char.IsWhiteSpace(_text[end - 1])) end--;
        while (end > 0 && !char.IsWhiteSpace(_text[end - 1])) end--;
        _text.Length = end;
    }
}
