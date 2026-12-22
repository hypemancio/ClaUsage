using System.Text.Json.Nodes;
using ClaUsage.Providers;

namespace ClaUsage.Core;

/// <summary>
/// Sample provider responses, shaped like the real ones, for <c>--demo</c> (UI without signing in) and
/// <c>--selftest</c> (mapper check). Nothing here touches the network or the saved accounts.
/// </summary>
public static class DemoData
{
    public static List<Account> Accounts() => new()
    {
        new Account { Id = "demo-claude", Kind = ProviderKind.Claude, Label = "you@example.com" },
        new Account { Id = "demo-codex", Kind = ProviderKind.Codex, Label = "you@example.com" },
        new Account { Id = "demo-openrouter", Kind = ProviderKind.OpenRouter, Label = "OpenRouter Account" },
        new Account { Id = "demo-deepseek", Kind = ProviderKind.DeepSeek, Label = "DeepSeek ···a1b2" },
        new Account { Id = "demo-grok", Kind = ProviderKind.Grok, Label = "Grok ···c3d4" },
    };

    public static UsageSnapshot For(Account account, DateTimeOffset now) => account.Kind switch
    {
        ProviderKind.Claude => WithResets(ClaudeProvider.MapUsage(ClaudeUsage(now), ClaudeProvider.FormatPlan("claude_max", "default_claude_max_5x")), now),
        ProviderKind.Codex => CodexProvider.MapUsage(CodexUsage(now), _ => null, now),
        ProviderKind.OpenRouter => OpenRouterProvider.Map(OpenRouterKey()["data"]!, OpenRouterCredits(), OpenRouterKeys(),
            OpenRouterProvider.MapActivity(OpenRouterActivity(now), now), now),
        ProviderKind.DeepSeek => DeepSeekProvider.Map(DeepSeekBalance()),
        ProviderKind.Grok => new UsageSnapshot
        {
            Plan = "Prepaid",
            Lines = new[] { new MetricLine { Label = "Balance", Kind = MetricKind.Value, Used = GrokProvider.MapBalance(GrokBalance()), Unit = "USD", IsCurrency = true } }
                .Concat(GrokProvider.MapSpend(GrokUsage(now.ToLocalTime().Date), now.ToLocalTime().Date)).ToList(),
        },
        _ => new UsageSnapshot(),
    };

    public static JsonNode ClaudeUsage(DateTimeOffset now) => JsonNode.Parse($$"""
    {
      "five_hour": { "utilization": 78.0, "resets_at": "{{Iso(now.AddMinutes(95))}}" },
      "seven_day": { "utilization": 41.0, "resets_at": "{{Iso(now.AddDays(3.2))}}" },
      "seven_day_sonnet": { "utilization": 12.0, "resets_at": "{{Iso(now.AddDays(3.2))}}" },
      "seven_day_opus": null,
      "limits": [
        { "kind": "weekly_scoped", "percent": 64, "resets_at": "{{Iso(now.AddDays(3.2))}}", "scope": { "model": { "display_name": "Fable" } } }
      ],
      "extra_usage": { "is_enabled": true, "currency": "USD", "decimal_places": 2, "used_credits": 1234, "monthly_limit": 5000 }
    }
    """)!;

    public static JsonNode CodexUsage(DateTimeOffset now) => JsonNode.Parse($$"""
    {
      "plan_type": "plus",
      "rate_limit": {
        "primary_window": { "used_percent": 22, "limit_window_seconds": 18000, "reset_after_seconds": 9000 },
        "secondary_window": { "used_percent": 96, "limit_window_seconds": 604800, "reset_at": {{now.AddDays(1.5).ToUnixTimeSeconds()}} }
      },
      "additional_rate_limits": [
        { "limit_name": "GPT-5-Codex-Spark", "rate_limit": {
          "primary_window": { "used_percent": 5, "limit_window_seconds": 18000, "reset_after_seconds": 12000 } } }
      ],
      "credits": { "has_credits": true, "balance": "137" },
      "rate_limit_reset_credits": { "available_count": 1 }
    }
    """)!;

