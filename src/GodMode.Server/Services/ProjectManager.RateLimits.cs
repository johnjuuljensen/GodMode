using GodMode.Server.Models;
using GodMode.Shared.Models;

namespace GodMode.Server.Services;

// Sessions an account's rate limit holds (#596): what is sent to them waits for the reset, and at the reset the server
// sends them on, from the schedule each keeps in its status.json (ProjectStatus.RateLimited). A hold is of the login it was
// taken on (#623): once another is logged in to the account, its sessions are sent on at once, and the user may send one
// on without waiting ("Send anyway")
public partial class ProjectManager
{
    /// <summary>How long after a limit's reset the server sends its sessions on, in seconds: claude's reset is not to the second.</summary>
    public const string ResumeMarginSetting = "RateLimits:ResumeMarginSeconds";

    private TimeSpan ResumeMargin => TimeSpan.FromSeconds(_configuration.GetValue(ResumeMarginSetting, 30.0));

    /// <summary>How often, in seconds, a held session's wait looks at who is logged in to its account (#623).</summary>
    public const string LoginCheckSetting = "RateLimits:LoginCheckSeconds";

    private TimeSpan LoginCheck => TimeSpan.FromSeconds(Math.Max(0.1, _configuration.GetValue(LoginCheckSetting, 10.0)));

    /// <summary>A session's resume at its limit's reset, as scheduled: for which hold, and what cancels it.</summary>
    private sealed record LimitResume(ProjectInfo Project, DateTime Until, CancellationTokenSource Cancel);

    private readonly Dictionary<string, LimitResume> _limitResumes = new();
    private readonly Lock _limitResumesLock = new();

    /// <summary>
    /// Makes the session's resume match its hold (<see cref="ProjectStatus.RateLimited"/>): scheduled at its reset, plus
    /// <see cref="ResumeMargin"/>, when it has one, and none when it has not. After every status push, and for each
    /// session a start recovers.
    /// </summary>
    private void ScheduleLimitResume(ProjectInfo project)
    {
        var id = project.Status.Id;
        var hold = IsTracked(project) ? project.Status.RateLimited : null;
        lock (_limitResumesLock)
        {
            if (_limitResumes.TryGetValue(id, out var scheduled))
            {
                if (hold != null && scheduled.Until == hold.Until && ReferenceEquals(scheduled.Project, project)) return;
                scheduled.Cancel.Cancel();
                _limitResumes.Remove(id);
            }
            if (hold == null) return;
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            var resume = new LimitResume(project, hold.Until, cancel);
            _limitResumes[id] = resume;
            _ = ResumeAtResetAsync(resume);
        }
    }

