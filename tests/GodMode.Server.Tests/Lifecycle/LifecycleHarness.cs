using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using GodMode.FakeClaude;
using SessionState = GodMode.ProjectFiles.SessionState;
using GodMode.Server.Auth;
using GodMode.Server.Models;
using GodMode.Server.Services;
using GodMode.Shared;
using GodMode.Shared.Enums;
using GodMode.Server.Hubs;
using GodMode.Shared.Hubs;
using GodMode.Shared.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;

namespace GodMode.Server.Tests.Lifecycle;

/// <summary>
/// The real <see cref="ProjectManager"/> and <see cref="ClaudeProcessManager"/>, wired as Program.cs
/// wires them, launching <c>GodMode.FakeClaude</c> instead of <c>claude</c>. Each harness owns a temp
/// roots dir with one root, <see cref="RootName"/>, whose minimal <c>.godmode-root/config.json</c>
/// names its profile and tells the fake where its script and sidecar are, and any extra roots asked for,
/// configured the same way. Every project launched from them plays the script last passed to
/// <see cref="UseScript"/> and records to <c>fake-claude-{id}.jsonl</c> in its working folder, one
/// file per session, so sessions that share a folder record apart.
/// </summary>
internal sealed class LifecycleHarness : IAsyncDisposable
{
    public const string RootName = "lifecycle";
    public const string ProfileName = "lifecycle";

    /// <summary>Long enough for a full parallel run on a busy machine; each wait returns as soon as its condition holds.</summary>
    public static readonly TimeSpan DefaultTimeout = TestTimeouts.Wait;

    private const string RecordFileName = $"fake-claude-{FakeClaudeEnvironment.SessionPlaceholder}.jsonl";

    private readonly string _workDir;
    private ServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly List<ServiceProvider> _stopped = [];
    private readonly List<string> _projectIds = [];
    private readonly CapturingLoggerProvider _logs = new();
    private readonly McpHost? _mcp;
    private readonly AuthSettings? _auth;
    private readonly Func<IRootConfigReader, IRootConfigReader>? _rootConfigReader;

    /// <summary>The setting of the harness's scan folder, <see cref="RootsDir"/>.</summary>
    public const string ScanSetting = $"{RootSources.ScanSection}:test";

    /// <summary>The temp dir everything the harness and the server write lives under.</summary>
    public string WorkDir => _workDir;

    /// <summary>The server's one scan folder (<see cref="ScanSetting"/>): one subdirectory per root.</summary>
    public string RootsDir { get; }

    public string RootPath { get; }
    public string ScriptPath { get; }
    public IProjectManager Projects { get; private set; }

    /// <summary>The server's warnings and errors so far, across restarts.</summary>
    public IReadOnlyCollection<string> Warnings => _logs.Lines;

    /// <summary>Everything the server logged so far, at any level, across restarts.</summary>
    public IReadOnlyCollection<string> AllLogs => _logs.AllLines;

    /// <summary>Every push the server makes to its hub clients (since the last <see cref="RestartAsync"/>).</summary>
    public RecordingHubContext Hub { get; private set; } = new();

