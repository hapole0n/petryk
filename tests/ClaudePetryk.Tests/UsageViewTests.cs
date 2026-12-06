using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

public class UsageAggregatorTests
{
    private static readonly DateTimeOffset Now = T("2026-12-10T14:00:00Z");

    private static UsageSnapshot Snap(UsageSource source, DateTimeOffset at, UsageWindow? five = null, UsageWindow? seven = null,
        NamedUsageWindow[]? extra = null) => new(five, seven, extra ?? [], at, source);

    private static UsageWindow W(double used, DateTimeOffset? reset = null) => new(used, reset);

    private static UsageView Compose(UsageSnapshot? a, UsageSnapshot? b,
        SourceStatus statusA = SourceStatus.Ok, SourceStatus statusB = SourceStatus.Ok) =>
        UsageAggregator.Compose(a, b, statusA, statusB, Now, Warsaw);

    [Fact]
    public void No_data_at_all_is_stale_with_a_reason()
    {
        var v = Compose(null, null, SourceStatus.ClaudeCodeNotSeen, SourceStatus.NoData);
        Assert.False(v.HasData);
        Assert.Null(v.FiveHour);
        Assert.Null(v.SevenDay);
        Assert.Empty(v.Extra);
        Assert.Null(v.UpdatedAtUtc);
        Assert.Null(v.Source);
        Assert.True(v.IsStale);
        Assert.Equal(SourceStatus.ClaudeCodeNotSeen, v.StaleReason);
        Assert.NotNull(v.StaleDetail);
    }

    [Fact]
    public void Freshest_snapshot_wins()
    {
        var a = Snap(UsageSource.StatusLine, Now.AddMinutes(-1), W(30, Now.AddHours(2)), W(40, Now.AddDays(3)));
        var b = Snap(UsageSource.OAuth, Now.AddMinutes(-5), W(50, Now.AddHours(2)), W(60, Now.AddDays(3)));

        var v = Compose(a, b);
        Assert.Equal(70, v.FiveHour!.LeftPct);
        Assert.Equal(60, v.SevenDay!.LeftPct);
        Assert.Equal(UsageSource.StatusLine, v.Source);
        Assert.Equal(Now.AddMinutes(-1), v.UpdatedAtUtc);
        Assert.False(v.IsStale);
        Assert.Equal(SourceStatus.Ok, v.StaleReason);
        Assert.Null(v.StaleDetail);

        v = Compose(a with { FetchedAtUtc = Now.AddMinutes(-9) }, b);
        Assert.Equal(50, v.FiveHour!.LeftPct);
        Assert.Equal(UsageSource.OAuth, v.Source);
    }

    [Fact]
    public void A_window_missing_from_the_newest_snapshot_comes_from_the_older_one()
    {
        var a = Snap(UsageSource.StatusLine, Now.AddMinutes(-1), five: null, seven: W(40, Now.AddDays(3)));
        var b = Snap(UsageSource.OAuth, Now.AddMinutes(-30), W(50, Now.AddHours(2)), W(60, Now.AddDays(3)));
        var v = Compose(a, b);
        Assert.Equal(50, v.FiveHour!.LeftPct);
        Assert.Equal(60, v.SevenDay!.LeftPct);
    }

    [Fact]
    public void Extras_come_from_both_sources_newest_wins_per_key()
    {
        var a = Snap(UsageSource.StatusLine, Now.AddMinutes(-1), extra: [new("model:Opus", "Opus", W(10))]);
        var b = Snap(UsageSource.OAuth, Now.AddMinutes(-5), extra: [new("model:opus", "opus", W(20)), new("seven_day_sonnet", "Sonnet", W(5))]);
        var v = Compose(a, b);
        Assert.Equal(new[] { ("Opus", 90), ("Sonnet", 95) }, v.Extra.Select(e => (e.Label, e.LeftPct)));
    }

