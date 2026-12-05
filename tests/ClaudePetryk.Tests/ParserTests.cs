using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

public class StatusLineCacheParserTests
{
    // rate_limits as Claude Code sends it (docs: statusline, Available data), copied verbatim by the tap.
    private const string Full = """
        {"schema":1,"writer":"tap","written_at":"2026-12-05T18:00:00Z",
         "rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1738425600},
                        "seven_day":{"used_percentage":41.2,"resets_at":1738857600},
                        "spend_limit":{"used_percentage":62.8,"resets_at":1740787200,"limit_usd":50},
                        "future_window":{"used_percentage":5},
                        "not_a_window":{"resets_at":1740787200}, "flag":true}}
        """;

    [Fact]
    public void Parses_full_file()
    {
        var s = StatusLineCacheParser.Parse(Full)!;
        Assert.Equal(UsageSource.StatusLine, s.Source);
        Assert.Equal(T("2026-12-05T18:00:00Z"), s.FetchedAtUtc);
        Assert.Equal(new UsageWindow(23.5, DateTimeOffset.FromUnixTimeSeconds(1738425600)), s.FiveHour);
        Assert.Equal(new UsageWindow(41.2, DateTimeOffset.FromUnixTimeSeconds(1738857600)), s.SevenDay);
        // Other windows go to the details panel; objects without a numeric used_percentage are not windows.
        Assert.Equal(new[]
        {
            new NamedUsageWindow("spend_limit", "Spend limit", new UsageWindow(62.8, DateTimeOffset.FromUnixTimeSeconds(1740787200))),
            new NamedUsageWindow("future_window", "Future window", new UsageWindow(5, null)),
        }, s.Extra);
    }

    [Fact]
    public void Either_window_may_be_absent_or_invalid()
    {
        var s = StatusLineCacheParser.Parse("""
            {"written_at":"2026-12-05T18:00:00Z","rate_limits":{"seven_day":{"resets_at":1738857600},"five_hour":{"used_percentage":150,"resets_at":null}}}
            """)!;
        Assert.Equal(new UsageWindow(150, null), s.FiveHour); // raw value; the aggregator clamps
        Assert.Null(s.SevenDay); // no used_percentage
        Assert.Empty(s.Extra);

        var none = StatusLineCacheParser.Parse("""{"schema":1,"written_at":"2026-12-05T18:00:00Z"}""")!;
        Assert.Null(none.FiveHour);
        Assert.Null(none.SevenDay);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("1e300")]
    [InlineData("\"1738425600\"")]
    public void Bad_resets_at_keeps_the_window_without_a_reset(string resetsAt)
    {
        var s = StatusLineCacheParser.Parse("""{"written_at":"2026-12-05T18:00:00Z","rate_limits":{"five_hour":{"used_percentage":10,"resets_at":RESETS}}}""".Replace("RESETS", resetsAt))!;
        Assert.Equal(new UsageWindow(10, null), s.FiveHour);
    }

