using Ntilde.Shell;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Ntilde.Platform;
using Ntilde.VT;
using Ntilde;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.RenderTests;

public sealed class GlyphFallbackTests
{
    [Fact]
    public void ResolveTypefaceForCodePoint_DingbatArrow_PrefersSymbolFallbackOverEmojiShortcut()
    {
        using var primary = SKTypeface.FromFamilyName("Consolas");
        using var emoji = SKTypeface.FromFamilyName("Segoe UI Emoji");
        using var symbol = SKTypeface.FromFamilyName("Segoe UI Symbol");

        if (primary == null || emoji == null || symbol == null)
        {
            return;
        }

        if (primary.ContainsGlyph(0x279C) || !symbol.ContainsGlyph(0x279C))
        {
            return;
        }

        object operation = System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(TerminalDrawOperation));

        SetField(operation, "_fallbackCache", new ConcurrentDictionary<string, SKTypeface?>());
        SetField(operation, "_fallbackChain", new[] { emoji, symbol });

        MethodInfo resolve = typeof(TerminalDrawOperation).GetMethod(
            "ResolveTypefaceForCodePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        var resolved = (SKTypeface)resolve.Invoke(operation, new object[] { 0x279C, primary, false })!;

        Assert.Equal(symbol.FamilyName, resolved.FamilyName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveTypefaceForText_Vs15PrefersTextFallbackRegardlessOfCacheOrder(bool textFirst)
    {
        Assert.SkipUnless(System.OperatingSystem.IsMacOS(), "Uses macOS text and emoji fallback faces.");
        using var primary = SKTypeface.FromFamilyName("Menlo");
        using var emoji = SKTypeface.FromFamilyName("Apple Color Emoji");
        using var symbol = SKTypeface.FromFamilyName("Apple Symbols");
        const int globe = 0x1F310;
        const string bare = "\U0001F310";
        const string text = bare + "\ufe0e";
        Assert.False(primary.ContainsGlyph(globe));
        Assert.True(emoji.ContainsGlyph(globe));
        Assert.True(symbol.ContainsGlyph(globe));

        object operation = System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(TerminalDrawOperation));
        SetField(operation, "_fallbackCache", new ConcurrentDictionary<string, SKTypeface?>());
        SetField(operation, "_fallbackChain", new[] { emoji, symbol });

        MethodInfo resolve = typeof(TerminalDrawOperation).GetMethod(
            "ResolveTypefaceForText",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        var first = (SKTypeface)resolve.Invoke(operation, new object[] { textFirst ? text : bare, primary })!;
        var second = (SKTypeface)resolve.Invoke(operation, new object[] { textFirst ? bare : text, primary })!;
        Assert.Same(textFirst ? symbol : emoji, first);
        Assert.Same(textFirst ? emoji : symbol, second);
    }

    private static void SetField(object instance, string fieldName, object value)
    {
        FieldInfo field = typeof(TerminalDrawOperation).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(instance, value);
    }
}
