using System.Text.Json;
using GodMode.FakeClaude;
using GodMode.Server.Services;
using GodMode.Shared.Enums;
using GodMode.Shared.Models;

namespace GodMode.Server.Tests.Lifecycle;

/// <summary>
/// Issue #623: an account is its config dir plus who is logged in to it, <c>oauthAccount.accountUuid</c> in its
/// <c>.claude.json</c>. A limit and a usage reading are of the login they were taken on: once another is logged in, the
/// sessions the limit held are sent on at once, with what was held for them, and the old login's readings refuse nothing;
/// a restart seeds no hold of a login no longer logged in. "Send anyway" sends a held session on without waiting, and claude's
/// refusal holds it again. The harness's profile runs claude under a config dir of its own, with a fake <c>.claude.json</c>.
/// </summary>
public sealed class AccountLoginTests : IDisposable
{
    private const string Before = "11111111-1111-1111-1111-111111111111", After = "22222222-2222-2222-2222-222222222222";

    private static DateTimeOffset In(TimeSpan time) => DateTimeOffset.UtcNow + time;

    /// <summary>A reset the test never reaches.</summary>
    private static readonly TimeSpan Later = TimeSpan.FromHours(3);

    private readonly string _configDir = Path.Combine(Path.GetTempPath(), $"godmode-login-{Guid.NewGuid():N}");

    public AccountLoginTests()
    {
        Directory.CreateDirectory(_configDir);
        LogIn(Before, "before@example.com");
    }

    public void Dispose()
    {
        try { Directory.Delete(_configDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Logs the config dir in to <paramref name="id"/>, as claude's login writes it: its <c>oauthAccount</c> among the rest.</summary>
    private void LogIn(string id, string email)
    {
        var path = Path.Combine(_configDir, ".claude.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            numStartups = 3,
            oauthAccount = new { accountUuid = id, emailAddress = email, organizationUuid = "org" },
        }));
        // A new write time, whatever the file system's resolution
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(id == Before ? -60 : 60));
    }

