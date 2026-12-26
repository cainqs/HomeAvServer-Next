using JavLibraryCrawler.Services;

namespace JavLibraryCrawler.Tests;

public class SpotlightFuzzyMatcherTests
{
    private static SpotlightCandidate Item(string code, string? file = null, long size = 100) => new()
    {
        Code = code,
        FileName = file ?? $"{code}.mkv",
        FilePath = $"/local/{file ?? code + ".mkv"}",
        FileSize = size
    };

    [Fact]
    public void Search_RanksExactPrefixContainsAndFuzzy()
    {
        var results = SpotlightFuzzyMatcher.Search(new[]
        {
            Item("XVDD-100"),
            Item("VDD-100"),
            Item("VDD-101"),
            Item("ABC-VDD100"),
            Item("VDD-190"),
            Item("ZZZ-999")
        }, "vdd100");

        Assert.Equal("VDD-100", results[0].Code);
        Assert.Contains(results, r => r.Code == "VDD-101");
        Assert.Contains(results, r => r.Code == "ABC-VDD100");
        Assert.Contains(results, r => r.Code == "VDD-190");
        Assert.DoesNotContain(results, r => r.Code == "ZZZ-999");
        Assert.True(results.Select(r => r.Score).SequenceEqual(results.Select(r => r.Score).OrderByDescending(x => x)));
    }

    [Fact]
    public void Search_IgnoresCaseSpacesAndHyphens()
    {
        var results = SpotlightFuzzyMatcher.Search(new[] { Item("VDD-100"), Item("ABP-123") }, " Vdd 100 ");
        Assert.Single(results);
        Assert.Equal("VDD-100", results[0].Code);
    }

    [Fact]
    public void Search_DeduplicatesCodeByScoreThenSize()
    {
        var results = SpotlightFuzzyMatcher.Search(new[]
        {
            Item("VDD-100", "VDD-100.mkv", 100),
            Item("VDD-100", "VDD-100-C.mkv", 900),
            Item("VDD-101", "VDD-101.mkv", 200)
        }, "vdd-100");

        var exact = results.Where(r => r.Code == "VDD-100").ToList();
        Assert.Single(exact);
        Assert.Equal("VDD-100-C.mkv", exact[0].FileName);
    }

    [Fact]
    public void Search_NeverReturnsMoreThanEight()
    {
        var candidates = Enumerable.Range(0, 30).Select(i => Item($"VDD-{100 + i}"));
        var results = SpotlightFuzzyMatcher.Search(candidates, "vdd");
        Assert.Equal(8, results.Count);
    }

    [Fact]
    public void Search_LimitCannotExceedEight()
    {
        var candidates = Enumerable.Range(0, 20).Select(i => Item($"ABC-{i:000}"));
        Assert.Equal(8, SpotlightFuzzyMatcher.Search(candidates, "abc", 99).Count);
    }
}
