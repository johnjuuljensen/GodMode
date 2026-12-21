using System.Collections.Concurrent;
using System.Text.Json;

namespace GodMode.Server.Services;

/// <summary>Who is logged in to a Claude config dir (issue #623): its <c>oauthAccount</c>'s <c>accountUuid</c>, and the email when it gives one.</summary>
public sealed record AccountLogin(string Id, string? Email);

/// <summary>
/// Who is logged in to each Claude config dir (issue #623): an account is its config dir plus its login, so a limit taken
/// on one login does not hold the next. Read from <c>{config dir}/.claude.json</c>, or <c>~/.claude.json</c> for claude's
/// default dir, <c>~/.claude</c>, when it has none of its own, as claude reads it. Only <c>oauthAccount</c>'s
/// <c>accountUuid</c> and <c>emailAddress</c> are taken; the file is read again only when its write time or length changes.
/// </summary>
public sealed class AccountLogins
{
    /// <summary>The file's read, by the write time and length it had.</summary>
    private sealed record Read(DateTime WriteTime, long Length, AccountLogin? Login);

    private readonly ConcurrentDictionary<string, Read> _reads =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Claude's default config dir, <c>~/.claude</c>, whose login is in <c>~/.claude.json</c>.</summary>
    public static string DefaultConfigDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>
    /// Who is logged in to <paramref name="configDir"/> now; null when nobody is (no file, or no <c>oauthAccount</c>: an
    /// API key, say). A file claude is in the middle of writing keeps the login last read from it.
    /// </summary>
    public AccountLogin? Of(string configDir)
    {
        if (string.IsNullOrEmpty(configDir) || FileOf(configDir) is not { } path) return null;
        try
        {
            var info = new FileInfo(path);
            if (_reads.TryGetValue(path, out var kept) && kept.WriteTime == info.LastWriteTimeUtc && kept.Length == info.Length) return kept.Login;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var login = LoginIn(stream);
            _reads[path] = new Read(info.LastWriteTimeUtc, info.Length, login);
            return login;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return _reads.TryGetValue(path, out var kept) ? kept.Login : null;
        }
    }

    /// <summary>The config dir's <c>.claude.json</c>; for claude's default dir, <c>~/.claude.json</c> when the dir has none. Null when neither is there.</summary>
    private static string? FileOf(string configDir)
    {
        var own = Path.Combine(configDir, ".claude.json");
        if (File.Exists(own)) return own;
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
        return PathsEqual(configDir, DefaultConfigDir) && File.Exists(home) ? home : null;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The login in a <c>.claude.json</c>: its <c>oauthAccount</c>'s <c>accountUuid</c> and <c>emailAddress</c>, nothing else of it.</summary>
    private static AccountLogin? LoginIn(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("oauthAccount", out var account) && account.ValueKind == JsonValueKind.Object
            && StringOf(account, "accountUuid") is { Length: > 0 } id
            ? new AccountLogin(id, StringOf(account, "emailAddress"))
            : null;
    }

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
