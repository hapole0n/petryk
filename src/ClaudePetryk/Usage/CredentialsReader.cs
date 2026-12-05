using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Usage;

/// <summary>Non-secret facts about Claude Code's credentials. Record equality doubles as the "credentials changed" fingerprint.</summary>
public sealed record CredentialsStatus(bool Present, DateTimeOffset? ExpiresAtUtc, string? SubscriptionType)
{
    public static readonly CredentialsStatus Missing = new(false, null, null);

    public bool IsExpired(DateTimeOffset nowUtc) => ExpiresAtUtc <= nowUtc;
}

/// <summary>
/// Read-only access to %USERPROFILE%\.claude\.credentials.json, which only Claude Code writes and refreshes.
/// The access token goes only to the callback of <see cref="UseTokenAsync{T}"/>: it is never stored, logged or returned,
/// and <see cref="ReadStatus"/> checks it without making a string of it.
/// </summary>
public sealed class CredentialsReader(string filePath) : IDisposable
{
    private static readonly SearchValues<byte> B64Token =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~+/="u8);

    private FileSystemWatcher? _watcher;

    public string FilePath { get; } = filePath;

    /// <summary>The file was written, replaced or deleted. Thread-pool thread; one write may raise it several times.</summary>
    public event Action? Changed;

    public CredentialsStatus ReadStatus() => Read(wantToken: false).Status;

    /// <summary>
    /// Reads the file once and calls <paramref name="use"/> with the access token only when there is one and it has not
    /// expired at <paramref name="nowUtc"/>; otherwise Result is default and nothing is sent.
    /// </summary>
    public async Task<(CredentialsStatus Status, T? Result)> UseTokenAsync<T>(DateTimeOffset nowUtc, Func<string, Task<T>> use)
    {
        var (status, token) = Read(wantToken: true);
        return token is null || status.IsExpired(nowUtc) ? (status, default) : (status, await use(token));
    }

    /// <summary>Starts raising <see cref="Changed"/>. Does nothing when ~/.claude is missing (it is never created here).</summary>
    public void StartWatching() => _watcher ??= FileWatch.Start(FilePath, () => Changed?.Invoke());

    public void Dispose() => _watcher?.Dispose();

    private (CredentialsStatus Status, string? Token) Read(bool wantToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(file);
                var oauth = JsonRead.Prop(doc.RootElement, "claudeAiOauth");
                var accessToken = JsonRead.Prop(oauth, "accessToken");
                var present = IsBearerToken(accessToken);
                DateTimeOffset? expires = JsonRead.Number(oauth, "expiresAt") is { } ms and >= 0 and <= 253402300799999
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms)
                    : null;
                return (new CredentialsStatus(present, expires, JsonRead.Str(oauth, "subscriptionType")),
                    present && wantToken ? accessToken.GetString() : null);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return (CredentialsStatus.Missing, null);
            }
            catch (Exception e) when (attempt < 3 && e is IOException or JsonException)
            {
                Thread.Sleep(100); // locked by Claude Code, or caught in the middle of a write
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                Log.Warn($"Cannot read {FilePath}: {e.GetType().Name}"); // not e.Message: it could quote the file
                return (CredentialsStatus.Missing, null);
            }
        }
    }

    // RFC 6750 b64token, checked on the raw JSON bytes (quotes included). Anything else (empty, spaces, escapes, line
    // breaks, non-ASCII) is never put into a header; what passes is plain ASCII, so GetString() cannot fail on it.
    private static bool IsBearerToken(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String)
            return false;
        var raw = JsonMarshal.GetRawUtf8Value(e);
        return raw.Length > 2 && !raw[1..^1].ContainsAnyExcept(B64Token);
    }
}
