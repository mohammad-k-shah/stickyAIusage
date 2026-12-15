using System.Net;
using System.Text.Json;
using StickyAIusage.Health;
using StickyAIusage.Models;
using StickyAIusage.Services;
using StickyAIusage.ViewModels;

namespace StickyAIusage.Tests;

/// <summary>
/// An expired token is handed to Claude Code to renew (Claude Desktop never renews it, so the
/// reading used to freeze for days): automatically at most every 15 minutes, at once on Refresh,
/// and never by writing the credentials here. The renewal is a fake; time is a fake clock.
/// </summary>
public class ClaudeTokenRenewalTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ClaudeOAuthUsageSourceTests.FakeUsageEndpoint _endpoint = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private int _renewals;
    private DateTime? _activity;

    /// <summary>What the fake Claude Code does when asked: write a new token, or nothing.</summary>
    private Func<bool> _claudeCode = () => true;

    private string CredentialsPath => _dir.Combine(".credentials.json");

    public ClaudeTokenRenewalTests() => WriteCredentials("access-1", expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));

    public void Dispose() => _dir.Dispose();

    private ClaudeOAuthUsageSource NewSource(bool canRenew = true) => new(
        new HttpClient(_endpoint), () => new FileCredentialStore(CredentialsPath), CredentialsPath,
        _dir.Combine("cache"), () => _now, () => _activity,
        canRenew ? _ => { _renewals++; return Task.FromResult(_claudeCode()); } : null);

    private void WriteCredentials(string accessToken, DateTimeOffset expiresAt) =>
        File.WriteAllText(CredentialsPath, JsonSerializer.Serialize(new
        {
            claudeAiOauth = new
            {
                accessToken,
                refreshToken = "refresh",
                expiresAt = expiresAt.ToUnixTimeMilliseconds(),
                refreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds(),
                subscriptionType = "pro"
            }
        }));

    /// <summary>Claude Code renewing its sign-in, as <c>claude auth status</c> does.</summary>
    private bool RenewsToken()
    {
        WriteCredentials("access-2", DateTimeOffset.UtcNow.AddHours(8));
        return true;
    }

    private static string PlanBody() => JsonSerializer.Serialize(new
    {
        five_hour = new { utilization = 5.0, resets_at = DateTimeOffset.UtcNow.AddHours(3).ToString("O") },
        seven_day = new { utilization = 17.0, resets_at = DateTimeOffset.UtcNow.AddDays(3).ToString("O") }
    });

    [Fact]
    public async Task An_expired_token_is_renewed_by_Claude_Code_and_read_in_the_same_refresh()
    {
        _claudeCode = RenewsToken;
        _endpoint.Enqueue(HttpStatusCode.OK, PlanBody());

        var snapshot = await NewSource().GetUsageAsync();

        Assert.Equal(1, _renewals);
        Assert.False(snapshot.IsStale);
        Assert.Null(snapshot.StatusDetail);
        Assert.Equal(5.0, snapshot.FiveHourUtilizationPercent);
        Assert.Equal("Bearer access-2", Assert.Single(_endpoint.Requests).Authorization);
    }

    [Fact]
    public async Task A_failed_renewal_waits_and_is_retried_every_15_minutes_not_every_recheck()
    {
        _claudeCode = () => false;
        var source = NewSource();

        var waiting = await source.GetUsageAsync();
        Assert.Equal(ClaudeOAuthUsageSource.TokenExpiredDetail, waiting.StatusDetail);
        Assert.Equal(1, _renewals);

        // The local rechecks (every 10 minutes while Claude Code is quiet) don't start
        // Claude Code again inside 15 minutes...
        for (var i = 0; i < 3; i++)
        {
            _now += ClaudeOAuthUsageSource.TokenWaitRecheck;
            await source.GetUsageAsync();
        }
        Assert.Equal(1, _renewals);

        // ...the first one past 15 minutes does.
        _now += ClaudeOAuthUsageSource.TokenWaitRecheck;
        await source.GetUsageAsync();
        Assert.Equal(2, _renewals);
        Assert.Empty(_endpoint.Requests);
    }

    [Fact]
    public async Task Claude_Code_that_runs_but_leaves_the_same_token_keeps_the_wait()
    {
        _claudeCode = () => true;

        var waiting = await NewSource().GetUsageAsync();

        Assert.Equal(1, _renewals);
        Assert.True(waiting.IsStale);
        Assert.Equal(ClaudeOAuthUsageSource.TokenExpiredDetail, waiting.StatusDetail);
        Assert.Empty(_endpoint.Requests);
    }

    [Fact]
    public async Task Refresh_renews_at_once_inside_the_wait_and_reads_the_new_numbers()
    {
        _claudeCode = () => false;
        var source = NewSource();
        await source.GetUsageAsync();
        _now += TimeSpan.FromSeconds(20);

        _claudeCode = RenewsToken;
        _endpoint.Enqueue(HttpStatusCode.OK, PlanBody());
        source.RenewNow();
        var fresh = await source.GetUsageAsync();

        Assert.Equal(2, _renewals);
        Assert.False(fresh.IsStale);
        Assert.Equal("Bearer access-2", Assert.Single(_endpoint.Requests).Authorization);
    }

    [Fact]
    public async Task After_a_renewal_polling_goes_back_to_its_pace_without_the_token_wait()
    {
        _claudeCode = () => false;
        var source = NewSource();
        _activity = DateTime.UtcNow;
        await source.GetUsageAsync();

        _claudeCode = RenewsToken;
        _endpoint.Enqueue(HttpStatusCode.OK, PlanBody());
        _endpoint.Enqueue(HttpStatusCode.OK, PlanBody());
        source.RenewNow();
        _now += TimeSpan.FromSeconds(10);
        await source.GetUsageAsync();

        // Claude Code is working: the next poll is 30 seconds later, not at the token wait's five-minute recheck.
        _now += TimeSpan.FromSeconds(30);
        _activity = DateTime.UtcNow.AddSeconds(1);
        await source.GetUsageAsync();
        Assert.Equal(2, _endpoint.Requests.Count);
    }

    [Fact]
    public async Task Refresh_with_a_good_token_asks_nothing_and_skips_no_wait()
    {
        WriteCredentials("access-1", DateTimeOffset.UtcNow.AddHours(8));
        _endpoint.Enqueue(HttpStatusCode.OK, PlanBody());
        var source = NewSource();
        await source.GetUsageAsync();

        source.RenewNow();
        _now += TimeSpan.FromSeconds(5);
        await source.GetUsageAsync();

        Assert.Equal(0, _renewals);
        Assert.Single(_endpoint.Requests);
    }

    [Fact]
    public async Task Without_a_renewer_the_token_only_waits_as_before()
    {
        var waiting = await NewSource(canRenew: false).GetUsageAsync();

        Assert.Equal(ClaudeOAuthUsageSource.TokenExpiredDetail, waiting.StatusDetail);
        Assert.Empty(_endpoint.Requests);
    }

    [Fact]
    public async Task A_renewer_that_throws_is_a_failed_renewal_not_a_crash()
    {
        var source = new ClaudeOAuthUsageSource(new HttpClient(_endpoint), () => new FileCredentialStore(CredentialsPath),
            CredentialsPath, _dir.Combine("cache"), () => _now, () => null, _ => throw new InvalidOperationException("boom"));

        var waiting = await source.GetUsageAsync();

        Assert.Equal(ClaudeOAuthUsageSource.TokenExpiredDetail, waiting.StatusDetail);
    }

    // --- The renewal itself: Claude Code's own command, found when needed ---

    [Fact]
    public async Task Renewal_runs_claude_auth_status_with_the_claude_found()
    {
        var cli = new RecordingCli(new CliRun(0, "Logged in as someone@example.com", ""));

        var ran = await ClaudeTokenRenewal.With(cli, () => @"C:\bin\claude.exe")(CancellationToken.None);

        Assert.True(ran);
        var (executable, arguments, timeout) = Assert.Single(cli.Runs);
        Assert.Equal(@"C:\bin\claude.exe", executable);
        Assert.Equal(["auth", "status"], arguments);
        Assert.Equal(ClaudeTokenRenewal.Timeout, timeout);
    }

    [Fact]
    public async Task Renewal_without_claude_starts_nothing()
    {
        var cli = new RecordingCli(new CliRun(0, "", ""));

        Assert.False(await ClaudeTokenRenewal.With(cli, () => null)(CancellationToken.None));
        Assert.Empty(cli.Runs);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    public async Task Renewal_that_fails_or_hangs_says_so(int exitCode, bool timedOut)
    {
        var cli = new RecordingCli(new CliRun(exitCode, "", "", timedOut));

        Assert.False(await ClaudeTokenRenewal.With(cli, () => "/usr/local/bin/claude")(CancellationToken.None));
    }

    // --- The Refresh button: only while the token has expired ---

    private static UsageSnapshot Reading(string? detail, bool reauth = false) => new()
    {
        FiveHourUtilizationPercent = 5, WeeklyUtilizationPercent = 17, FetchedAt = DateTimeOffset.UtcNow.AddDays(-5),
        IsStale = detail is not null || reauth, StatusDetail = detail, RequiresReauth = reauth, SourceId = ClaudeOAuthUsageSource.Id
    };

    [Fact]
    public void The_Refresh_button_shows_only_while_the_token_waits()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AppSettings();

        var expired = WidgetViewModel.From(Reading(ClaudeOAuthUsageSource.TokenExpiredDetail), null, settings, now);
        Assert.True(expired.TokenExpired);
        Assert.Contains("Refresh", expired.UsageTooltip);
        // One way forward: the heading's button, not a second one in the health line.
        Assert.Equal(HealthAction.None, expired.Health!.Action);

        Assert.False(WidgetViewModel.From(Reading(null), null, settings, now).TokenExpired);
        Assert.False(WidgetViewModel.From(Reading(null) with { IsStale = true }, null, settings, now).TokenExpired);
        Assert.False(WidgetViewModel.From(Reading(null, reauth: true), null, settings, now).TokenExpired);
    }

    private sealed class RecordingCli(CliRun answer) : IClaudeCli
    {
        public List<(string Executable, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Runs { get; } = [];

        public Task<CliRun> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Runs.Add((executable, arguments, timeout));
            return Task.FromResult(answer);
        }
    }
}