    /// <summary>The fake's apphost next to the test assembly (copied there by the project reference).</summary>
    public static string FakeClaudePath =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "GodMode.FakeClaude.exe" : "GodMode.FakeClaude");

    /// <param name="script">The script every launch plays until <see cref="UseScript"/> replaces it.</param>
    /// <param name="rootConfig">Extra top-level properties for the root's config.json (for example <c>claudeArgs</c>).</param>
    /// <param name="settings">Extra server configuration, applied over the harness defaults.</param>
    /// <param name="extraRoots">More roots beside <see cref="RootName"/>, each in the profile given, configured as it is.</param>
    /// <param name="profileEnvironment">The environment of <see cref="ProfileName"/>, in the server's <c>Profiles:&lt;name&gt;:Environment</c>.</param>
    /// <param name="mcpEndpoint">Serve the MCP endpoint (<see cref="McpHost"/>), so a fake's <c>permission</c> step reaches the server.</param>
    /// <param name="configFiles">JSON config files after the settings, in order, as the instance's file comes after appsettings.</param>
    /// <param name="auth">The server's authentication settings, as the start resolved them (its key file, say); none when null.</param>
    /// <param name="rootConfigReader">Wraps the server's reader of root configs, so a test can act between two of its reads.</param>
    public LifecycleHarness(
        FakeScript script,
        IReadOnlyDictionary<string, object>? rootConfig = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        IReadOnlyList<(string Root, string Profile)>? extraRoots = null,
        IReadOnlyDictionary<string, string>? profileEnvironment = null,
        bool mcpEndpoint = false,
        IReadOnlyList<string>? configFiles = null,
        AuthSettings? auth = null,
        Func<IRootConfigReader, IRootConfigReader>? rootConfigReader = null)
    {
        _auth = auth;
        _rootConfigReader = rootConfigReader;
        _workDir = ServerProcess.CreateWorkDir("lifecycle");
        RootsDir = Path.Combine(_workDir, "roots");
        RootPath = Path.Combine(RootsDir, RootName);
        ScriptPath = Path.Combine(_workDir, "fake-claude.script");
        UseScript(script);
        WriteRootConfig(RootPath, ProfileName, rootConfig);
        foreach (var (root, profile) in extraRoots ?? [])
            WriteRootConfig(Path.Combine(RootsDir, root), profile, rootConfig);
        var configuration = new Dictionary<string, string?>
        {
            [ScanSetting] = RootsDir,
            [ClaudeProcessManager.ExecutableSetting] = FakeClaudePath,
            // Ceilings, not the subject: a test of a script's timeout sets its own
            [ProjectManager.ListScriptTimeoutSetting] = Seconds(TestTimeouts.Script),
            [ProjectManager.StatusScriptTimeoutSetting] = Seconds(TestTimeouts.Script),
            // Caps a shutdown's grace period, which a test that waits on claude's answer to the interrupt raises
            [ProjectManager.ShutdownTimeoutSetting] = Seconds(TestTimeouts.Script),
            // The data directory, and so the fallback root a server with no roots has and holds, is the harness's own
            [ApiKeyFile.PathSetting] = Path.Combine(_workDir, "data", ApiKeyFile.FileName),
        };
        foreach (var (variable, value) in profileEnvironment ?? new Dictionary<string, string>())
            configuration[$"{RootSources.ProfilesSection}:{ProfileName}:Environment:{variable}"] = value;
        if (mcpEndpoint)
        {
            _mcp = new McpHost(() => Projects!, _logs);
            configuration["Urls"] = _mcp.Url;
        }
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            configuration[key] = value;

        var builder = new ConfigurationBuilder().AddInMemoryCollection(configuration);
        foreach (var file in configFiles ?? []) builder.AddJsonFile(file, optional: false);
        _configuration = builder.Build();
        _services = BuildServices(_configuration, _logs, Hub, _auth, _rootConfigReader);
        Projects = _services.GetRequiredService<IProjectManager>();
    }

    /// <summary>
    /// Restarts the server over the same roots: the host stops (every project is stopped and
    /// persisted), then a new server, with a new hub, recovers the projects from their files and
    /// carries on with those the shutdown interrupted, as Program.cs does once the server is started.
    /// </summary>
    /// <param name="resume">False to leave carrying on to the test, which calls <see cref="IProjectManager.ResumeInterruptedProjectsAsync"/>.</param>
    /// <param name="whileStopped">Done between the stop and the new server's start: a change no server sees happen.</param>
    public async Task RestartAsync(bool resume = true, Action? whileStopped = null)
    {
        StopHost();
        whileStopped?.Invoke();
        _stopped.Add(_services);
        Hub = new RecordingHubContext();
        _services = BuildServices(_configuration, _logs, Hub, _auth, _rootConfigReader);
        Projects = _services.GetRequiredService<IProjectManager>();
        await Projects.RecoverProjectsAsync();
        if (resume) await Projects.ResumeInterruptedProjectsAsync();
    }

    /// <summary>Reads the configuration's sources again, as a reload of the instance's config file does.</summary>
    public void ReloadConfiguration() => ((IConfigurationRoot)_configuration).Reload();

    /// <summary>Changes one setting in place, for the server's next read of it (a setting it reads each time).</summary>
    public void Configure(string key, TimeSpan seconds) => _configuration[key] = Seconds(seconds);

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Replaces the script that the next launch plays. Running fakes keep the one they loaded.</summary>
    public void UseScript(FakeScript script) => script.Save(ScriptPath);

    private void WriteRootConfig(string rootPath, string profileName, IReadOnlyDictionary<string, object>? extra)
    {
        var config = new Dictionary<string, object>
        {
            ["profileName"] = profileName,
            ["environment"] = new Dictionary<string, string>
            {
                [FakeClaudeEnvironment.Script] = ScriptPath,
                [FakeClaudeEnvironment.Record] = RecordFileName,
            },
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, object>())
            config[key] = value;

        var godModeRoot = Path.Combine(rootPath, ".godmode-root");
        Directory.CreateDirectory(godModeRoot);
        File.WriteAllText(Path.Combine(godModeRoot, "config.json"), JsonSerializer.Serialize(config));
    }

    private static ServiceProvider BuildServices(IConfiguration configuration, ILoggerProvider logs, RecordingHubContext hub, AuthSettings? auth,
        Func<IRootConfigReader, IRootConfigReader>? wrapRootConfigReader)
    {
        var services = new ServiceCollection();
        if (auth != null) services.AddSingleton(auth);
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddSignalR();
        services.AddSingleton<IHubContext<ProjectHub, IProjectHubClient>>(hub);
        services.AddSingleton(configuration);
        services.AddSingleton<ClaudeProcessManager>();
        services.AddSingleton<HoldingProcessManager>();
        services.AddSingleton<IClaudeProcessManager>(provider => provider.GetRequiredService<HoldingProcessManager>());
        services.AddSingleton<StatusUpdater>();
        services.AddSingleton<FailingSaves>();
        services.AddSingleton<IStatusUpdater>(provider => provider.GetRequiredService<FailingSaves>());
        services.AddSingleton<ProjectLifecycle>();
        services.AddSingleton<RootConfigReader>();
        services.AddSingleton<IRootConfigReader>(provider =>
            wrapRootConfigReader is null ? provider.GetRequiredService<RootConfigReader>() : wrapRootConfigReader(provider.GetRequiredService<RootConfigReader>()));
        services.AddSingleton<IScriptRunner, ScriptRunner>();
        services.AddSingleton<IHostApplicationLifetime, ApplicationLifetime>();
        services.AddSingleton<IProjectManager, ProjectManager>();
        return services.BuildServiceProvider();
    }

    // ── Projects ──

    /// <summary>
    /// Creates a project (the default "Create" action) in the harness root, or in
    /// <paramref name="root"/> of <paramref name="profile"/>, and returns its status. A null
    /// <paramref name="prompt"/> sends none, as the form does with the description left empty;
    /// <paramref name="parentId"/> names the session that starts it.
    /// </summary>
    public async Task<ProjectStatus> CreateProjectAsync(string name = "p1", string? prompt = "Say hello",
        string root = RootName, string profile = ProfileName, IReadOnlyDictionary<string, object>? inputs = null, string? parentId = null)
    {
        var request = new Dictionary<string, JsonElement> { ["name"] = JsonSerializer.SerializeToElement(name) };
        if (prompt != null) request["prompt"] = JsonSerializer.SerializeToElement(prompt);
        foreach (var (key, value) in inputs ?? new Dictionary<string, object>())
            request[key] = JsonSerializer.SerializeToElement(value);
        var status = (await Projects.CreateProjectAsync(new CreateProjectRequest(profile, root, request, ParentId: parentId))).Project
            ?? throw new InvalidOperationException("the create made no project: its action starts no session");
        _projectIds.Add(status.Id);
        Session(status.Id);
        return status;
    }

    /// <summary>
    /// Adopts the folder <paramref name="path"/> of the harness root (or <paramref name="root"/>), as the
    /// app's Adopt does, and returns the session's status.
    /// </summary>
    public async Task<ProjectStatus> AdoptAsync(string path, string? action = null, IReadOnlyDictionary<string, object>? inputs = null,
        string root = RootName, string profile = ProfileName)
    {
        var request = (inputs ?? new Dictionary<string, object>()).ToDictionary(input => input.Key, input => JsonSerializer.SerializeToElement(input.Value));
        var status = await Projects.AdoptFolderAsync(profile, root, path, action, request);
        _projectIds.Add(status.Id);
        Session(status.Id);
        return status;
    }

    /// <summary>The working folder and id of each session seen tracked, so a deleted one's are still known.</summary>
    private readonly ConcurrentDictionary<string, (string ProjectPath, string SessionId)> _sessions = new();

    /// <summary>
    /// The working folder of a session, as the server tracks it, or as it did: its ID,
    /// <c>{profile}/{root}/{id}</c>, does not say where its folder is.
    /// </summary>
    public string ProjectPath(string projectId) => Session(projectId).ProjectPath;

    /// <summary>The session's state folder, <c>{working folder}/.godmode/sessions/{id}/</c>.</summary>
    /// <summary>The session's MCP config while its claude runs: <c>{root}/logs/{id}.mcp-config.json</c>, out of its working folder.</summary>
    public string McpConfigPath(string projectId) => McpConfigFile.PathFor(RootPath, projectId.Split('/')[^1]);

    public string StatePath(string projectId) =>
        Session(projectId) is var (projectPath, sessionId) ? SessionState.PathOf(projectPath, sessionId) : throw new UnreachableException();

    /// <summary>
    /// The pattern of an ID's date, <c>yymmdd</c>: today's, or yesterday's, for a session created just before a midnight
    /// the test's assertion comes after (#568).
    /// </summary>
    public static string DatePattern
    {
        get
        {
            var today = DateTime.Now;
            return $"(?:{today.AddDays(-1):yyMMdd}|{today:yyMMdd})";
        }
    }

    /// <summary>
    /// The pattern of the ID of a session created today (<see cref="DatePattern"/>) in <paramref name="root"/> from
    /// <paramref name="kind"/> (the harness's one action, <c>Create</c>, unless a script names one), named
    /// <paramref name="slug"/>: <c>{profile}/{root}/yymmdd-{kind}-{slug}-{suffix}</c>.
    /// </summary>
    public static string IdPattern(string slug, string kind = "create", string root = RootName, string profile = ProfileName) =>
        $"^{Regex.Escape($"{profile}/{root}/")}{DatePattern}{Regex.Escape($"-{kind}-{slug}-")}[a-z2-7]{{4}}$";

    /// <summary>An id as the server makes them, for a session a test writes to disk itself.</summary>
    public const string PlantedSessionId = "260101-create-planted-abcd";

    /// <summary>The ID the server recovers a session planted in this harness's root under.</summary>
    public static string PlantedId(string sessionId = PlantedSessionId) => $"{ProfileName}/{RootName}/{sessionId}";

    /// <summary>
    /// Makes the state folder of session <paramref name="sessionId"/> in <paramref name="folder"/>, as a
    /// server leaves it (<c>.godmode/sessions/{id}/</c>), with <paramref name="status"/> in it when given;
    /// returns the state folder.
    /// </summary>
    public static string PlantSession(string folder, string sessionId = PlantedSessionId, ProjectStatus? status = null)
    {
        var state = SessionState.PathOf(folder, sessionId);
        Directory.CreateDirectory(state);
        if (status != null)
            File.WriteAllText(Path.Combine(state, "status.json"), JsonSerializer.Serialize(status, JsonDefaults.Options));
        return state;
    }

    private (string ProjectPath, string SessionId) Session(string projectId)
    {
        if (((ProjectManager)Projects).Tracked(projectId) is { } tracked)
            return _sessions[projectId] = (tracked.ProjectPath, tracked.SessionId);
        return _sessions.TryGetValue(projectId, out var seen) ? seen
            : throw new InvalidOperationException($"session {projectId} is not tracked, and has not been");
    }

    public IClaudeProcessManager ProcessManager => _services.GetRequiredService<IClaudeProcessManager>();

    public ProjectLifecycle Lifecycle => _services.GetRequiredService<ProjectLifecycle>();

    /// <summary>The server's status saves, which a test can make fail (since the last <see cref="RestartAsync"/>).</summary>
    public FailingSaves StatusSaves => _services.GetRequiredService<FailingSaves>();

    /// <summary>
    /// Holds the next launch (a create's or a resume's) after its claim, before its process is
    /// started, until <see cref="LaunchHold.Release"/>.
    /// </summary>
    public LaunchHold HoldNextLaunch() => _services.GetRequiredService<HoldingProcessManager>().HoldNext();

    /// <summary>How many launches (creates' and resumes') of the project have been asked of the process manager, whether or not their process has started yet.</summary>
    public int LaunchesAsked(string projectId) => _services.GetRequiredService<HoldingProcessManager>().Asked(projectId);

    /// <summary>Opens a client connection to the hub.</summary>
    public HarnessConnection Connect(string connectionId) =>
        new(connectionId, Hub, Projects, _services.GetRequiredService<ILogger<ProjectHub>>());

    /// <summary>Stops the host as the server's does on shutdown: raises ApplicationStopping and waits for its handlers.</summary>
    public void StopHost() => ((ApplicationLifetime)_services.GetRequiredService<IHostApplicationLifetime>()).StopApplication();

    /// <summary>
    /// Runs <paramref name="callback"/> when the host stops, before the server's own handlers
    /// (ApplicationStopping runs the latest registration first).
    /// </summary>
    public void OnHostStopping(Action callback) =>
        _services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(callback);

    /// <summary>The server's own record of a project, found as the MCP endpoint finds it: by the token in its latest launch's MCP config.</summary>
    public ProjectInfo ProjectInfo(string projectId) =>
        Projects.ValidateProjectToken(projectId, GodModeMcpEntry.Of(Launches(projectId)[^1]).Token)
        ?? throw new InvalidOperationException($"project {projectId} does not accept its launch's token");

    /// <summary>The server's own record of a project, whether or not a launch of it has recorded anything.</summary>
    public ProjectInfo Tracked(string projectId) =>
        ((ProjectManager)Projects).Tracked(projectId) ?? throw new InvalidOperationException($"project {projectId} is not tracked");

    /// <summary>
    /// Polls the in-memory status until it reaches <paramref name="state"/>, then waits out the change
    /// that set it. The server changes a status in steps and saves it under the project's state lock,
    /// and the status is read without it: a poll can see the state before the rest of its change (a
    /// result sets Idle, then withdraws a pending prompt), and status.json before its save (#371).
    /// Returns the status as that change left it, or the one polled if the state has moved on since.
    /// </summary>
    public async Task<ProjectStatus> WaitForStateAsync(string projectId, ProjectState state, TimeSpan? timeout = null)
    {
        ProjectStatus status = await Projects.GetStatusAsync(projectId);
        await WaitUntilAsync(async () => (status = await Projects.GetStatusAsync(projectId)).State == state, timeout,
            () => $"project {projectId} did not reach {state}; it is {status.State}.\n{Describe(projectId)}");
        if (((ProjectManager)Projects).Tracked(projectId)?.Process.StateLock is not { } stateLock) return status;
        Assert.True(await stateLock.WaitAsync(timeout ?? DefaultTimeout), $"project {projectId} reached {state}, and its state lock was not freed.\n{Describe(projectId)}");
        try { return await Projects.GetStatusAsync(projectId) is { } settled && settled.State == state ? settled : status; }
        finally { stateLock.Release(); }
    }

    /// <summary>
    /// Waits for a <c>StatusChanged</c> push for the project that satisfies <paramref name="condition"/>,
    /// among those after the first <paramref name="skip"/>.
    /// </summary>
    public async Task<ProjectStatus> WaitForStatusPushAsync(string projectId, Func<ProjectStatus, bool> condition,
        int skip = 0, TimeSpan? timeout = null)
    {
        ProjectStatus? pushed = null;
        await WaitUntilAsync(() => Task.FromResult((pushed = Hub.StatusPushes(projectId).Skip(skip).LastOrDefault(condition)) != null),
            timeout,
            () => $"no matching StatusChanged was pushed for project {projectId}; pushed: " +
                  $"{string.Join(", ", Hub.StatusPushes(projectId).Select(s => s.State))}.\n{Describe(projectId)}");
        return pushed!;
    }

    /// <summary>
    /// status.json as it is on disk, which is what recovery and a restarted server read. The server
    /// rewrites it in place, so a read can meet a locked or half-written file; those are retried.
    /// </summary>
    public ProjectStatus ReadStatusFile(string projectId)
    {
        var path = Path.Combine(StatePath(projectId), "status.json");
        return Retried(() => JsonSerializer.Deserialize<ProjectStatus>(ReadShared(path), JsonDefaults.Options)!);
    }

    /// <summary>
    /// session-id as it is on disk. The server replaces it whole (a new file moved over it), and on
    /// Windows the file cannot be opened while it is being replaced; that is retried.
    /// </summary>
    public string ReadSessionIdFile(string projectId) =>
        Retried(() => ReadShared(Path.Combine(StatePath(projectId), "session-id")));

    private static T Retried<T>(Func<T> read)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return read(); }
            catch (Exception ex) when (ex is IOException or JsonException && attempt < 50) { Thread.Sleep(20); }
        }
    }

    public string ReadOutputFile(string projectId) =>
        ReadShared(Path.Combine(StatePath(projectId), "output.jsonl"));

    /// <summary>Reads a file the server may still hold open for writing (output.jsonl, errs.txt, status.json).</summary>
    internal static string ReadShared(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    // ── What the fake saw ──

    public IReadOnlyList<FakeLaunch> Launches(string projectId) =>
        Session(projectId) is var (projectPath, sessionId)
            ? FakeRecording.Read(Path.Combine(projectPath, RecordFileName.Replace(FakeClaudeEnvironment.SessionPlaceholder, sessionId)))
            : throw new UnreachableException();

    /// <summary>Waits until the project's launch number <paramref name="index"/> satisfies <paramref name="condition"/>.</summary>
    public async Task<FakeLaunch> WaitForLaunchAsync(string projectId, Func<FakeLaunch, bool> condition, int index = 0,
        TimeSpan? timeout = null)
    {
        FakeLaunch? launch = null;
        await WaitUntilAsync(() =>
            {
                var launches = Launches(projectId);
                launch = launches.Count > index ? launches[index] : null;
                return Task.FromResult(launch != null && condition(launch));
            }, timeout,
            () => $"launch {index} of project {projectId} did not reach the expected condition.\n{Describe(projectId)}");
        return launch!;
    }

    /// <summary>Waits for the launch to have received <paramref name="count"/> stdin lines.</summary>
    public Task<FakeLaunch> WaitForStdinAsync(string projectId, int count = 1, int index = 0) =>
        WaitForLaunchAsync(projectId, l => l.Stdin.Count >= count, index);

    public static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Polls <paramref name="condition"/> until it holds (true) or the timeout passes (false).</summary>
    public static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(20);
        }
        return true;
    }

    /// <summary>As <see cref="WaitForAsync"/>, failing the test with <paramref name="failure"/> on timeout.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout, Func<string> failure)
    {
        if (!await WaitForAsync(condition, timeout))
            Assert.Fail(failure());
    }

    /// <summary>Everything a failed wait needs to be diagnosed from the test output alone.</summary>
    public string Describe(string projectId)
    {
        var godMode = StatePath(projectId);
        string Read(string file) => File.Exists(Path.Combine(godMode, file)) ? ReadShared(Path.Combine(godMode, file)) : "(none)";
        var launches = Launches(projectId);
        return $"""
            status.json: {Read("status.json")}
            output.jsonl:
            {Read("output.jsonl")}
            errs.txt:
            {Read("errs.txt")}
            fake launches: {launches.Count}
            {string.Join("\n", launches.Select(l => $"  pid {l.Pid}, stdin lines {l.Stdin.Count}, exit {l.ExitCode?.ToString() ?? "(none)"}" +
                string.Concat(l.Permissions.Select(p => $"\n    permission answer: {p}"))))}
            server warnings and errors (all projects):
            {string.Join("\n", _logs.Lines)}
            """;
    }

    /// <summary>The real <see cref="ClaudeProcessManager"/>, whose next launch a test can hold before it starts its process.</summary>
    private sealed class HoldingProcessManager(ClaudeProcessManager inner) : IClaudeProcessManager
    {
        private LaunchHold? _next;
        private readonly ConcurrentQueue<string> _asked = new();

        public LaunchHold HoldNext() => _next = new LaunchHold();

        public int Asked(string projectId) => _asked.Count(id => id == projectId);

        private async Task PassAsync()
        {
            if (Interlocked.Exchange(ref _next, null) is { } hold) await hold.WaitAsync();
        }

        public async Task<int> StartClaudeProcessAsync(ProjectInfo project, string? initialPrompt, CancellationToken cancellationToken,
            Dictionary<string, string>? extraEnvironment = null, string[]? extraArgs = null)
        {
            _asked.Enqueue(project.Status.Id);
            await PassAsync();
            return await inner.StartClaudeProcessAsync(project, initialPrompt, cancellationToken, extraEnvironment, extraArgs);
        }

        public async Task<int> ResumeClaudeProcessAsync(ProjectInfo project, CancellationToken cancellationToken,
            Dictionary<string, string>? extraEnvironment = null, string[]? extraArgs = null)
        {
            _asked.Enqueue(project.Status.Id);
            await PassAsync();
            return await inner.ResumeClaudeProcessAsync(project, cancellationToken, extraEnvironment, extraArgs);
        }

        public Task SendInputAsync(ProjectInfo project, string input) => inner.SendInputAsync(project, input);
        public Task StopProcessAsync(ProjectInfo project, TimeSpan? grace = null) => inner.StopProcessAsync(project, grace);
        public Task SettleAsync(ProjectInfo project) => inner.SettleAsync(project);
        public TimeSpan StopGracePeriod => inner.StopGracePeriod;
        public bool IsProcessRunning(int processId) => inner.IsProcessRunning(processId);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _projectIds)
        {
            // Bounded: a project that cannot be stopped fails its test, not the whole run
            try { await Projects.StopProjectAsync(id).WaitAsync(DefaultTimeout); }
            catch (Exception) { /* best effort: the test may have stopped or broken it already */ }
        }
        await _services.DisposeAsync();
        foreach (var stopped in _stopped) await stopped.DisposeAsync();
        if (_mcp != null) await _mcp.DisposeAsync();
        ServerProcess.DeleteWorkDir(_workDir);
    }
}

/// <summary>A launch held before its process starts: see <see cref="LifecycleHarness.HoldNextLaunch"/>.</summary>
internal sealed class LaunchHold
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the launch has come to the hold.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    internal Task WaitAsync()
    {
        _reached.TrySetResult();
        return _released.Task;
    }
}
