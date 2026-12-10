using System;
using System.Collections.Generic;
using System.Linq;
using Ntilde.VT.Storage;

namespace Ntilde.VT.Tests;

// SmallMap.CopyTo replaced a ForEach lambda in the state-transfer snapshot path
// (TerminalBuffer.SortedEntries). It must hand over exactly what ForEach does, in
// both storage modes, and append rather than replace.
public class SmallMapCopyToTests
{
    [Fact]
    public void CopyTo_EmptyMap_AddsNothing()
    {
        var destination = new List<KeyValuePair<int, string>>();

        new SmallMap<string>().CopyTo(destination);

        Assert.Empty(destination);
    }

    [Theory]
    [InlineData(3)]  // array storage
    [InlineData(12)] // upgraded to a dictionary past eight entries
    public void CopyTo_MatchesForEach_InBothStorageModes(int count)
    {
        var map = new SmallMap<string>();
        for (int i = count - 1; i >= 0; i--)
        {
            map.Set(i * 3, $"v{i}");
        }

        var viaForEach = new List<KeyValuePair<int, string>>();
        map.ForEach((key, value) => viaForEach.Add(new KeyValuePair<int, string>(key, value)));
        var viaCopyTo = new List<KeyValuePair<int, string>>();
        map.CopyTo(viaCopyTo);

        Assert.Equal(count, viaCopyTo.Count);
        Assert.Equal(viaForEach, viaCopyTo);
        Assert.Equal(Enumerable.Range(0, count).Select(i => $"v{i}").Order(), viaCopyTo.Select(e => e.Value).Order());
    }

    [Fact]
    public void CopyTo_AppendsToExistingContents()
    {
        var map = new SmallMap<string>();
        map.Set(5, "five");
        var destination = new List<KeyValuePair<int, string>> { new(1, "one") };

        map.CopyTo(destination);

        Assert.Equal([new(1, "one"), new(5, "five")], destination);
    }

    [Fact]
    public void CopyTo_NullDestination_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new SmallMap<string>().CopyTo(null!));
    }
}