    private async Task ResumeAtResetAsync(LimitResume resume)
    {
        var id = resume.Project.Status.Id;
        try
        {
            // Until the reset, or until another login replaces the one it was held on
            while (!LoggedOut(resume.Project) && resume.Until + ResumeMargin - DateTime.UtcNow is { Ticks: > 0 } wait)
                await Task.Delay(wait < LoginCheck ? wait : LoginCheck, resume.Cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // Replaced, cleared or the server is stopping: whoever cancelled it has taken it out
            resume.Cancel.Dispose();
            return;
        }
        lock (_limitResumesLock)
        {
            if (!_limitResumes.TryGetValue(id, out var current) || current != resume) return;
            _limitResumes.Remove(id);
        }
        try { await ResumeAfterLimitAsync(resume.Project, resume.Until); }
        catch (Exception ex) { _logger.LogError(ex, "Could not send project {ProjectId} on after its account's rate limit reset", id); }
        finally { resume.Cancel.Dispose(); }
    }

    /// <summary>
    /// The limit that held the session has reset, or another login has replaced the one it was held on (#623): its hold
    /// is cleared, and it is sent what the user sent it meanwhile, or its create's prompt, else, when the limit stopped its
    /// turn, the continuation (<see cref="RateLimitTexts.Continuation"/>), with what was held for it in its inbox. A session
    /// whose claude has exited is resumed with it; one whose claude runs on a login no longer logged in is restarted on
    /// the one that is. One whose account is limited again, until later, waits for that. The account's reset is told once,
    /// by the session that told its hit. With <paramref name="anyway"/> (#623's "Send anyway") it is sent on before the reset:
    /// the account's limit is taken off, and claude's refusal holds it again.
    /// </summary>
    private async Task ResumeAfterLimitAsync(ProjectInfo project, DateTime until, bool anyway = false)
    {
        var id = project.Status.Id;
        if (!IsTracked(project) || project.Status.RateLimited is not { } hold || hold.Until != until) return;
        var account = AccountOf(project);
        var now = DateTime.UtcNow;
        if (anyway) _lifecycle.AccountLimits.Lift(account);
        else if (_lifecycle.AccountLimits.LimitOf(account, now) is { } later && later.Until > until)
        {
            _logger.LogInformation("Project {ProjectId}: its account is limited again, until {Until:u}; it waits for that", id, later.Until);
            await _lifecycle.UpdateStatusAsync(project, status => status with
            {
                RateLimited = status.RateLimited is { } kept ? kept with { Until = later.Until, Window = later.Window, Login = later.Login, Account = later.Account } : null,
            });
            await NotifyStatusChanged(project);
            return;
        }

        // The hold is taken as it is when it is cleared, in one update under the state lock: input held since it was read
        // above goes with it, and a hold the user's stop cleared, or one for a later reset, is left as it is
        RateLimitHold? taken = null;
        await _lifecycle.UpdateStatusAsync(project, status =>
        {
            taken = status.RateLimited;
            return taken?.Until == until ? status with { RateLimited = null, UpdatedAt = now } : status;
        });
        if (taken?.Until != until) return;
        hold = taken;
        await TellResetAsync(account, now);
        var input = hold.Held ?? (hold.Stopped ? RateLimitTexts.Continuation : null);
        _logger.LogInformation("Project {ProjectId}: {Why}; {What}", id,
            anyway ? "the user sends it on before its account's rate limit resets"
            : hold.Until > now ? "another login has replaced the one its account's rate limit held"
            : "its account's rate limit has reset",
            hold.Held != null ? "what was held for it is sent" : hold.Stopped ? "it is told to carry on" : "what is held for it goes when it can take it");

        // A claude launched on a login no longer logged in would ask on that login's account: it is resumed on the one that is
        if (_lifecycle.IsRunning(project) && project.Login?.Id != _lifecycle.AccountLimits.LoginOf(account))
        {
            _logger.LogInformation("Project {ProjectId}: its claude runs on a login no longer logged in; it is restarted on the one that is", id);
            await WithTrackedLockAsync(project, () => _lifecycle.StopAsync(project));
        }

        if (hold.Held != null)
        {
            // The user's own words, held: sent as the user's reply would have been
            await ReplyAndResumeAsync(id, hold.Held, answersPending: true, spoken: false, overCeiling: true);
            return;
        }
        if (_lifecycle.IsRunning(project))
        {
            if (input != null && !await _lifecycle.TrySendHeldAsync(project, input))
                _logger.LogInformation("Project {ProjectId} cannot take the continuation now ({State}); it is not sent", id, project.Status.State);
            await NotifyStatusChanged(project);
            return;
        }
        // Its claude has exited since: resumed with the continuation, and what was held for it
        var reply = await WithTrackedLockAsync(project, () => ReplyAndResumeLockedAsync(project, input, onlyIfInterrupted: false, answersPending: false));
        if (!reply.Delivered) await NotifyStatusChanged(project);
        if (reply.SessionStart is { } sessionStart) await sessionStart;
    }

    /// <summary>
    /// The account's reset, or the end of the login its limit was taken on (#623), told once by the session that told its
    /// hit (<see cref="ProjectStatus.AccountNotice"/>).
    /// </summary>
    private async Task TellResetAsync(string account, DateTime now)
    {
        if (_lifecycle.AccountLimits.TakeReset(account, now) is not { } limit
            || !_projects.TryGetValue(limit.AnnouncerId, out var announcer)) return;
        var loggedIn = _lifecycle.AccountLimits.Logins.Of(account);
        await _lifecycle.UpdateStatusAsync(announcer, status => status with
        {
            AccountNotice = new AccountNotice(now, limit.Until > now
                ? RateLimitTexts.LoggedOut(status.ProfileName, limit.Account ?? AccountLimits.DirNameOf(account), limit.Window, loggedIn?.Email)
                : RateLimitTexts.Reset(RateLimitTexts.Named(status.ProfileName, limit.Account), limit.Window)),
        });
        await NotifyStatusChanged(announcer);
    }

    /// <summary>
    /// Whether another login has replaced the one the session's hold was taken on (#623): it is then sent on at once. A
    /// session whose account cannot be told is not.
    /// </summary>
    private bool LoggedOut(ProjectInfo project)
    {
        if (!IsTracked(project) || project.Status.RateLimited is not { } hold) return false;
        try { return hold.Login != _lifecycle.AccountLimits.LoginOf(AccountOf(project)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Project {ProjectId}: could not tell who is logged in to its account", project.Status.Id);
            return false;
        }
    }

    /// <summary>
    /// Sends a held session on now (#623): its scheduled resume is taken out, and it is resumed as at its reset. With
    /// <paramref name="anyway"/>, before the reset, at the user's word.
    /// </summary>
    private async Task SendHeldOnAsync(ProjectInfo project, bool anyway)
    {
        if (project.Status.RateLimited is not { } hold) return;
        lock (_limitResumesLock)
        {
            if (_limitResumes.Remove(project.Status.Id, out var scheduled)) scheduled.Cancel.Cancel();
        }
        await ResumeAfterLimitAsync(project, hold.Until, anyway);
    }

    /// <summary>
    /// "Send anyway" (#623): sends the held session on without waiting for its account's reset, for a change the server cannot
    /// see (an API key, say). The account's limit is taken off; if claude is refused again, the session is held again.
    /// </summary>
    public async Task SendAnywayAsync(string projectId)
    {
        if (!_projects.TryGetValue(projectId, out var project))
            throw new KeyNotFoundException($"Project {projectId} not found");
        RefuseFailedCreate(project);
        if (project.Status.RateLimited == null)
            throw new InvalidOperationException($"Project {projectId} is not held by a rate limit");
        await SendHeldOnAsync(project, anyway: true);
    }

    /// <summary>
    /// Takes the session's <see cref="ProjectInfo.StoppedByUser"/> (#623): when the user stopped it, their resume or send
    /// now goes through as "Send anyway" does, its account's limit taken off; claude's refusal holds it, and the account,
    /// again. False when the user had not stopped it.
    /// </summary>
    private bool TakeStoppedByUser(ProjectInfo project)
    {
        if (!project.StoppedByUser) return false;
        project.StoppedByUser = false;
        var account = AccountOf(project);
        if (_lifecycle.AccountLimits.LimitOf(account, DateTime.UtcNow) != null)
        {
            _logger.LogInformation("Project {ProjectId}: the user stopped it, and resumes it or sends it something; it goes through whatever its account's rate limit",
                project.Status.Id);
            _lifecycle.AccountLimits.Lift(account);
        }
        return true;
    }

    /// <summary>
    /// Whether the user stopped the session while its account is rate-limited, or held it (#623): their resume or reply
    /// then goes through, past its root's ceiling too, which the limit's reading is over. A ceiling alone (#600) still holds.
    /// </summary>
    private bool StoppedByUserWhileLimited(ProjectInfo project) =>
        project.StoppedByUser && (project.Status.RateLimited != null || _lifecycle.AccountLimits.LimitOf(AccountOf(project), DateTime.UtcNow) != null);

    /// <summary>The limit that holds what is sent to the session now: its own hold, else its account's; null when none does.</summary>
    private (DateTime Until, string? Window)? LimitHolding(ProjectInfo project) =>
        project.Status.RateLimited is { } hold ? (hold.Until, hold.Window)
        : _lifecycle.AccountLimits.LimitOf(AccountOf(project), DateTime.UtcNow) is { } limit ? (limit.Until, limit.Window)
        : null;

    /// <summary>
    /// Holds the session for its account's limit, when one holds it (<see cref="LimitHolding"/>): it is sent on at the
    /// reset, with <paramref name="userText"/>, the user's input, after what the user sent before it. False, with nothing
    /// held, when no limit holds it.
    /// </summary>
    private async Task<bool> HoldForLimitAsync(ProjectInfo project, string? userText)
    {
        // The user's send to a session they stopped goes through (#623): with what was held for it since, when anything was
        if (userText != null && TakeStoppedByUser(project))
        {
            if (project.Status.RateLimited == null) return false;
            await _lifecycle.UpdateStatusAsync(project, status => status with
            {
                RateLimited = status.RateLimited is { } held ? held with { Held = WithHeld(held.Held, userText) } : null,
            });
            await SendHeldOnAsync(project, anyway: true);
            return true;
        }
        if (LimitHolding(project) is not { Until: var until, Window: var window }) return false;
        var now = DateTime.UtcNow;
        var account = AccountOf(project);
        var login = _lifecycle.AccountLimits.Logins.Of(account);
        await _lifecycle.UpdateStatusAsync(project, status => status with
        {
            RateLimited = status.RateLimited is { } hold
                ? hold with { Held = WithHeld(hold.Held, userText) }
                : new RateLimitHold(until, window, now, Held: userText, Login: login?.Id, Account: _lifecycle.AccountLimits.NameOf(account)),
            UpdatedAt = now,
        });
        // Held on a login no longer logged in (#623): sent on now, with what was just added to it
        if (LoggedOut(project))
        {
            await SendHeldOnAsync(project, anyway: false);
            return true;
        }
        _logger.LogInformation("Project {ProjectId}: its account is rate-limited until {Until:u}; {What} is held for the reset",
            project.Status.Id, until, userText != null ? "the user's input" : "what was sent to it");
        await NotifyStatusChanged(project);
        return true;
    }

    /// <summary>
    /// The account of the session: the config dir its last launch ran claude under, else the one its launch would, from
    /// its profile's and root's environment as they are now (claude's default when they cannot be read).
    /// </summary>
    private string AccountOf(ProjectInfo project)
    {
        if (project.ConfigDir is { } launched) return launched;
        var profileName = project.ProfileName ?? project.Status.ProfileName;
        try
        {
            var (action, stripEnvVarProfile, _) = ResolveLaunchAction(project, profileName);
            return ConfigDirOf(MergeAndExpandEnvironment(ProfileEnvironment(_snapshot, profileName ?? ""), action.Environment, profileName,
                stripEnvVarProfile) ?? []);
        }
        catch (LaunchConfigException)
        {
            return ConfigDirOf(new Dictionary<string, string>());
        }
    }

    /// <summary>After a start's recovery: each held session's limit marks its account again, and its resume is scheduled.</summary>
    private void ScheduleRecoveredLimits()
    {
        // The session that told of a limit tells of its reset, as before the restart
        foreach (var project in _projects.Values.OrderByDescending(p => p.Status.AccountNotice != null))
        {
            if (project.Status.RateLimited is not { } hold) continue;
            // A hold of a login no longer logged in seeds nothing (#623): its resume sends it on at once
            if (!_lifecycle.AccountLimits.Seed(AccountOf(project), hold.Until, hold.Window, project.Status.Id, hold.Login, hold.Account))
                _logger.LogInformation("Project {ProjectId}: the login its rate limit held is no longer logged in; it is sent on", project.Status.Id);
            ScheduleLimitResume(project);
        }
    }
}
