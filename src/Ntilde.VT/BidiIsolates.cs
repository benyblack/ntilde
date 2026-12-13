using System;

namespace Ntilde.VT;

/// <summary>Unicode isolate controls, which annotate a cell boundary and occupy no columns.</summary>
public static class BidiIsolates
{
    public const char Pop = '\u2069';
    public static bool IsControl(int value) => value is >= 0x2066 and <= Pop;

    public static bool Contains(ReadOnlySpan<char> text) => text.ContainsAnyInRange('\u2066', Pop);

    public static string Remove(string text) => Contains(text)
        ? text.Replace("\u2066", "").Replace("\u2067", "").Replace("\u2068", "").Replace("\u2069", "")
        : text;
}
