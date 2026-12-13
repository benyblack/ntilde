using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Ntilde.VT.Storage;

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

    internal static bool IsValidPrefix([NotNullWhen(true)] string? prefix) =>
        prefix is { Length: > 0 and <= 125 } && !prefix.AsSpan().ContainsAnyExceptInRange('\u2066', '\u2068');

    internal static bool HasInMap([NotNullWhen(true)] SmallMap<string>? texts) =>
        texts?.AnyKey(texts, static (map, col) => map.TryGet(col, out var text) && Contains(text)) == true;

    internal static string? AdvanceWrappedPrefix(SmallMap<string>? texts, string? prefix)
    {
        if (!HasInMap(texts)) return prefix;

        var ordered = new List<KeyValuePair<int, string>>(texts.Count);
        texts.CopyTo(ordered);
        ordered.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        Span<char> stack = stackalloc char[125];
        prefix.AsSpan().CopyTo(stack);
        int depth = prefix?.Length ?? 0;
        int overflow = 0;
        foreach (var cell in ordered) ApplyControls(cell.Value, stack, ref depth, ref overflow);
        return depth == 0 ? null : new string(stack[..depth]);
    }

    private static void ApplyControls(string text, Span<char> stack, ref int depth, ref int overflow)
    {
        foreach (char character in text)
        {
            if (!IsControl(character)) continue;
            if (character == Pop)
            {
                if (overflow > 0) overflow--;
                else if (depth > 0) depth--;
            }
            else if (depth < stack.Length) stack[depth++] = character;
            else overflow++;
        }
    }
}