    private LifecycleHarness Harness(FakeScript script, IReadOnlyDictionary<string, object>? rootConfig = null) =>
        new(script, rootConfig,
            settings: new Dictionary<string, string?>
            {
                [ProjectManager.ResumeMarginSetting] = "0",
                [ProjectManager.LoginCheckSetting] = "0.2",
            },
            profileEnvironment: new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = _configDir });

    /// <summary>The prompt's turn is stopped by the limit; the next input's turn is stopped again (claude refuses it).</summary>
    private static FakeScript StoppedTwice(DateTimeOffset resetsAt) =>
        new FakeScript().EmitInit().AwaitStdin().EmitUser("Say hello", echo: true).EmitRateLimitStop(resetsAt)
            .AwaitStdin().EmitRateLimitStop(resetsAt).AwaitStdin();

    /// <summary>The prompt's turn is stopped by the limit, and the session then waits.</summary>
    private static FakeScript Stopped(DateTimeOffset resetsAt) =>
        new FakeScript().EmitInit().AwaitStdin().EmitUser("Say hello", echo: true).EmitRateLimitStop(resetsAt).AwaitStdin();

    /// <summary>A resumed session's first input is answered "carried on".</summary>
    private static FakeScript CarriesOn() =>
        new FakeScript().EmitInit().AwaitStdin().EmitUser("carry on", echo: true).EmitAssistant("Carrying on.").Sleep(50)
            .EmitResult("carried on").AwaitStdin();

    private static Task<ProjectStatus> WaitForLimitedAsync(LifecycleHarness harness, string projectId) =>
        harness.WaitForStatusPushAsync(projectId, status => status is { State: ProjectState.Idle, RateLimited.Stopped: true });

    [Fact]
    public async Task ALoginToAnotherAccount_SendsTheHeldSessionOn_WithWhatWasHeld_AndTheOldReadingsRefuseNothing()
    {
        // The rejection's reading is 100% of the five-hour window, over the root's ceiling
        await using var harness = Harness(Stopped(In(Later)), new Dictionary<string, object> { ["usageCeiling"] = new { session = 0.9 } });
        var created = await harness.CreateProjectAsync("first");
        var limited = await WaitForLimitedAsync(harness, created.Id);
        Assert.Equal(Before, limited.RateLimited!.Login);
        Assert.Equal("before@example.com", limited.RateLimited.Account);
        Assert.Contains("before@example.com", limited.AccountNotice?.Text);
        Assert.Equal("before@example.com", Assert.Single(harness.Projects.GetUsage()).Name);
        await harness.Projects.SendInputAsync(created.Id, "Fix it");
        Assert.Equal("Fix it", (await harness.Projects.GetStatusAsync(created.Id)).RateLimited?.Held);
        Assert.Contains("holds its work", (await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CreateProjectAsync("second"))).Message);

        harness.UseScript(CarriesOn());
        LogIn(After, "after@example.com");

        // Its claude ran on the old login: it is restarted on the new one, and sent what was held
        var resumed = await harness.WaitForStdinAsync(created.Id, index: 1);
        Assert.Contains("Fix it", resumed.Stdin[0]);
        await LifecycleHarness.WaitUntilAsync(
            async () => (await harness.Projects.GetStatusAsync(created.Id)) is { State: ProjectState.Idle, LastResult: "carried on" },
            null, () => $"the resumed turn did not end.\n{harness.Describe(created.Id)}");
        var status = await harness.Projects.GetStatusAsync(created.Id);
        Assert.Null(status.RateLimited);
        Assert.Contains("before@example.com is no longer logged in", status.AccountNotice?.Text);
        Assert.Contains("after@example.com", status.AccountNotice?.Text);

        // The old login's reading no longer counts against the ceiling
        Assert.Empty(harness.Projects.GetUsage());
        await harness.CreateProjectAsync("second");
    }

    [Fact]
    public async Task ARestart_WithAHoldOfALoginNoLongerLoggedIn_SeedsNothing_AndSendsItOn()
    {
        await using var harness = Harness(Stopped(In(Later)));
        var created = await harness.CreateProjectAsync("first");
        await WaitForLimitedAsync(harness, created.Id);

        harness.UseScript(CarriesOn());
        await harness.RestartAsync(whileStopped: () => LogIn(After, "after@example.com"));

        var resumed = await harness.WaitForStdinAsync(created.Id, index: 1);
        Assert.Contains("it has reset. Carry on from where you were.", resumed.Stdin[0]);
        await LifecycleHarness.WaitUntilAsync(
            async () => (await harness.Projects.GetStatusAsync(created.Id)) is { State: ProjectState.Idle, LastResult: "carried on", RateLimited: null },
            null, () => $"the resumed turn did not end.\n{harness.Describe(created.Id)}");

        // The account is not limited: a new session's prompt is sent, not held
        var second = await harness.CreateProjectAsync("second");
        Assert.Null((await harness.Projects.GetStatusAsync(second.Id)).RateLimited);
        Assert.Contains("Say hello", (await harness.WaitForStdinAsync(second.Id)).Stdin[0]);
    }

    [Fact]
    public async Task SendAnyway_SendsTheHeldSessionOn_AndARefusalHoldsItAgain()
    {
        await using var harness = Harness(StoppedTwice(In(Later)));
        var created = await harness.CreateProjectAsync();
        var limited = await WaitForLimitedAsync(harness, created.Id);
        var pushes = harness.Hub.Pushes.Count;

        await harness.Projects.SendAnywayAsync(created.Id);

        var sent = await harness.WaitForStdinAsync(created.Id, count: 2);
        Assert.Contains("it has reset. Carry on from where you were.", sent.Stdin[1]);
        // Refused again: held again, on the same login
        var again = await harness.WaitForStatusPushAsync(created.Id,
            status => status is { State: ProjectState.Idle, RateLimited.Stopped: true } && status.RateLimited.Since > limited.RateLimited!.Since);
        Assert.Equal(Before, again.RateLimited!.Login);
        Assert.Contains(harness.Hub.Pushes.Skip(pushes), push => push.Status?.Id == created.Id && push.Status.RateLimited == null);
        // What is sent to it now waits for the reset
        await harness.Projects.SendInputAsync(created.Id, "Fix it");
        Assert.Equal("Fix it", (await harness.Projects.GetStatusAsync(created.Id)).RateLimited?.Held);
        Assert.Equal(2, harness.Launches(created.Id)[0].Stdin.Count);
    }

    [Fact]
    public async Task SendAnyway_OnASessionNoLimitHolds_IsRefused()
    {
        await using var harness = Harness(CarriesOn());
        var created = await harness.CreateProjectAsync(prompt: null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Projects.SendAnywayAsync(created.Id));
    }
}