    [Fact]
    public void Passed_five_hour_reset_is_assumed_full_with_unknown_next_reset()
    {
        var b = Snap(UsageSource.OAuth, Now.AddMinutes(-3), W(97, Now.AddMinutes(-1)), W(60, Now.AddDays(3)));
        var v = Compose(null, b, SourceStatus.ClaudeCodeNotSeen);
        Assert.Equal(new WindowView("five_hour", "5h", 100, null, IsAssumedReset: true, Now.AddMinutes(-3)), v.FiveHour);
        Assert.Equal(Severity.Normal, v.FiveHour!.Severity);
        Assert.False(v.SevenDay!.IsAssumedReset);
    }

    [Theory]
    [InlineData(0, 7)] // exactly at resets_at
    [InlineData(60, 7)]
    [InlineData(8 * 24 * 60, 14)] // data older than a week: the next weekly boundary still lies ahead
    public void Passed_weekly_reset_assumes_the_next_one_a_week_later(int minutesAfterReset, int expectedDays)
    {
        var reset = Now.AddMinutes(-minutesAfterReset);
        var v = Compose(null, Snap(UsageSource.OAuth, reset.AddHours(-1), seven: W(90, reset)));
        Assert.Equal(new WindowView("seven_day", "7d", 100, reset.AddDays(expectedDays), IsAssumedReset: true, reset.AddHours(-1)), v.SevenDay);
    }

    [Fact]
    public void Passed_reset_of_an_extra_window_has_unknown_next_reset()
    {
        var v = Compose(null, Snap(UsageSource.OAuth, Now.AddMinutes(-3), extra: [new("extra_usage", "Extra usage", W(70, Now.AddMinutes(-1)))]));
        Assert.Equal(new WindowView("extra_usage", "Extra usage", 100, null, IsAssumedReset: true, Now.AddMinutes(-3)), Assert.Single(v.Extra));
    }

    [Theory]
    [InlineData("model:Opus")] // weekly_scoped in limits[]
    [InlineData("seven_day_opus")] // the same window in the old shape
    public void Passed_reset_of_a_per_model_weekly_window_assumes_the_next_one_a_week_later(string key)
    {
        var reset = Now.AddMinutes(-1);
        var v = Compose(null, Snap(UsageSource.OAuth, Now.AddMinutes(-3), extra: [new(key, "Opus", W(70, reset))]));
        Assert.Equal(reset.AddDays(7), Assert.Single(v.Extra).ResetsAtUtc);
    }

    [Fact]
    public void Each_row_keeps_the_time_of_the_snapshot_it_came_from()
    {
        var a = Snap(UsageSource.StatusLine, Now.AddMinutes(-1), five: null, seven: W(40, Now.AddDays(3)));
        var b = Snap(UsageSource.OAuth, Now.AddHours(-9), W(50, Now.AddHours(2)), W(60, Now.AddDays(3)), [new("model:Opus", "Opus", W(12, Now.AddDays(3)))]);
        var v = Compose(a, b);
        Assert.Equal(Now.AddMinutes(-1), v.UpdatedAtUtc);
        Assert.Equal(Now.AddMinutes(-1), v.SevenDay!.AsOfUtc);
        Assert.Equal(Now.AddHours(-9), v.FiveHour!.AsOfUtc); // only B has 5h
        Assert.Equal(Now.AddHours(-9), Assert.Single(v.Extra).AsOfUtc);
    }

    [Theory]
    [InlineData(-5, 100)]
    [InlineData(0, 100)]
    [InlineData(57.6, 42)]
    [InlineData(100, 0)]
    [InlineData(120, 0)]
    public void Left_is_clamped_to_0_100(double used, int left) =>
        Assert.Equal(left, Compose(null, Snap(UsageSource.OAuth, Now, W(used))).FiveHour!.LeftPct);

    [Theory]
    [InlineData(79.4, 21, Severity.Normal)]
    [InlineData(79.6, 20, Severity.Amber)]
    [InlineData(80, 20, Severity.Amber)]
    [InlineData(94.4, 6, Severity.Amber)]
    [InlineData(94.5, 5, Severity.Red)]
    [InlineData(95, 5, Severity.Red)]
    [InlineData(100, 0, Severity.Red)]
    public void Severity_boundaries_at_20_and_5_percent_left(double used, int left, Severity severity)
    {
        var w = Compose(null, Snap(UsageSource.OAuth, Now, W(used))).FiveHour!;
        Assert.Equal(left, w.LeftPct);
        Assert.Equal(severity, w.Severity);
    }