    /// <summary>A Management key with a monthly budget and the free-model daily quota.</summary>
    public static JsonNode OpenRouterKey() => JsonNode.Parse("""
    {
      "data": {
        "label": "mgmt", "is_management_key": true, "is_free_tier": false,
        "limit": null, "limit_remaining": null, "limit_reset": null,
        "usage_daily": 0, "usage_weekly": 0, "usage_monthly": 0,
        "effective_budget": { "limit_usd": 100, "spend_usd": 63.5, "reset_interval": "monthly" },
        "free_model_daily_requests": { "limit": 1000, "used": 120 }
      }
    }
    """)!;

    public static JsonNode OpenRouterCredits() => JsonNode.Parse("""
        { "data": { "total_credits": 150, "total_usage": 87.25 } }
        """)!;

    public static List<JsonNode?> OpenRouterKeys() => new()
    {
        JsonNode.Parse("""{ "usage_daily": 1.5, "usage_weekly": 9.25, "usage_monthly": 40 }"""),
        JsonNode.Parse("""{ "usage_daily": 0.5, "usage_weekly": 2.75, "usage_monthly": 23.5 }"""),
    };

    public static JsonNode OpenRouterActivity(DateTimeOffset now)
    {
        var today = now.UtcDateTime.Date;
        string Day(int back) => today.AddDays(-back).ToString("yyyy-MM-dd");
        return JsonNode.Parse($$"""
        { "data": [
          { "date": "{{Day(0)}}", "model": "a", "usage": 99 },
          { "date": "{{Day(1)}}", "model": "a", "usage": 3.0 },
          { "date": "{{Day(1)}}", "model": "b", "usage": 1.25 },
          { "date": "{{Day(10)}}", "model": "a", "usage": 20 },
          { "date": "{{Day(31)}}", "model": "a", "usage": 500 }
        ] }
        """)!;
    }

    /// <summary>A USD balance with promotional credit left.</summary>
    public static JsonNode DeepSeekBalance() => JsonNode.Parse("""
        { "is_available": true, "balance_infos": [
          { "currency": "USD", "total_balance": "18.40", "granted_balance": "3.40", "topped_up_balance": "15.00" } ] }
        """)!;

    /// <summary>Two purchases ($25 and $10) and $7.60 of spend: $27.40 left.</summary>
    public static JsonNode GrokBalance() => JsonNode.Parse("""
        { "changes": [
          { "changeOrigin": "PURCHASE", "amount": { "val": "-2500" } },
          { "changeOrigin": "PURCHASE", "amount": { "val": "-1000" } },
          { "changeOrigin": "SPEND", "amount": { "val": "760" } } ],
          "total": { "val": "-2740" } }
        """)!;

