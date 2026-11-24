using System;
using System.IO;
using System.Text.Json;

namespace AIUsageMonitor.Services;

internal sealed class ClaudeLogin
{
    internal const string SignInMessage = "Claude Code에서 다시 로그인해 주세요.";

    public string? AccessToken { get; private init; }
    public DateTimeOffset? AccessExpiresAt { get; private init; }
    DateTimeOffset? RefreshExpiresAt { get; init; }
    bool HasRefreshToken { get; init; }
    bool SessionEnded { get; init; }

    public bool CanRefresh(DateTimeOffset now) => !SessionEnded && HasRefreshToken &&
        (RefreshExpiresAt is null || RefreshExpiresAt > now);

    public bool HasUsableAccess(DateTimeOffset now) => !SessionEnded && !string.IsNullOrWhiteSpace(AccessToken) &&
        (AccessExpiresAt is null || AccessExpiresAt > now);

    public static ClaudeLogin Read()
    {
        try { return Parse(File.ReadAllText(AppPaths.ClaudeCredentials)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new ClaudeLogin(); }
    }

    internal static ClaudeLogin Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
            return new ClaudeLogin();

        return new ClaudeLogin
        {
            AccessToken = ReadString(oauth, "accessToken"),
            AccessExpiresAt = ReadExpiry(oauth, "expiresAt"),
            RefreshExpiresAt = ReadExpiry(oauth, "refreshTokenExpiresAt"),
            HasRefreshToken = !string.IsNullOrWhiteSpace(ReadString(oauth, "refreshToken")),
            SessionEnded = !string.IsNullOrWhiteSpace(ReadString(oauth, "loginEnded")),
        };
    }

    static string? ReadString(JsonElement oauth, string field) =>
        oauth.TryGetProperty(field, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    static DateTimeOffset? ReadExpiry(JsonElement oauth, string field) =>
        oauth.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var ms) && ms is >= 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}