    [Fact]
    public void Data_older_than_15_minutes_is_stale_but_still_shown()
    {
        var b = Snap(UsageSource.OAuth, Now.AddMinutes(-14), W(10));
        Assert.False(Compose(null, b, SourceStatus.ClaudeCodeNotSeen).IsStale);

        var v = Compose(null, b with { FetchedAtUtc = Now.AddMinutes(-16) }, SourceStatus.ClaudeCodeNotSeen, SourceStatus.NoNetwork);
        Assert.True(v.IsStale);
        Assert.Equal(SourceStatus.NoNetwork, v.StaleReason);
        Assert.Contains("network", v.StaleDetail);
        Assert.Equal(90, v.FiveHour!.LeftPct);

        Assert.True(UsageAggregator.Compose(null, b, SourceStatus.Ok, SourceStatus.Ok, Now, Warsaw, TimeSpan.FromMinutes(5)).IsStale);
    }

    [Theory]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.RateLimited, SourceStatus.RateLimited)]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.TokenExpired, SourceStatus.TokenExpired)]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.TokenMissing, SourceStatus.TokenMissing)]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.Error, SourceStatus.Error)]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.NoData, SourceStatus.ClaudeCodeNotSeen)]
    [InlineData(SourceStatus.ClaudeCodeNotSeen, SourceStatus.Ok, SourceStatus.ClaudeCodeNotSeen)]
    [InlineData(SourceStatus.Error, SourceStatus.NoData, SourceStatus.Error)]
    [InlineData(SourceStatus.Ok, SourceStatus.Ok, SourceStatus.NoData)]
    public void Stale_reason_prefers_the_failure_of_source_B(SourceStatus a, SourceStatus b, SourceStatus expected)
    {
        var v = Compose(Snap(UsageSource.StatusLine, Now.AddHours(-2), W(10)), null, a, b);
        Assert.True(v.IsStale);
        Assert.Equal(expected, v.StaleReason);
        Assert.False(string.IsNullOrWhiteSpace(v.StaleDetail));
    }
}

public class UsageFormatterTests
{
    // Thu 10 Dec 2026 14:00 UTC = 15:00 in Warsaw (CET, UTC+1).
    private static readonly DateTimeOffset Now = T("2026-12-10T14:00:00Z");

    private static UsageView Typical() => UsageAggregator.Compose(null,
        new UsageSnapshot(new UsageWindow(58, T("2026-12-10T17:40:00Z")), new UsageWindow(31, T("2026-12-17T08:00:00Z")),
            [new NamedUsageWindow("model:Opus", "Opus", new UsageWindow(12, T("2026-12-17T08:00:00Z")))],
            Now.AddMinutes(-3), UsageSource.OAuth),
        SourceStatus.ClaudeCodeNotSeen, SourceStatus.Ok, Now, Warsaw);

    private static string ResetShort5h(DateTimeOffset reset) =>
        UsageFormatter.ResetShort(new WindowView("five_hour", "5h", 50, reset, IsAssumedReset: false), Warsaw);

    [Theory]
    [InlineData("en-US")]
    [InlineData("pl-PL")]
    [InlineData("ru-RU")]
    [InlineData("uk-UA")]
    public void Strings_are_english_24h_in_any_culture(string culture) => WithCulture(culture, () =>
    {
        var v = Typical();
        Assert.Equal("42%", UsageFormatter.Percent(v.FiveHour!));
        Assert.Equal("18:40", UsageFormatter.ResetShort(v.FiveHour!, Warsaw));
        Assert.Equal("69%", UsageFormatter.Percent(v.SevenDay!));
        Assert.Equal("Thu 09:00", UsageFormatter.ResetShort(v.SevenDay!, Warsaw));
        Assert.Equal("5h 42% · 7d 69%", UsageFormatter.Compact(v));
        Assert.Equal("""
            Claude usage left
            5h: 42% left, resets 18:40
            7d: 69% left, resets Thu 09:00
            Claude usage API · updated 3 min ago
            """.ReplaceLineEndings("\n"), UsageFormatter.Tooltip(v));
        Assert.Equal("""
            5h: 42% left · resets Thu 10 Dec 18:40 (in 3 h 40 min)
            7d: 69% left · resets Thu 17 Dec 09:00 (in 6 d 18 h)
            Opus: 88% left · resets Thu 17 Dec 09:00 (in 6 d 18 h)
            Source: Claude usage API, updated 3 min ago (Thu 10 Dec 14:57)
            """.ReplaceLineEndings("\n"), UsageFormatter.Panel(v));
    });

