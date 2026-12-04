using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TodosFromAnywhere.Core;

internal sealed class SlackApi(HttpClient http)
{
    private static readonly Uri BaseUri = new("https://slack.com/api/");

    internal async Task<SlackSession> ExchangeCodeAsync(string clientId, string code, string verifier, CancellationToken ct)
    {
        JsonElement response = await PostAsync("oauth.v2.access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = DesktopOAuth.RedirectUri
        }), null, ct);

        JsonElement user = response.Object("authed_user");
        JsonElement team = response.Object("team");
        string scope = user.Required("scope");
        var granted = scope.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (!granted.IsSupersetOf(DesktopOAuth.Scopes.Split(',')))
            throw new SlackPilotException("The Slack user token needs lists:read and lists:write. Check the manifest and authorize again.");

        return new SlackSession(user.Required("access_token"), user.Required("id"),
            team.Required("id"), team.Required("name"), user.String("refresh_token"), Expiration(user));
    }

    internal async Task<SlackSession> RefreshAsync(string clientId, SlackSession session, CancellationToken ct)
    {
        if (session.RefreshToken is null)
            throw new SlackPilotException("Reconnect Slack in Settings to resume sync.", "token_expired");

        var response = await PostAsync("oauth.v2.access", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = session.RefreshToken
        }), null, ct);

        if ((response.String("authed_user") ?? response.Property("authed_user").String("id")) is string userId &&
            userId != session.UserId)
            throw new SlackPilotException("Slack refreshed a different account. Reconnect Slack in Settings.", "invalid_auth");

        return session with
        {
            AccessToken = response.Required("access_token"),
            RefreshToken = response.Required("refresh_token"),
            ExpiresAt = Expiration(response)
        };
    }

    private static DateTimeOffset? Expiration(JsonElement token) =>
        token.Property("expires_in") is { ValueKind: JsonValueKind.Number } seconds &&
        seconds.TryGetInt32(out int lifetime) && lifetime > 0
            ? DateTimeOffset.UtcNow.AddSeconds(lifetime)
            : null;

    internal async Task<SlackSession> IdentifyAsync(SlackSession session, CancellationToken ct)
    {
        var identity = await ListMethodAsync("auth.test", new { }, session, ct);
        if (identity.Required("user_id") != session.UserId || identity.Required("team_id") != session.WorkspaceId)
            throw new SlackPilotException("Slack returned a different account or workspace.", "invalid_auth");
        return session with { UserName = identity.String("user") };
    }

    internal Task<JsonElement> ListMethodAsync(string method, object body, SlackSession session, CancellationToken ct) =>
        PostAsync(method, JsonContent.Create(body), session.AccessToken, ct);

    private async Task<JsonElement> PostAsync(string method, HttpContent content, string? accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, method)) { Content = content };
        if (accessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new SlackPilotException($"{method} returned HTTP {(int)response.StatusCode}.",
                response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ? "ratelimited" : null,
                response.Headers.RetryAfter?.Delta);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var parsed = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        JsonElement root = parsed.RootElement;
        if (root.Property("ok").ValueKind != JsonValueKind.True)
        {
            string code = root.String("error") ?? "";
            string safeCode = Regex.IsMatch(code, @"\A[a-z][a-z0-9_]{0,79}\z") ? code : "unknown_error";
            string message = $"{method} failed ({safeCode}).";
            if (accessToken is not null && (safeCode is "invalid_arguments" or "invalid_schema"))
            {
                var details = root.Property("response_metadata").Array("messages")
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!)
                    .Where(value => value.StartsWith("[ERROR]", StringComparison.Ordinal))
                    .Take(6)
                    .Select(value => RedactValidationMessage(value, accessToken))
                    .ToArray();
                if (details.Length > 0)
                    message += Environment.NewLine + string.Join(Environment.NewLine, details);
            }
            throw new SlackPilotException(message, safeCode, response.Headers.RetryAfter?.Delta);
        }

        return root.Clone();
    }

    private static string RedactValidationMessage(string message, string accessToken)
    {
        string redacted = Regex.Replace(message.Replace(accessToken, "[redacted]", StringComparison.Ordinal),
            @"\bxox[a-z0-9]*(?:[.-][A-Za-z0-9]+)+", "[redacted]", RegexOptions.IgnoreCase);
        string singleLine = string.Concat(redacted.Select(c => char.IsControl(c) ? ' ' : c));
        return singleLine[..Math.Min(singleLine.Length, 320)];
    }
}

internal sealed record SlackSession(string AccessToken, string UserId, string WorkspaceId, string WorkspaceName,
    string? RefreshToken = null, DateTimeOffset? ExpiresAt = null, string? UserName = null);

internal sealed class SlackPilotException(string message, string? code = null, TimeSpan? retryAfter = null) : Exception(message)
{
    internal string? Code { get; } = code;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

internal static class SlackJson
{
    internal static JsonElement Property(this JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;

    internal static JsonElement Object(this JsonElement node, string name)
    {
        var value = node.Property(name);
        return value.ValueKind == JsonValueKind.Object ? value : throw new SlackPilotException($"Slack response is missing {name}.");
    }

    internal static string? String(this JsonElement node, string name)
    {
        var value = node.Property(name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static string Required(this JsonElement node, string name) =>
        node.String(name) is { Length: > 0 } value ? value : throw new SlackPilotException($"Slack response is missing {name}.");

    internal static IEnumerable<JsonElement> Array(this JsonElement node, string name)
    {
        var value = node.Property(name);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }
}
