using System.Globalization;
using System.Text.Json.Nodes;
using ClaUsage.Core;

namespace ClaUsage.Providers;

/// <summary>
/// Grok, through xAI's official Management API. Billing needs a management key, not an inference key: the key's
/// team comes from <c>/auth/management-keys/validation</c>, the prepaid credit from <c>prepaid/balance</c> and the
/// spend from the <c>usage</c> analytics. Amounts are USD cents as strings; purchases count negative, spend positive.
/// </summary>
public sealed class GrokProvider : IUsageProvider
{
    private const string BaseUrl = "https://management-api.x.ai";
    public static readonly Uri KeysPage = new("https://console.x.ai");
    public static readonly Uri TopUpPage = new("https://console.x.ai");

    public ProviderKind Kind => ProviderKind.Grok;

    public async Task<Account> LoginAsync(ILoginUi ui, CancellationToken ct)
    {
        var key = (await ui.RequestApiKey(KeysPage,
            "Paste a management key (console Settings › Management keys), not an API key: only it can read billing.")).Trim();
        if (key.Length < 10) throw new ProviderException("That doesn't look like an xAI management key.");

        var check = await Http.Get($"{BaseUrl}/auth/management-keys/validation", Headers(key), ct);
        if (Http.IsAuthFailure(check)) throw new ProviderException("xAI refused this key. Use a management key, not an API key.");
        if (!check.Ok) throw new ProviderException($"xAI key check failed (HTTP {check.Code}).");
        var team = TeamId(check.Json()) ?? throw new ProviderException("This management key isn't tied to a team. Create one for your team.");

        var account = new Account
        {
            Kind = Kind,
            Label = $"Grok ···{key[^4..]}",
            AccessToken = key,
            Identity = OpenRouterProvider.Fingerprint(key),
        };
        account.Extras["teamId"] = team;
        // One read checks the key can see billing before it is saved.
        await FetchAsync(account, ct);
        return account;
    }

    /// <summary>A team key names its team in <c>scopeId</c>; older answers carry the deprecated <c>teamId</c>.</summary>
    public static string? TeamId(JsonNode? validation)
    {
        var scope = JsonRead.Str(validation?["scope"]);
        var id = scope == "SCOPE_TEAM" ? JsonRead.Str(validation?["scopeId"]) : null;
        id ??= scope is null or "SCOPE_TEAM" or "SCOPE_UNSPECIFIED" ? JsonRead.Str(validation?["teamId"]) : null;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    public Task RefreshTokenAsync(Account account, CancellationToken ct) =>
        throw new SignInExpiredException("xAI refused the management key. Replace it.");

    public async Task<UsageSnapshot?> FetchAsync(Account account, CancellationToken ct)
    {
        if (!account.Extras.TryGetValue("teamId", out var team) || string.IsNullOrEmpty(team))
            throw new ProviderException("Add the xAI management key again.");
        var headers = Headers(account.AccessToken);
        var teamUrl = $"{BaseUrl}/v1/billing/teams/{Uri.EscapeDataString(team)}";

        var balance = await Http.Get($"{teamUrl}/prepaid/balance", headers, ct);
        if (Http.IsAuthFailure(balance)) return null;
        if (balance.Code == 429) throw new RateLimitedException(balance.RetryAfter() ?? TimeSpan.FromMinutes(5));
        if (!balance.Ok) throw new ProviderException($"xAI balance read failed (HTTP {balance.Code}).");

        var today = DateTime.Today;
        var lines = new List<MetricLine> { Money("Balance", MapBalance(balance.Json())) };
        try
        {
            var usage = await Http.PostJson($"{teamUrl}/usage", UsageRequest(today), ct, headers);
            if (usage.Ok) lines.AddRange(MapSpend(usage.Json(), today));
            else Log.Write($"grok usage read failed (HTTP {usage.Code})");
        }
        catch (ProviderException e)
        {
            // The spend rows are extra: the balance still shows without them.
            Log.Write($"grok usage read failed: {e.Message}");
        }
        return new UsageSnapshot { Plan = "Prepaid", Lines = lines };
    }

    /// <summary>
    /// The credit left: <c>total</c> sums the balance changes, purchases negative and spend positive, so the
    /// balance is its opposite. Promotional credit isn't in it.
    /// </summary>
    public static double MapBalance(JsonNode? body)
    {
        var cents = JsonRead.Num(body?["total"]?["val"]) ?? throw new ProviderException("xAI returned an invalid balance.");
        return Math.Max(0, -cents / 100.0);
    }

    /// <summary>Daily USD spend from the start of the month (or week, if it began last month) to today, in local time.</summary>
    public static object UsageRequest(DateTime today)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var start = new DateTime(today.Year, today.Month, 1);
        if (monday < start) start = monday;
        var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "Etc/GMT";
        return new
        {
            analyticsRequest = new
            {
                timeRange = new
                {
                    startTime = start.ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture),
                    endTime = today.AddDays(1).ToString("yyyy-MM-dd 00:00:00", CultureInfo.InvariantCulture),
                    timezone = zone,
                },
                timeUnit = "TIME_UNIT_DAY",
                values = new[] { new { name = "usd", aggregation = "AGGREGATION_SUM" } },
                groupBy = Array.Empty<string>(),
                filters = Array.Empty<string>(),
            },
        };
    }

    /// <summary>Sums the daily points (across any groups) into Today, This week and This month.</summary>
    public static List<MetricLine> MapSpend(JsonNode? body, DateTime today)
    {
        if (body?["timeSeries"] is not JsonArray series) throw new ProviderException("xAI returned an invalid usage answer.");
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateTime(today.Year, today.Month, 1);
        double day = 0, week = 0, monthTotal = 0;
        foreach (var point in series.SelectMany(s => s?["dataPoints"] as JsonArray ?? new JsonArray()))
        {
            if (JsonRead.Date(point?["timestamp"]) is not { } at || JsonRead.Num((point?["values"] as JsonArray)?.FirstOrDefault()) is not { } usd)
                continue;
            // A day bucket is stamped at its midnight: in UTC when the zone is, else as a local instant.
            var date = at.Offset == TimeSpan.Zero && at.TimeOfDay == TimeSpan.Zero ? at.UtcDateTime.Date : at.ToLocalTime().Date;
            if (date == today) day += usd;
            if (date >= monday && date <= today) week += usd;
            if (date >= month && date <= today) monthTotal += usd;
        }
        return new() { Money("Today", day), Money("This week", week), Money("This month", monthTotal) };
    }

    private static MetricLine Money(string label, double value) => new()
    {
        Label = label,
        Kind = MetricKind.Value,
        Used = value,
        Unit = "USD",
        IsCurrency = true,
    };

    private static Dictionary<string, string> Headers(string key) => new()
    {
        ["Authorization"] = $"Bearer {key.Trim()}",
        ["Accept"] = "application/json",
    };
}
