using System.ServiceModel.Syndication;
using System.Xml;

namespace FeedMeld.Tests;

public class MergerTests
{
    private static Config BaseConfig() => new()
    {
        Title = "Test",
        Link = "https://example.com/",
        Output = "out.xml",
        MaxItems = 100,
        MaxAgeDays = 30,
        Feeds = new List<string> { "https://example.com/feed" },
    };

    private static SyndicationItem MakeItem(string title, string? link, DateTimeOffset? date, string summary)
    {
        var item = new SyndicationItem
        {
            Title = new TextSyndicationContent(title),
            Summary = new TextSyndicationContent(summary),
        };
        if (link is not null)
            item.Links.Add(new SyndicationLink(new Uri(link)));
        if (date.HasValue)
            item.PublishDate = date.Value;
        return item;
    }

    private static LoadedFeed MakeFeed(string sourceTitle, params SyndicationItem[] items)
    {
        var feed = new LoadedFeed { SourceTitle = sourceTitle };
        foreach (var item in items)
            feed.Items.Add(item);
        return feed;
    }

    [Fact]
    public void Include_regex_keeps_matching_items()
    {
        var config = BaseConfig();
        config.Include.Add("(?i)release|security");
        var merger = new FeedMerger(config);

        var feed = MakeFeed("Feed A",
            MakeItem("Release 1.0", "https://a.com/1", null, "new release"),
            MakeItem("Random post", "https://a.com/2", null, "nothing here"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(2, result.ItemsIn);
        Assert.Equal(1, result.ItemsOut);
        Assert.Equal("Release 1.0", result.Feed.Items.First().Title.Text);
    }

    [Fact]
    public void Exclude_regex_drops_matching_items()
    {
        var config = BaseConfig();
        config.Exclude.Add("(?i)sponsored");
        var merger = new FeedMerger(config);

        var feed = MakeFeed("Feed A",
            MakeItem("Good post", "https://a.com/1", null, "hello"),
            MakeItem("Sponsored deal", "https://a.com/2", null, "sponsored content"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(2, result.ItemsIn);
        Assert.Equal(1, result.ItemsOut);
        Assert.Equal("Good post", result.Feed.Items.First().Title.Text);
    }

    [Fact]
    public void Old_items_dropped_but_undated_kept()
    {
        var config = BaseConfig();
        config.MaxAgeDays = 30;
        var merger = new FeedMerger(config);

        var now = DateTimeOffset.UtcNow;
        var feed = MakeFeed("Feed A",
            MakeItem("Old", "https://a.com/old", now.AddDays(-60), "old"),
            MakeItem("New", "https://a.com/new", now.AddDays(-1), "new"),
            MakeItem("Undated", "https://a.com/undated", null, "no date"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(3, result.ItemsIn);
        Assert.Equal(2, result.ItemsOut);
        Assert.Contains(result.Feed.Items, i => i.Title.Text == "New");
        Assert.Contains(result.Feed.Items, i => i.Title.Text == "Undated");
        Assert.DoesNotContain(result.Feed.Items, i => i.Title.Text == "Old");
    }

    [Fact]
    public void Bad_rss_date_does_not_abort_other_items_or_feeds()
    {
        using var reader = XmlReader.Create(new StringReader("""
            <rss version="2.0"><channel><title>RSS</title>
              <item><title>Broken date</title><pubDate>not a date</pubDate></item>
              <item><title>Sibling</title></item>
            </channel></rss>
            """));
        var rss = SyndicationFeed.Load(reader);
        var other = MakeFeed("Other", MakeItem("Other item", null, null, "x"));

        var result = new FeedMerger(BaseConfig()).Merge(new[] { MakeFeed("RSS", rss.Items.ToArray()), other });

        Assert.Equal(3, result.ItemsOut);
        Assert.Equal(default, result.Feed.Items.Single(i => i.Title.Text == "Broken date").PublishDate);
    }

    [Fact]
    public void Atom_uses_updated_when_published_is_missing_or_invalid()
    {
        var recent = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1));
        var old = recent.AddDays(-60);
        using var reader = XmlReader.Create(new StringReader($"""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><title>Recent</title><updated>{recent:O}</updated></entry>
              <entry><title>Old</title><updated>{old:O}</updated></entry>
              <entry><title>Published first</title><published>{old:O}</published><updated>{recent:O}</updated></entry>
              <entry><title>Fallback</title><published>invalid</published><updated>{recent.AddDays(-1):O}</updated></entry>
              <entry><title>Undated</title><updated>invalid</updated></entry>
            </feed>
            """));
        var atom = SyndicationFeed.Load(reader);

        var result = new FeedMerger(BaseConfig()).Merge(new[] { MakeFeed("Atom", atom.Items.ToArray()) });

        Assert.Collection(result.Feed.Items,
            first => Assert.Equal(recent, first.PublishDate),
            second => Assert.Equal(recent.AddDays(-1), second.PublishDate),
            last => Assert.Equal("Undated", last.Title.Text));
    }

    [Fact]
    public void Atom_prefers_article_links_and_resolves_xml_base_before_deduplication()
    {
        using var reader = XmlReader.Create(new StringReader("""
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="https://example.com/blog/">
              <entry><title>Post</title>
                <link rel="self" href="https://api.example.com/entry/1" />
                <link rel="alternate" href="post" />
              </entry>
              <entry><title>Duplicate</title><link href="https://example.com/blog/post" /></entry>
            </feed>
            """));
        var atom = SyndicationFeed.Load(reader);

        var result = new FeedMerger(BaseConfig()).Merge(new[] { MakeFeed("Atom", atom.Items.ToArray()) });

        var item = Assert.Single(result.Feed.Items);
        Assert.Equal("Post", item.Title.Text);
        Assert.Equal("https://example.com/blog/post", Assert.Single(item.Links).Uri.AbsoluteUri);
    }

    [Fact]
    public void Atom_skips_unresolved_links_before_preferring_articles_over_other_absolute_links()
    {
        using var reader = XmlReader.Create(new StringReader("""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><title>First</title>
                <link rel="alternate" href="post" />
                <link rel="self" href="https://example.com/first" />
              </entry>
              <entry><title>Second</title>
                <link href="post" />
                <link rel="self" href="https://api.example.org/second" />
                <link rel="alternate" href="https://example.org/second" />
              </entry>
            </feed>
            """));
        var atom = SyndicationFeed.Load(reader);

        var result = new FeedMerger(BaseConfig()).Merge(new[] { MakeFeed("Atom", atom.Items.ToArray()) });

        Assert.Equal(2, result.ItemsOut);
        var links = result.Feed.Items.Select(i => Assert.Single(i.Links).Uri.AbsoluteUri).ToList();
        Assert.Contains("https://example.com/first", links);
        Assert.Contains("https://example.org/second", links);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../blog/")]
    public void Unresolved_links_fall_back_to_title_deduplication_across_feeds(string? basePath)
    {
        SyndicationItem RelativeItem(string title, string path)
        {
            var item = MakeItem(title, null, null, "");
            item.Links.Add(new SyndicationLink(new Uri(path, UriKind.Relative))
            {
                BaseUri = basePath is null ? null : new Uri(basePath, UriKind.Relative),
            });
            return item;
        }
        var first = MakeFeed("A", RelativeItem("First", "post"));
        var second = MakeFeed("B", RelativeItem("Second", "post"), RelativeItem("First", "other"));

        var result = new FeedMerger(BaseConfig()).Merge(new[] { first, second });

        Assert.Equal(2, result.ItemsOut);
        Assert.Contains(result.Feed.Items, i => i.Title.Text == "Second");
        Assert.All(result.Feed.Items, i => Assert.Empty(i.Links));
    }

    [Fact]
    public void Large_max_age_does_not_underflow_the_calendar()
    {
        var config = BaseConfig();
        config.MaxAgeDays = int.MaxValue;
        var feed = MakeFeed("News", MakeItem("Item", null, DateTimeOffset.UtcNow.AddDays(-60), "x"));

        Assert.Single(new FeedMerger(config).Merge(new[] { feed }).Feed.Items);
    }

    [Fact]
    public void Deduplicates_by_normalized_link()
    {
        var config = BaseConfig();
        var merger = new FeedMerger(config);

        var now = DateTimeOffset.UtcNow;
        var feed = MakeFeed("Feed A",
            MakeItem("Same", "https://a.com/post/", now.AddDays(-1), "x"),
            MakeItem("Same", "HTTPS://A.COM/post", now.AddDays(-2), "x"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(2, result.ItemsIn);
        Assert.Equal(1, result.ItemsOut);
    }

    [Fact]
    public void Deduplicates_by_title_when_link_missing()
    {
        var config = BaseConfig();
        var merger = new FeedMerger(config);

        var feed = MakeFeed("Feed A",
            MakeItem("Same title", null, null, "x"),
            MakeItem("Same title", null, null, "y"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(1, result.ItemsOut);
    }

    [Fact]
    public void Sorts_newest_first_and_applies_max_items()
    {
        var config = BaseConfig();
        config.MaxItems = 2;
        var merger = new FeedMerger(config);

        var now = DateTimeOffset.UtcNow;
        var feed = MakeFeed("Feed A",
            MakeItem("Oldest", "https://a.com/1", now.AddDays(-3), "x"),
            MakeItem("Newest", "https://a.com/2", now.AddDays(-1), "x"),
            MakeItem("Middle", "https://a.com/3", now.AddDays(-2), "x"));

        var result = merger.Merge(new[] { feed });

        Assert.Equal(2, result.ItemsOut);
        Assert.Equal("Newest", result.Feed.Items.First().Title.Text);
    }

    [Fact]
    public void Categories_are_source_titles()
    {
        var config = BaseConfig();
        var merger = new FeedMerger(config);

        var feed = MakeFeed("Source Name",
            MakeItem("Item", "https://a.com/1", null, "x"));

        var result = merger.Merge(new[] { feed });

        var category = result.Feed.Items.First().Categories.First();
        Assert.Equal("Source Name", category.Name);
    }
}
