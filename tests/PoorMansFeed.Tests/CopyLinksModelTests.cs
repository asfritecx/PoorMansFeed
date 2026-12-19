using System.Reflection;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>
/// The Copy links dialog's model: each row shows its key and its link without the SAS, and copies the whole link.
/// </summary>
public sealed class CopyLinksModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    private const string Container = "https://acct.blob.core.windows.net/feeds";
    private const string ReadLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=SENTINEL";
    private const string Ipv4 = "fortigate/AS64500_ipv4.txt";
    private const string Ipv6 = "fortigate/AS64500_ipv6.txt";

    private readonly List<string> _copied = [];

    private static string Link(string key, string readLink = ReadLink) =>
        BlobLinks.ConnectorLink(BlobLinks.CheckReadLink(readLink, Now).Link!, key);

    private static CopyLinksPrompt Prompt(string caution = "", bool warning = false, string readLink = ReadLink) =>
        new("AS64500", [(Ipv4, Link(Ipv4, readLink)), (Ipv6, Link(Ipv6, readLink))], caution, warning);

    private CopyLinksModel Model(CopyLinksPrompt prompt) => new(prompt, text =>
    {
        _copied.Add(text);
        return Task.CompletedTask;
    });

    [Fact]
    public void Each_row_shows_its_key_its_link_without_the_query_its_family_and_its_length()
    {
        CopyLinksModel model = Model(Prompt());

        Assert.Equal("Links for AS64500", model.TitleText);
        Assert.Equal(AppText.CopyLinksMessage, model.MessageText);
        Assert.Equal([Ipv4, Ipv6], model.Rows.Select(row => row.KeyText));
        Assert.Equal([Container + "/" + Ipv4, Container + "/" + Ipv6], model.Rows.Select(row => row.TooltipText));
        Assert.Equal(["Copy the link to " + Ipv4, "Copy the link to " + Ipv6], model.Rows.Select(row => row.CopyName));
        Assert.Equal(["IPv4" + AppText.Joiner + AppText.CopyLinkLength(model.Rows[0].Link.Length),
                      "IPv6" + AppText.Joiner + AppText.CopyLinkLength(model.Rows[1].Link.Length)],
                     model.Rows.Select(row => row.DetailText));
        Assert.All(model.Rows, row => Assert.False(row.IsTooLong));
        Assert.False(model.HasCaution);
        Assert.False(model.HasCopyStatus);
        Assert.Empty(_copied);
    }

    // A long feed name trims every key to the same start, so the caption tells the files apart
    [Theory]
    [InlineData("fortigate/AS64500_ipv4.txt", "IPv4")]
    [InlineData("fortigate/AS64500_ipv6.txt", "IPv6")]
    [InlineData("fortigate/AS64500.txt", "IPv4 and IPv6")]
    [InlineData("fortigate/AWS_ap-southeast-1_AMAZON_ap-southeast-1_ipv6.txt", "IPv6")]
    [InlineData("fortigate/AbuseIPDB_rolling_ipv4.txt", "IPv4")]
    public void A_rows_family_comes_from_its_files_name(string key, string family)
    {
        CopyLinksModel model = Model(new CopyLinksPrompt("Feed", [(key, Link(key))], "", false));

        Assert.StartsWith(family + AppText.Joiner, Assert.Single(model.Rows).DetailText);
    }

    [Fact]
    public void A_link_over_the_FortiGate_limit_is_marked_on_its_row()
    {
        string longLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&rscd=" + new string('a', 420) + "&sig=SENTINEL";
        CopyLinksModel model = Model(Prompt("1 caution.", warning: true, readLink: longLink));

        Assert.All(model.Rows, row => Assert.True(row.IsTooLong));
        Assert.All(model.Rows, row => Assert.EndsWith(AppText.Dash + "too long for a FortiGate", row.DetailText));
        Assert.Equal("1 caution.", model.CautionText);
        Assert.True(model.HasCaution);
        Assert.True(model.IsCautionWarning);
    }

    [Fact]
    public async Task Copy_puts_exactly_the_rows_whole_link_on_the_clipboard_and_says_which()
    {
        CopyLinksModel model = Model(Prompt());

        await model.CopyCommand.ExecuteAsync(model.Rows[1]);

        Assert.Equal([Link(Ipv6)], _copied);
        Assert.Contains("sig=SENTINEL", _copied[0]);
        Assert.Equal("Copied the link to " + Ipv6, model.CopyStatusText);
        Assert.True(model.HasCopyStatus);

        await model.CopyCommand.ExecuteAsync(model.Rows[0]);

        Assert.Equal([Link(Ipv6), Link(Ipv4)], _copied);
        Assert.Equal("Copied the link to " + Ipv4, model.CopyStatusText);
    }

    [Fact]
    public async Task A_clipboard_that_throws_gives_the_failure_line()
    {
        var model = new CopyLinksModel(Prompt(), _ => throw new InvalidOperationException("clipboard unavailable"));

        await model.CopyCommand.ExecuteAsync(model.Rows[0]);

        Assert.Equal(AppText.CopyLinkCopyFailed, model.CopyStatusText);
        Assert.True(model.HasCopyStatus);
    }

    [Fact]
    public void Copy_needs_a_row()
    {
        CopyLinksModel model = Model(Prompt());

        Assert.False(model.CopyCommand.CanExecute(null));
        Assert.True(model.CopyCommand.CanExecute(model.Rows[0]));
    }

    [Fact]
    public async Task No_public_text_and_no_ToString_holds_the_SAS()
    {
        CopyLinksPrompt prompt = Prompt();
        CopyLinksModel model = Model(prompt);
        await model.CopyCommand.ExecuteAsync(model.Rows[0]);

        object[] shown = [prompt, model, .. prompt.Rows, .. model.Rows];
        foreach (object item in shown)
        {
            Assert.DoesNotContain("sig=", item.ToString() ?? "", StringComparison.Ordinal);
            foreach (PropertyInfo property in item.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(property => property.PropertyType == typeof(string)))
            {
                string text = (string?)property.GetValue(item) ?? "";
                Assert.False(text.Contains("SENTINEL", StringComparison.Ordinal) || text.Contains("sig=", StringComparison.Ordinal),
                    $"{item.GetType().Name}.{property.Name} holds the read link's signature.");
            }
        }
    }
}