    [Fact]
    public void Stale_view_explains_why_in_tooltip_and_panel()
    {
        var b = new UsageSnapshot(new UsageWindow(10, null), null, [], Now.AddMinutes(-42), UsageSource.OAuth);
        var v = UsageAggregator.Compose(null, b, SourceStatus.ClaudeCodeNotSeen, SourceStatus.TokenExpired, Now, Warsaw);
        var tip = UsageFormatter.Tooltip(v);
        Assert.Contains("5h: 90% left", tip);
        Assert.DoesNotContain("resets", tip); // no reset time known
        Assert.Contains("updated 42 min ago", tip);
        Assert.EndsWith("Stale: The Claude Code sign-in token has expired; open Claude Code to refresh it.", tip);
        Assert.EndsWith("Stale: The Claude Code sign-in token has expired; open Claude Code to refresh it.", UsageFormatter.Panel(v));
    }

    [Fact]
    public void Panel_rows_older_than_the_update_time_say_how_old_they_are()
    {
        var a = new UsageSnapshot(new UsageWindow(58, T("2026-12-10T17:40:00Z")), new UsageWindow(31, T("2026-12-17T08:00:00Z")), [],
            Now, UsageSource.StatusLine);
        var b = new UsageSnapshot(null, null, [new NamedUsageWindow("model:Opus", "Opus", new UsageWindow(12, T("2026-12-17T08:00:00Z")))],
            Now.AddHours(-9), UsageSource.OAuth);
        var v = UsageAggregator.Compose(a, b, SourceStatus.Ok, SourceStatus.RateLimited, Now, Warsaw);
        Assert.Equal("""
            5h: 42% left · resets Thu 10 Dec 18:40 (in 3 h 40 min)
            7d: 69% left · resets Thu 17 Dec 09:00 (in 6 d 18 h)
            Opus: 88% left · resets Thu 17 Dec 09:00 (in 6 d 18 h) (as of 9 h 0 min ago)
            Source: Claude Code status line, updated just now (Thu 10 Dec 15:00)
            """.ReplaceLineEndings("\n"), UsageFormatter.Panel(v));
    }

    [Fact]
    public void Assumed_reset_is_marked_with_approx()
    {
        var b = new UsageSnapshot(new UsageWindow(97, Now.AddMinutes(-10)), new UsageWindow(90, Now.AddMinutes(-5)), [],
            Now.AddMinutes(-12), UsageSource.StatusLine);
        var v = UsageAggregator.Compose(b, null, SourceStatus.Ok, SourceStatus.NoData, Now, Warsaw);
        Assert.Equal("≈100%", UsageFormatter.Percent(v.FiveHour!));
        Assert.Equal("", UsageFormatter.ResetShort(v.FiveHour!, Warsaw));
        Assert.Equal("≈Thu 14:55", UsageFormatter.ResetShort(v.SevenDay!, Warsaw));
        Assert.Equal("5h ≈100% · 7d ≈100%", UsageFormatter.Compact(v));
        Assert.Equal("≈100% left · window has reset, next reset time unknown", UsageFormatter.Describe(v.FiveHour!, v));
        Assert.Equal("≈100% left · resets ≈Thu 17 Dec 14:55 (in 6 d 23 h)", UsageFormatter.Describe(v.SevenDay!, v));
    }