    /// <summary>Daily spend in two groups: today, yesterday and 40 days ago (outside the month).</summary>
    public static JsonNode GrokUsage(DateTime today)
    {
        string Day(DateTime d) => d.ToString("yyyy-MM-dd'T'00:00:00'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return JsonNode.Parse($$"""
        { "limitReached": false, "timeSeries": [
          { "group": ["Chat grok-4"], "dataPoints": [
            { "timestamp": "{{Day(today.AddDays(-40))}}", "values": [9.0] },
            { "timestamp": "{{Day(today.AddDays(-1))}}", "values": [1.25] },
            { "timestamp": "{{Day(today)}}", "values": [0.5] } ] },
          { "group": ["Image grok-2-image"], "dataPoints": [
            { "timestamp": "{{Day(today)}}", "values": [0.25] } ] } ] }
        """)!;
    }

    private static UsageSnapshot WithResets(UsageSnapshot snapshot, DateTimeOffset now)
    {
        snapshot.Lines.AddRange(ClaudeProvider.ParseGrants(ClaudeGrants(now))!.Lines(now));
        snapshot.RenewsAt = ClaudeProvider.NextRenewal(now.AddDays(-40), now);
        return snapshot;
    }

    /// <summary>
    /// The <c>cedar_ember</c> block of a grants read: a full reset with two left, two Fable resets, one used up
    /// and one expired.
    /// </summary>
    public static JsonNode ClaudeGrants(DateTimeOffset now) => JsonNode.Parse($$"""
    {
      "eligible": true,
      "next_grant_id": "grant_a",
      "grants": [
        { "id": "grant_a", "resets_left": 2, "ends_at": "{{Iso(now.AddDays(5))}}", "clears": ["five_hour", "seven_day"] },
        { "id": "grant_b", "resets_left": 0, "ends_at": "{{Iso(now.AddDays(9))}}", "clears": ["five_hour"] },
        { "id": "grant_c", "resets_left": 1, "ends_at": "{{Iso(now.AddDays(-1))}}", "clears": ["seven_day"] },
        { "id": "fable_a", "label": "New model launch: one Fable reset for Max", "resets_left": 1, "gives_back_weekly": true,
          "ends_at": "{{Iso(now.AddDays(100))}}", "clears": ["five_hour", "seven_day_overage_included"] },
        { "id": "fable_b", "label": "New model launch: one more Fable reset at 6 months' tenure", "resets_left": 1, "gives_back_weekly": true,
          "ends_at": "{{Iso(now.AddDays(100))}}", "clears": ["five_hour", "seven_day_overage_included"] }
      ]
    }
    """)!;

    private static string Iso(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    /// <summary>Runs both mappers on the samples and returns a readable report, failing loudly on surprises.</summary>
    public static (bool Ok, string Report) SelfTest()
    {
        Log.Muted = true;
        var now = DateTimeOffset.UtcNow;
        var sb = new System.Text.StringBuilder();
        var ok = true;
        void Expect(bool condition, string what)
        {
            sb.AppendLine($"  [{(condition ? "ok" : "FAIL")}] {what}");
            ok &= condition;
        }

        var claude = ClaudeProvider.MapUsage(ClaudeUsage(now), ClaudeProvider.FormatPlan("claude_max", "default_claude_max_5x"));
        sb.AppendLine($"Claude plan={claude.Plan}");
        foreach (var l in claude.Lines) sb.AppendLine($"  {l.Label}: {Format.Value(l)} resets={l.ResetsAt:u} pace={l.PaceFraction(now):0.00}");
        Expect(claude.Plan == "Max", "plan Max");
        Expect(claude.Lines.Select(l => l.Label).SequenceEqual(new[] { "Session", "Weekly", "Sonnet", "Fable", "Extra usage" }), "Claude rows in order, null Opus skipped");
        Expect(claude.Lines[0].Used == 78 && claude.Lines[0].ResetsAt is { } r && Math.Abs((r - now.AddMinutes(95)).TotalSeconds) < 2, "Session 78% resets in 95m");
        Expect(Format.Value(claude.Lines[4]) == "$12.34 / $50.00", "extra usage in dollars");
        Expect(ClaudeProvider.FormatPlan("claude_pro", null) == "Pro", "Pro plan");
        Expect(ClaudeProvider.FormatPlan("claude_max", "default_claude_max_20x") == "Ultra", "Max 20x reads Ultra");
        Expect(ClaudeProvider.FormatPlan("claude_team", "tier_5x") == "Team 5x", "Team 5x");

        var grants = ClaudeProvider.ParseGrants(ClaudeGrants(now))!;
        var resets = grants.Lines(now);
        Expect(resets.Select(l => $"{l.Label}={l.Text}").SequenceEqual(new[] { "Full reset=2 available", "Fable reset=2 available" }),
            "resets: one row per kind, live grants only (used-up and expired skipped)");
        Expect(resets[0].Expiries is { Count: 2 } && resets[0].ActionId == "grant_a" && resets[1].ActionId is null, "resets: next grant's row claimable, the other not");
        Expect(grants.ConfirmDetail == "Refills your session and weekly limits now. This can't be undone.", "resets: confirmation names the windows");
        Expect((grants with { NextGrantId = "fable_a" }).ConfirmDetail.Contains("gives back your Fable use"), "resets: Fable confirmation");
        Expect((grants with { Eligible = false }).Lines(now).Count == 0, "resets: ineligible shows no rows");
        Expect(ClaudeProvider.IsResetsLine(resets[1]) && !ClaudeProvider.IsResetsLine(new MetricLine { Label = "Rate limit resets" }), "resets: rows recognised by name");
        var renewal = ClaudeProvider.NextRenewal(new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 2, 10, 0, 0, 0, TimeSpan.Zero));
        Expect(renewal.ToLocalTime().Month == 2 && renewal.ToLocalTime().Day == 28, "renewal: monthly, clamped to the month's last day");
        Expect(ClaudeProvider.NextRenewal(now.AddDays(-40), now) is var nr && nr > now && nr < now.AddDays(32), "renewal: next one within a month");
        Expect(ClaudeProvider.ParseGrants(JsonNode.Parse("""{ "eligible": true, "grants": [ { "id": "x" }, { "id": "y", "resets_left": 1 } ] }""")) is { Grants: [{ Id: "y" }] },
            "resets: a malformed grant is skipped, the others kept");
        ClaudeProvider.ClaimOutcome Claim(string json) => ClaudeProvider.MapClaimBody(JsonNode.Parse(json)).Outcome;
        Expect(Claim("""{ "result": "reset" }""") == ClaudeProvider.ClaimOutcome.Success, "claim: reset is success");
        Expect(Claim("""{ "result": "already_used" }""") == ClaudeProvider.ClaimOutcome.Success, "claim: retried claim is success, not a second spend");
        Expect(Claim("""{ "result": "unavailable", "reason": "not_limited" }""") == ClaudeProvider.ClaimOutcome.NothingToReset, "claim: not limited keeps the reset");
        Expect(Claim("""{ "result": "unavailable", "reason": "cooldown", "cooldown_until": "2030-01-01T00:00:00Z" }""") == ClaudeProvider.ClaimOutcome.UnavailableNow, "claim: cooldown");
        Expect(Claim("""{ "result": "weird" }""") == ClaudeProvider.ClaimOutcome.Refused, "claim: unknown result refused");

        var codex = CodexProvider.MapUsage(CodexUsage(now), _ => null, now);
        sb.AppendLine($"Codex plan={codex.Plan}");
        foreach (var l in codex.Lines) sb.AppendLine($"  {l.Label}: {Format.Value(l)} resets={l.ResetsAt:u} period={l.PeriodMs}");
        Expect(codex.Plan == "Plus", "plan Plus");
        Expect(codex.Lines.Select(l => l.Label).SequenceEqual(new[] { "Session", "Weekly", "Spark", "Rate limit resets", "Credits" }), "Codex rows in order");
        Expect(codex.Lines[1].Used == 96 && codex.Lines[1].PeriodMs == Periods.WeekMs, "Weekly 96% with week period");
        Expect(codex.Lines[4].Text == "$5.48 · 137 credits", "credits at 4 cents");

        // A sole weekly limit moved into the primary slot must land on Weekly, not Session.
        var moved = CodexProvider.MapUsage(JsonNode.Parse("""
            { "rate_limit": { "primary_window": { "used_percent": 50, "limit_window_seconds": 604800, "reset_after_seconds": 100 } } }
            """)!, _ => null, now);
        Expect(moved.Lines.Count == 1 && moved.Lines[0].Label == "Weekly", "sole weekly in primary slot maps to Weekly");

        var ms = JsonRead.Date(JsonValue.Create(1767225600000d));
        Expect(ms == DateTimeOffset.FromUnixTimeSeconds(1767225600), "unix ms date");
        Expect(OAuthFlow.ParsePastedCode("abc#st", "st") == "abc", "pasted code#state");
        Expect(OAuthFlow.ParsePastedCode("http://localhost:1/callback?code=xyz&state=st", "st") == "xyz", "pasted callback URL");
        var router = For(new Account { Kind = ProviderKind.OpenRouter }, now);
        sb.AppendLine($"OpenRouter plan={router.Plan}");
        foreach (var l in router.Lines) sb.AppendLine($"  {l.Label}: {Format.Value(l)} resets={l.ResetsAt:u}");
        string RouterValue(string label) => router.Lines.FirstOrDefault(l => l.Label == label) is { } line ? Format.Value(line) : "missing";
        Expect(router.Plan == "Pay-as-you-go", "plan Pay-as-you-go");
        Expect(RouterValue("Balance") == "$62.75", "balance = credits - usage");
        Expect(RouterValue("Today") == "$2.00" && RouterValue("This week") == "$12.00" && RouterValue("This month") == "$63.50", "spend summed over keys");
        Expect(RouterValue("Yesterday") == "$4.25", "yesterday from activity, both models");
        Expect(RouterValue("Prior 30 days") == "$24.25", "prior 30 days excludes today and day 31");
        Expect(RouterValue("Budget") == "$63.50 / $100.00", "monthly budget");
        Expect(RouterValue("Free requests") == "120 / 1000 requests", "free requests");
        var (weekEnd, _) = OpenRouterProvider.UtcWindowEnd("weekly", new DateTimeOffset(2026, 11, 11, 15, 0, 0, TimeSpan.Zero));
        Expect(weekEnd == new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.Zero), "week resets Monday 00:00 UTC");
        var standard = OpenRouterProvider.Map(JsonNode.Parse("""
            { "is_management_key": false, "limit": 20, "limit_remaining": 5, "limit_reset": "daily",
              "usage_daily": 15, "usage_weekly": 30, "usage_monthly": 45 }
            """)!, null, null, null, now);
        Expect(standard.Lines.Select(l => l.Label).SequenceEqual(new[] { "Today", "This week", "This month", "Key limit" })
               && Format.Value(standard.Lines[3]) == "$15.00 / $20.00", "standard key: own spend and key limit");

        var deepseek = DeepSeekProvider.Map(DeepSeekBalance());
        sb.AppendLine($"DeepSeek plan={deepseek.Plan}");
        foreach (var l in deepseek.Lines) sb.AppendLine($"  {l.Label}: {Format.Value(l)}");
        Expect(deepseek.Plan == "Pay-as-you-go" && deepseek.Lines.Select(l => $"{l.Label}={Format.Value(l)}")
               .SequenceEqual(new[] { "Balance=$18.40", "Topped up=$15.00", "Granted=$3.40" }), "DeepSeek balance split");
        var yuan = DeepSeekProvider.Map(JsonNode.Parse("""
            { "is_available": false, "balance_infos": [
              { "currency": "CNY", "total_balance": "0.00", "granted_balance": "0.00", "topped_up_balance": "0.00" },
              { "currency": "USD", "total_balance": "2.5", "granted_balance": "2.5", "topped_up_balance": "0" } ] }
            """));
        Expect(yuan.Plan == "No balance" && yuan.Lines.Select(l => $"{l.Label}={Format.Value(l)}")
               .SequenceEqual(new[] { "Balance (CNY)=¥0.00", "Balance (USD)=$2.50" }), "DeepSeek per-currency rows, empty account");

        Expect(Math.Abs(GrokProvider.MapBalance(GrokBalance()) - 27.40) < 0.001, "Grok balance is the opposite of the cents total");
        var grokDay = new DateTime(2026, 11, 18); // a Wednesday: yesterday is in the same week and month
        var grokSpend = GrokProvider.MapSpend(GrokUsage(grokDay), grokDay);
        sb.AppendLine("Grok: " + string.Join(", ", grokSpend.Select(l => $"{l.Label}={Format.Value(l)}")));
        Expect(grokSpend.Select(l => $"{l.Label}={Format.Value(l)}").SequenceEqual(new[] { "Today=$0.75", "This week=$2.00", "This month=$2.00" }),
            "Grok spend sums groups by day, week and month");
        Expect(GrokProvider.TeamId(JsonNode.Parse("""{ "scope": "SCOPE_TEAM", "scopeId": "t1", "teamId": "old" }""")) == "t1"
               && GrokProvider.TeamId(JsonNode.Parse("""{ "teamId": "t2" }""")) == "t2"
               && GrokProvider.TeamId(JsonNode.Parse("""{ "scope": "SCOPE_ORGANIZATION", "scopeId": "o1" }""")) is null, "Grok team from the key check");
        Expect(Account.Mask("mario.rossi@gmail.com") == "m•••@gmail.com" && Account.Mask("OpenRouter Account") == "OpenRouter Account", "email masking");
        Expect(UsageService.IsBalance(deepseek.Lines[0]) && !UsageService.IsBalance(deepseek.Lines[1]), "balance rows feed the low-balance alert");
        var noCodexResets = CodexProvider.MapUsage(JsonNode.Parse("""{ "rate_limit_reset_credits": { "available_count": 0 } }""")!, _ => null, now);
        Expect(noCodexResets.Lines.Count == 0, "no resets row at 0 available");

        // PC stats: GPU engines summed across processes, busiest engine wins; byte formatting.
        Expect(SystemMonitor.EngineKey("pid_12_luid_0x0_0x1_phys_0_eng_3_engtype_3D") == "luid_0x0_0x1_phys_0_eng_3", "GPU engine key");
        Expect(Math.Abs(SystemMonitor.GpuBusiest(new()
        {
            ["pid_1_luid_0x0_0x1_phys_0_eng_0_engtype_3D"] = 20,
            ["pid_2_luid_0x0_0x1_phys_0_eng_0_engtype_3D"] = 15,
            ["pid_1_luid_0x0_0x1_phys_0_eng_5_engtype_VideoDecode"] = 30,
        }) - 35) < 0.001, "GPU busiest engine 35%");
        Expect(Format.Bytes(512L << 20) == "512 MB" && Format.Bytes(3L << 29) == "1.5 GB" && Format.Bytes(2000L << 30) == "1.95 TB", "byte format");
        var report = SensorReport.Parse("""{"version":"0.7.0","hardware":[{"name":"Intel Core i9","type":"Cpu","sensors":[{"name":"CPU Package","type":"Temperature","value":61.5},{"name":"CPU Package","type":"Power","value":95.2},{"name":"Bad","type":"Clock","value":null}]},{"name":"Samsung SSD","type":"Storage","sensors":[{"name":"Percentage Used","type":"Level","value":3}]}]}""");
        Expect(report is { Version: "0.7.0" } && report.OfType("Cpu").Single().Named("Temperature", "Core (Tctl/Tdie)", "CPU Package") == 61.5
            && report.OfType("Cpu").Single().Sensors.Count == 2 && report.OfType("Storage").Single().Named("Level", "Percentage Used") == 3, "sensor report parse");
        // An unsigned exe and one signed by someone else are both refused as the PawnIO installer.
        Expect(!PawnIo.SignedByPublisher(Environment.ProcessPath!)
            && !PawnIo.SignedByPublisher(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")), "PawnIO signer check refuses others");
        if (Environment.GetEnvironmentVariable("CLAUSAGE_PAWNIO_SETUP") is { Length: > 0 } pawnSetup)
            Expect(PawnIo.SignedByPublisher(pawnSetup), "PawnIO signer check accepts the real installer");
        try
        {
            using var monitor = new SystemMonitor();
            var pc = monitor.Sample();
            sb.AppendLine($"PC cpu={pc.CpuPercent:0}% mem={Format.Bytes(pc.MemoryUsed)}/{Format.Bytes(pc.MemoryTotal)} gpu={pc.GpuPercent:0}% vram={pc.GpuMemoryUsed}/{pc.GpuMemoryTotal} disk={pc.DiskActivePercent:0}% drives={pc.Drives.Count} procs={pc.TopProcesses.Count} nvidia={string.Join(",", pc.Gpus.Select(g => $"{g.Name} {g.TemperatureC}C {g.PowerW:0}W"))}");
            Expect(pc.MemoryTotal > 0 && pc.MemoryUsed > 0 && pc.Drives.Count > 0 && pc.TopProcesses.Count > 0, "PC sample reads memory, drives, processes");
        }
        catch (Exception e)
        {
            Expect(false, $"PC sample: {e.Message}");
        }

        // Loopback OAuth callback: a real HTTP round trip on 127.0.0.1 and on "localhost".
        try
        {
            using var server = LoopbackServer.Start("st8");
            var port = new Uri(server.RedirectUri).Port;
            var wrong = Http.Client.GetAsync($"http://127.0.0.1:{port}/callback?code=bad&state=nope").GetAwaiter().GetResult();
            Expect((int)wrong.StatusCode == 400 && !server.Code.IsCompleted, "callback with wrong state rejected");
            var right = Http.Client.GetAsync($"http://localhost:{port}/callback?code=good&state=st8").GetAwaiter().GetResult();
            Expect(right.IsSuccessStatusCode && server.Code.Wait(2000) && server.Code.Result == "good", "callback delivers the code");
        }
        catch (Exception e)
        {
            Expect(false, $"loopback server: {e.Message}");
        }
        return (ok, sb.ToString());
    }
}
