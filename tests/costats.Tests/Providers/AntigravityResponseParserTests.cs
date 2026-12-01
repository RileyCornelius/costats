using costats.Infrastructure.Providers.Antigravity;
using Xunit;

namespace costats.Tests.Providers;

public sealed class AntigravityResponseParserTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-29T22:00:00Z");

    private const string Summary = """
        {"response":{"groups":[
          {"displayName":"Gemini Models","buckets":[
            {"bucketId":"gemini-weekly","displayName":"Weekly Limit Remaining","window":"weekly","remainingFraction":0.48,"resetTime":"2026-12-06T03:24:02Z"},
            {"bucketId":"gemini-5h","displayName":"Five Hour Limit Remaining","window":"5h","remainingFraction":0.8,"resetTime":"2026-11-30T01:21:06Z"}]},
          {"displayName":"Claude and GPT models","buckets":[
            {"bucketId":"3p-weekly","window":"weekly","remainingFraction":1},
            {"bucketId":"3p-5h","window":"5h","remainingFraction":1}]}]}}
        """;

    [Fact]
    public void ParseQuotaSummary_ReadsPoolsWindowsAndFractions()
    {
        var buckets = AntigravityResponseParser.ParseQuotaSummary(Summary, Now);

        Assert.NotNull(buckets);
        Assert.Equal(4, buckets.Count);

        var gemini5h = Assert.Single(buckets, b => b.BucketId == "gemini-5h");
        Assert.Equal(AntigravityPool.Gemini, gemini5h.Pool);
        Assert.Equal(AntigravityWindow.FiveHour, gemini5h.Window);
        Assert.Equal(0.8, gemini5h.RemainingFraction);
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T01:21:06Z"), gemini5h.ResetTime);
        Assert.True(gemini5h.IsStandard);

        var thirdPartyWeekly = Assert.Single(buckets, b => b.BucketId == "3p-weekly");
        Assert.Equal(AntigravityPool.ThirdParty, thirdPartyWeekly.Pool);
        Assert.Equal(AntigravityWindow.Weekly, thirdPartyWeekly.Window);
        Assert.Equal(1, thirdPartyWeekly.RemainingFraction);
        Assert.Null(thirdPartyWeekly.ResetTime);
    }

    [Fact]
    public void ParseQuotaSummary_AcceptsRootGroupsAndAlternateFieldNames()
    {
        const string json = """
            {"groups":[{"name":"Gemini Models","buckets":[
              {"id":"gemini-5h","name":"Five Hour Limit Remaining","remaining":{"case":"remainingFraction","value":0.25},"resetTime":"2026-11-30T01:00:00Z"},
              {"id":"gemini-weekly","remaining":{"remainingFraction":0.5},"resetTime":"2026-12-05T00:00:00Z"}]}]}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now);

        Assert.NotNull(buckets);
        Assert.Equal(0.25, Assert.Single(buckets, b => b.BucketId == "gemini-5h").RemainingFraction);
        var weekly = Assert.Single(buckets, b => b.BucketId == "gemini-weekly");
        Assert.Equal(0.5, weekly.RemainingFraction);
        Assert.Equal(AntigravityWindow.Weekly, weekly.Window);
    }

    [Fact]
    public void ParseQuotaSummary_MissingFractionWithFutureReset_IsExhausted()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
              {"bucketId":"gemini-5h","window":"5h","resetTime":"2026-11-30T01:00:00Z"},
              {"bucketId":"gemini-weekly","window":"weekly"}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now);

        Assert.NotNull(buckets);
        Assert.Equal(0, Assert.Single(buckets, b => b.BucketId == "gemini-5h").RemainingFraction);
        Assert.Null(Assert.Single(buckets, b => b.BucketId == "gemini-weekly").RemainingFraction);
    }

    [Fact]
    public void ParseQuotaSummary_NonFiniteFractionsAndMillisecondResets_AreUnknownNotFatal()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
              {"bucketId":"gemini-5h","window":"5h","remainingFraction":"NaN","resetTime":"2026-11-30T01:00:00Z"},
              {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.5,"resetTime":1796083200000}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now);

        Assert.NotNull(buckets);
        Assert.Null(Assert.Single(buckets, b => b.BucketId == "gemini-5h").RemainingFraction);
        var weekly = Assert.Single(buckets, b => b.BucketId == "gemini-weekly");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796083200000), weekly.ResetTime);
    }

    [Fact]
    public void ParseQuotaSummary_SkipsDisabledBuckets()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
              {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9,"disabled":true},
              {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.7}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now);

        Assert.NotNull(buckets);
        Assert.Equal("gemini-weekly", Assert.Single(buckets).BucketId);
    }

    [Fact]
    public void ParseQuotaSummary_ReturnsNull_WhenNoGroups()
    {
        Assert.Null(AntigravityResponseParser.ParseQuotaSummary("""{"response":{}}""", Now));
        Assert.Null(AntigravityResponseParser.ParseQuotaSummary("""{"response":{"groups":[]}}""", Now));
    }

    [Fact]
    public void SelectBucket_PrefersStandardBucketOverExtraGroups()
    {
        const string json = """
            {"response":{"groups":[
              {"displayName":"Gemini Models","buckets":[
                {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.8,"resetTime":"2026-11-30T01:00:00Z"},
                {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.6,"resetTime":"2026-12-05T00:00:00Z"}]},
              {"displayName":"Gemini 4 Argon","buckets":[
                {"bucketId":"gemini-argon-wtu-weekly","window":"weekly","remainingFraction":0.05,"resetTime":"2026-12-05T00:00:00Z"}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now)!;
        var weekly = AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.Weekly);
        var fiveHour = AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.FiveHour);

        Assert.Equal("gemini-weekly", weekly?.BucketId);
        Assert.Equal("gemini-5h", fiveHour?.BucketId);
    }

    [Fact]
    public void SelectBucket_FallsBackToExtraGroups_WhenNoStandardBucket()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini 4 Argon","buckets":[
              {"bucketId":"gemini-argon-wtu-weekly","window":"weekly","remainingFraction":0.3}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now)!;

        Assert.Equal("gemini-argon-wtu-weekly", AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.Weekly)?.BucketId);
        Assert.Null(AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.FiveHour));
        Assert.Null(AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.ThirdParty, AntigravityWindow.Weekly));
    }

    [Fact]
    public void SelectBucket_IgnoresUnknownUsage()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
              {"bucketId":"gemini-5h","window":"5h"},
              {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.9}]}]}}
            """;

        var buckets = AntigravityResponseParser.ParseQuotaSummary(json, Now)!;

        Assert.Null(AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.FiveHour));
        Assert.Equal("gemini-weekly", AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.Weekly)?.BucketId);
    }

    [Fact]
    public void ParseUserStatus_ReadsIdentityPlanAndModelRows()
    {
        const string json = """
            {"userStatus":{
              "email":"person@example.com",
              "planStatus":{"planInfo":{"planName":"Pro"}},
              "userTier":{"id":"g1-ultra-tier","name":"Google AI Ultra"},
              "cascadeModelConfigData":{"clientModelConfigs":[
                {"label":"Gemini 4 Neon (High)","modelId":"gemini-4-neon-high","quotaInfo":{"remainingFraction":0.4,"resetTime":"2026-11-30T01:00:00Z"}},
                {"label":"Claude Sonnet 5.5 (High)","modelId":"claude-sonnet-5-5-high","quotaInfo":{"remainingFraction":1,"resetTime":"2026-11-30T04:00:00Z"}},
                {"label":"Gemini Flash Lite","modelId":"gemini-flash-lite","quotaInfo":{"remainingFraction":0.1,"resetTime":"2026-11-30T01:00:00Z"}},
                {"label":"Disabled model","modelId":"gemini-old","disabled":true,"quotaInfo":{}}]}}}
            """;

        var status = AntigravityResponseParser.ParseUserStatus(json, Now);

        Assert.NotNull(status);
        Assert.Equal("person@example.com", status.Email);
        Assert.Equal("Ultra", status.Plan);
        Assert.Equal(2, status.ModelBuckets.Count);

        var gemini = Assert.Single(status.ModelBuckets, b => b.Pool == AntigravityPool.Gemini);
        Assert.Equal(0.4, gemini.RemainingFraction);
        Assert.Equal(AntigravityWindow.FiveHour, gemini.Window);
        Assert.Single(status.ModelBuckets, b => b.Pool == AntigravityPool.ThirdParty);
    }

    [Fact]
    public void ParseQuotaSummary_ReadsAgyPrintModeOutput()
    {
        var buckets = AntigravityResponseParser.ParseQuotaSummary(AntigravityUsageFetcherTests.AgyUsageJson, Now)!;

        var weekly = AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.Weekly)!;
        Assert.Equal("gemini-weekly", weekly.BucketId);
        Assert.Equal(0.0173, weekly.RemainingFraction);
        Assert.Equal(DateTimeOffset.Parse("2099-12-06T03:24:02Z"), weekly.ResetTime);
        Assert.Equal(1, AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.Gemini, AntigravityWindow.FiveHour)!.RemainingFraction);

        // The Unix epoch means "no reset scheduled".
        Assert.Null(AntigravityResponseParser.SelectBucket(buckets, AntigravityPool.ThirdParty, AntigravityWindow.Weekly)!.ResetTime);
    }

    [Theory]
    [InlineData("""{"status":"ERROR","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-5h","window":"5h","remaining_fraction":1}]}]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"help","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-5h","window":"5h","remaining_fraction":1}]}]}}}""")]
    public void ParseQuotaSummary_RejectsFailedOrOtherAgyCommands(string json)
    {
        Assert.Null(AntigravityResponseParser.ParseQuotaSummary(json, Now));
    }

    [Theory]
    [InlineData("1.5.20", "1.5.20")]
    [InlineData("agy version v1.1.11\r\n", "1.1.11")]
    [InlineData("unknown", null)]
    public void AgyParseVersion_ReadsVersionOutput(string output, string? expected)
    {
        Assert.Equal(expected is null ? null : Version.Parse(expected), AgyUsageRunner.ParseVersion(output));
    }

    [Theory]
    [InlineData("Google AI Ultra", "Ultra")]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Plus", "Plus")]
    [InlineData("g1-pro-tier", "Pro")]
    [InlineData("Free", "Simply")]
    [InlineData("standard-tier", "Simply")]
    [InlineData(null, null)]
    public void NormalizePlan_MapsTiersToChipLabels(string? tier, string? expected)
    {
        Assert.Equal(expected, AntigravityResponseParser.NormalizePlan(tier));
    }

    [Fact]
    public void ParseUserStatus_FallsBackToPlanName_WhenNoUserTier()
    {
        var status = AntigravityResponseParser.ParseUserStatus(
            """{"userStatus":{"planStatus":{"planInfo":{"planName":"Pro"}}}}""",
            Now);

        Assert.NotNull(status);
        Assert.Equal("Pro", status.Plan);
        Assert.Empty(status.ModelBuckets);
    }

    [Theory]
    [InlineData("weekly", null, AntigravityWindow.Weekly)]
    [InlineData("5h", null, AntigravityWindow.FiveHour)]
    [InlineData(null, "gemini-weekly", AntigravityWindow.Weekly)]
    [InlineData(null, "3p-5h", AntigravityWindow.FiveHour)]
    [InlineData(null, "session-limit", AntigravityWindow.FiveHour)]
    public void ClassifyWindow_UsesWindowThenBucketId(string? window, string? bucketId, AntigravityWindow expected)
    {
        Assert.Equal(expected, AntigravityResponseParser.ClassifyWindow(window, bucketId, null, null, Now));
    }

    [Fact]
    public void ClassifyWindow_InfersFromResetDistance_WhenNoHints()
    {
        Assert.Equal(AntigravityWindow.FiveHour, AntigravityResponseParser.ClassifyWindow(null, null, null, Now.AddHours(3), Now));
        Assert.Equal(AntigravityWindow.Weekly, AntigravityResponseParser.ClassifyWindow(null, null, null, Now.AddDays(3), Now));
        Assert.Equal(AntigravityWindow.Unknown, AntigravityResponseParser.ClassifyWindow(null, null, null, null, Now));
    }

    [Fact]
    public void ParseQuotaSummary_TreatsEpochResetAsUnset()
    {
        const string json = """
            {"response":{"groups":[{"displayName":"Gemini Models","buckets":[
              {"bucketId":"gemini-5h","window":"5h","resetTime":"1970-01-01T00:00:00Z"}]}]}}
            """;

        var bucket = Assert.Single(AntigravityResponseParser.ParseQuotaSummary(json, Now)!);

        Assert.Null(bucket.ResetTime);
        Assert.Null(bucket.RemainingFraction);
    }
}