    [Fact]
    public void Falls_back_to_file_time_when_written_at_is_missing_or_bad()
    {
        var fileTime = T("2026-12-05T17:00:00Z");
        Assert.Equal(fileTime, StatusLineCacheParser.Parse("""{"rate_limits":{}}""", fileTime)!.FetchedAtUtc);
        Assert.Equal(fileTime, StatusLineCacheParser.Parse("""{"written_at":"yesterday"}""", fileTime)!.FetchedAtUtc);
        Assert.Null(StatusLineCacheParser.Parse("""{"rate_limits":{}}"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"written_at\":\"2026-12-05T18:00:00Z\",\"rate_limits\":{\"five_hour\":{\"used_percentage\":2")]
    [InlineData("{\"schema\":2,\"written_at\":\"2026-12-05T18:00:00Z\"}")]
    [InlineData("{\"schema\":\"1\",\"written_at\":\"2026-12-05T18:00:00Z\"}")]
    public void Garbage_or_unknown_schema_gives_null(string json) => Assert.Null(StatusLineCacheParser.Parse(json));

    [Fact]
    public void ReadFile_reports_missing_fresh_old_and_corrupt()
    {
        using var dir = new TempDir();
        var path = dir.File("statusline_rate_limits.json");
        var now = T("2026-12-05T18:10:00Z");
        var fresh = TimeSpan.FromMinutes(3);

        Assert.Equal((null, SourceStatus.ClaudeCodeNotSeen), StatusLineCacheParser.ReadFile(path, now, fresh));

        File.WriteAllText(path, """{"schema":1,"written_at":"2026-12-05T18:08:00Z","rate_limits":{"five_hour":{"used_percentage":5}}}""");
        var (snap, status) = StatusLineCacheParser.ReadFile(path, now, fresh);
        Assert.Equal(SourceStatus.Ok, status);
        Assert.Equal(5, snap!.FiveHour!.UsedPct);

        File.WriteAllText(path, """{"schema":1,"written_at":"2026-12-05T18:00:00Z","rate_limits":{}}""");
        (snap, status) = StatusLineCacheParser.ReadFile(path, now, fresh);
        Assert.Equal(SourceStatus.ClaudeCodeNotSeen, status);
        Assert.NotNull(snap); // old data is still shown

        File.WriteAllText(path, "{ broken");
        Assert.Equal((null, SourceStatus.Error), StatusLineCacheParser.ReadFile(path, now, fresh));
    }

    [Fact]
    public void A_written_at_in_the_future_counts_as_now()
    {
        // Written while the clock was a year ahead: it would look fresh (and hold source B back) for a year.
        using var dir = new TempDir();
        var path = dir.File("statusline_rate_limits.json");
        File.WriteAllText(path, """{"schema":1,"written_at":"2027-12-05T18:00:00Z","rate_limits":{"five_hour":{"used_percentage":5}}}""");
        var now = T("2026-12-05T18:10:00Z");
        var (snap, status) = StatusLineCacheParser.ReadFile(path, now, TimeSpan.FromMinutes(3));
        Assert.Equal(now, snap!.FetchedAtUtc);
        Assert.Equal(SourceStatus.Ok, status);
    }
}

public class OAuthUsageParserTests
{
    private static readonly DateTimeOffset Fetched = T("2026-09-05T10:00:00Z");

    // Shape seen in September 2026: both old keys and limits[] (docs/recon/statusline_and_usage.md, B.3).
    private const string BothShapes = """
        {
          "five_hour":  { "utilization": 48.0, "resets_at": "2026-09-05T12:59:59.966454+00:00", "limit_dollars": null, "locked_reason": null },
          "seven_day":  { "utilization": 64.0, "resets_at": "2026-09-11T20:59:59.966479+00:00" },
          "seven_day_oauth_apps": null, "seven_day_opus": null,
          "seven_day_sonnet": { "utilization": 2.0, "resets_at": "2026-09-11T20:59:59.966479+00:00" },
          "seven_day_cowork": null, "tangelo": null, "iguana_necktie": null,
          "nimbus_quill": { "utilization": 0.0, "resets_at": null },
          "extra_usage": { "is_enabled": true, "monthly_limit": null, "used_credits": 0.0, "utilization": null, "currency": "EUR" },
          "limits": [
            { "kind": "session", "group": "session", "percent": 50, "severity": "normal", "resets_at": "2026-09-05T12:59:59.966454+00:00", "scope": null, "is_active": true },
            { "kind": "weekly_all", "group": "weekly", "percent": 66, "severity": "normal", "resets_at": "2026-09-11T20:59:59.966479+00:00", "scope": null, "is_active": false }
          ],
          "spend": { "used": { "amount_minor": 0, "currency": "EUR", "exponent": 2 }, "limit": null, "percent": 0 },
          "member_dashboard_available": false
        }
        """;

    [Fact]
    public void Both_shapes_prefer_limits_and_keep_other_windows_as_extras()
    {
        var s = OAuthUsageParser.Parse(BothShapes, Fetched)!;
        Assert.Equal(UsageSource.OAuth, s.Source);
        Assert.Equal(Fetched, s.FetchedAtUtc);
        Assert.Equal(new UsageWindow(50, T("2026-09-05T12:59:59.966454Z")), s.FiveHour);
        Assert.Equal(new UsageWindow(66, T("2026-09-11T20:59:59.966479Z")), s.SevenDay);
        // null windows (seven_day_opus, tangelo, ...) and extra_usage with null utilization are absent, not 0 %
        Assert.Equal(new[] { "seven_day_sonnet", "nimbus_quill" }, s.Extra.Select(e => e.Key));
        Assert.Equal(new[] { "Sonnet", "Nimbus quill" }, s.Extra.Select(e => e.DisplayName));
        Assert.Equal(new UsageWindow(0, null), s.Extra[1].Window);
    }

    [Fact]
    public void Old_shape_only()
    {
        var s = OAuthUsageParser.Parse("""
            {"five_hour":{"utilization":12.5,"resets_at":"2026-09-05T12:00:00Z"},"seven_day":null,
             "seven_day_opus":{"utilization":7,"resets_at":"2026-09-11T20:00:00Z"}}
            """, Fetched)!;
        Assert.Equal(new UsageWindow(12.5, T("2026-09-05T12:00:00Z")), s.FiveHour);
        Assert.Null(s.SevenDay);
        Assert.Equal(new NamedUsageWindow("seven_day_opus", "Opus", new UsageWindow(7, T("2026-09-11T20:00:00Z"))), Assert.Single(s.Extra));
    }

    [Fact]
    public void New_shape_only_with_scoped_and_future_kinds()
    {
        var s = OAuthUsageParser.Parse("""
            {"limits":[
              {"kind":"session","percent":10,"resets_at":"2026-09-05T12:00:00Z"},
              {"kind":"weekly_all","percent":20.5,"resets_at":"2026-09-11T20:00:00Z"},
              {"kind":"weekly_scoped","percent":30,"resets_at":"2026-09-11T20:00:00Z","scope":{"model":{"display_name":"Opus"}}},
              {"kind":"monthly_spend","percent":40,"resets_at":null},
              {"kind":"weekly_scoped","percent":50,"scope":{"surface":{"display_name":"Claude Code"}}}
            ]}
            """, Fetched)!;
        Assert.Equal(10, s.FiveHour!.UsedPct);
        Assert.Equal(20.5, s.SevenDay!.UsedPct);
        Assert.Equal(new[] { "model:Opus", "limit:monthly_spend", "limit:weekly_scoped" }, s.Extra.Select(e => e.Key));
        Assert.Equal(new[] { "Opus", "Monthly spend", "Weekly scoped" }, s.Extra.Select(e => e.DisplayName));
    }

    [Theory]
    [InlineData("Opus")]
    [InlineData("Claude Opus 4.5")]
    public void Scoped_model_window_is_not_duplicated_by_its_old_key(string model)
    {
        var s = OAuthUsageParser.Parse("""
            {"seven_day_opus":{"utilization":7,"resets_at":"2026-09-11T20:00:00Z"},
             "seven_day_sonnet":{"utilization":3,"resets_at":"2026-09-11T20:00:00Z"},
             "limits":[{"kind":"weekly_scoped","percent":8,"resets_at":"2026-09-11T20:00:00Z","scope":{"model":{"display_name":"MODEL"}}}]}
            """.Replace("MODEL", model), Fetched)!;
        Assert.Equal(new[] { "model:" + model, "seven_day_sonnet" }, s.Extra.Select(e => e.Key));
        Assert.Equal(8, s.Extra[0].Window.UsedPct);
    }

    [Fact]
    public void Extra_usage_is_shown_only_with_numeric_utilization()
    {
        var s = OAuthUsageParser.Parse("""{"five_hour":null,"extra_usage":{"is_enabled":true,"monthly_limit":5000,"used_credits":1875,"utilization":37.5}}""", Fetched)!;
        Assert.Equal(new NamedUsageWindow("extra_usage", "Extra usage", new UsageWindow(37.5, null)), Assert.Single(s.Extra));

        Assert.Empty(OAuthUsageParser.Parse("""{"five_hour":null,"extra_usage":{"is_enabled":false,"utilization":"37.5"}}""", Fetched)!.Extra);
    }

    [Fact]
    public void Old_keys_fill_a_window_that_limits_does_not_have()
    {
        var s = OAuthUsageParser.Parse("""
            {"limits":[{"kind":"session","percent":10,"resets_at":"2026-09-05T12:00:00Z"}],
             "five_hour":{"utilization":99,"resets_at":"2026-09-05T12:00:00Z"},
             "seven_day":{"utilization":64,"resets_at":"2026-09-11T20:00:00Z"}}
            """, Fetched)!;
        Assert.Equal(10, s.FiveHour!.UsedPct); // limits[] wins
        Assert.Equal(new UsageWindow(64, T("2026-09-11T20:00:00Z")), s.SevenDay); // no weekly_all row: the old key fills in
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"usage":{"five_hour":{"utilization":10}}}""")]
    [InlineData("""{"extra_usage":{"utilization":37.5}}""")]
    public void A_body_without_any_window_key_is_an_unknown_shape(string json) => Assert.Null(OAuthUsageParser.Parse(json, Fetched));

    [Fact]
    public void Wrong_types_are_skipped_not_coerced()
    {
        var s = OAuthUsageParser.Parse("""
            {"limits":[{"kind":"session","percent":"48"},{"kind":"weekly_all","percent":true},{"percent":5},"junk",42],
             "five_hour":{"utilization":"12"},
             "seven_day":{"utilization":33,"resets_at":1738857600}}
            """, Fetched)!;
        Assert.Null(s.FiveHour);
        Assert.Equal(new UsageWindow(33, null), s.SevenDay); // bad resets_at keeps the percentage
        Assert.Empty(s.Extra);
    }

    [Fact]
    public void Free_account_with_null_windows_is_an_empty_snapshot()
    {
        var s = OAuthUsageParser.Parse("""{"five_hour":null,"seven_day":null,"limits":[]}""", Fetched)!;
        Assert.Null(s.FiveHour);
        Assert.Null(s.SevenDay);
        Assert.Empty(s.Extra);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>502 Bad Gateway</html>")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("{\"five_hour\":{\"utilization\":4")]
    [InlineData("{\"error\":{\"message\":\"Rate limited. Please try again later.\",\"type\":\"rate_limit_error\"}}")]
    public void Garbage_or_error_body_gives_null(string json) => Assert.Null(OAuthUsageParser.Parse(json, Fetched));
}