    [Fact]
    public void Reset_times_round_to_the_nearest_minute()
    {
        // The API sends a fraction of a second before the boundary; Claude Code's status line says 09:30.
        var reset = T("2026-12-06T08:29:59.649935Z");
        Assert.Equal("09:30", ResetShort5h(reset));
        var v = UsageAggregator.Compose(null, new UsageSnapshot(new UsageWindow(50, reset), null, [], T("2026-12-06T08:00:00Z"), UsageSource.OAuth),
            SourceStatus.Ok, SourceStatus.Ok, T("2026-12-06T08:00:00Z"), Warsaw);
        Assert.Equal("50% left · resets Sun 6 Dec 09:30 (in 29 min)", UsageFormatter.Describe(v.FiveHour!, v));
        Assert.Equal("Resets Sun 6 Dec 09:30", ClaudePetryk.UI.PopupText.Reset(v.FiveHour!, v, T("2026-12-06T08:00:00Z")));
        Assert.Equal("09:29", ResetShort5h(T("2026-12-06T08:29:29Z"))); // nearest, not up
    }

    [Fact]
    public void Spring_forward_day_in_Warsaw()
    {
        // 29 Mar 2026: 02:00 CET jumps to 03:00 CEST at 01:00 UTC.
        Assert.Equal("01:30", ResetShort5h(T("2026-03-29T00:30:00Z")));
        Assert.Equal("03:30", ResetShort5h(T("2026-03-29T01:30:00Z")));

        var now = T("2026-03-29T00:00:00Z"); // 01:00 CET
        var v = UsageAggregator.Compose(null, new UsageSnapshot(new UsageWindow(50, T("2026-03-29T03:00:00Z")), null, [], now, UsageSource.OAuth),
            SourceStatus.Ok, SourceStatus.Ok, now, Warsaw);
        // The wall clock moves 4 h (01:00 -> 05:00) but only 3 h pass.
        Assert.Equal("50% left · resets Sun 29 Mar 05:00 (in 3 h 0 min)", UsageFormatter.Describe(v.FiveHour!, v));
    }

    [Fact]
    public void Fall_back_day_in_Warsaw()
    {
        // 25 Oct 2026: 03:00 CEST goes back to 02:00 CET at 01:00 UTC, so 02:30 happens twice.
        Assert.Equal("02:30", ResetShort5h(T("2026-10-25T00:30:00Z")));
        Assert.Equal("02:30", ResetShort5h(T("2026-10-25T01:30:00Z")));

        // Weekly reset at Thu 09:00 CEST has passed; the assumed next one is 7 x 24 h later, Thu 08:00 CET.
        var reset = T("2026-10-22T07:00:00Z");
        var v = UsageAggregator.Compose(null, new UsageSnapshot(null, new UsageWindow(80, reset), [], reset.AddHours(-1), UsageSource.OAuth),
            SourceStatus.Ok, SourceStatus.Ok, T("2026-10-23T12:00:00Z"), Warsaw);
        Assert.Equal("≈Thu 08:00", UsageFormatter.ResetShort(v.SevenDay!, Warsaw));
    }

    [Theory]
    [InlineData(-30, "in <1 min")]
    [InlineData(59, "in <1 min")]
    [InlineData(60, "in 1 min")]
    [InlineData(45 * 60 + 30, "in 45 min")]
    [InlineData((2 * 60 + 13) * 60, "in 2 h 13 min")]
    [InlineData(((3 * 24 + 4) * 60 + 59) * 60, "in 3 d 4 h")]
    public void Countdown(int seconds, string expected) => Assert.Equal(expected, UsageFormatter.Countdown(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(20, "just now")]
    [InlineData(3 * 60 + 10, "3 min ago")]
    [InlineData((2 * 60 + 5) * 60, "2 h 5 min ago")]
    public void Ago(int seconds, string expected) => Assert.Equal(expected, UsageFormatter.Ago(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Compact_skips_missing_windows()
    {
        var sevenOnly = new UsageSnapshot(null, new UsageWindow(31, null), [], Now, UsageSource.OAuth);
        Assert.Equal("7d 69%", UsageFormatter.Compact(UsageAggregator.Compose(null, sevenOnly, SourceStatus.Ok, SourceStatus.Ok, Now, Warsaw)));
        Assert.Equal("no data", UsageFormatter.Compact(UsageAggregator.Compose(null, null, SourceStatus.Ok, SourceStatus.NoData, Now, Warsaw)));
    }
}
