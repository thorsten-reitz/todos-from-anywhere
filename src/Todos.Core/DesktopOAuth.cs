using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace TodosFromAnywhere.Core;

internal static class DesktopOAuth
{
    internal const int Port = 49181;
    internal const string CallbackPath = "/slack/oauth/callback";
    internal const string RedirectUri = "http://localhost:49181" + CallbackPath;
    internal const string Scopes = "lists:read,lists:write";

    internal static async Task<SlackSession> AuthorizeAsync(SlackApi slack, string clientId, CancellationToken cancellationToken,
        Action<Uri>? onBrowserUnavailable = null)
    {
        var request = new PkceRequest(RandomSecret(), RandomSecret());
        Uri authorizeUrl = request.AuthorizeUrl(clientId);
        var callback = new TaskCompletionSource<OAuthCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // The callback contains a short-lived authorization code.
        builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(Port));
        await using var app = builder.Build();
        app.MapGet(CallbackPath, async context =>
        {
            if (!string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = request.ReadCallback(context.Request.Query);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (result is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("This callback does not match the active Slack sign-in.");
                return;
            }

            try
            {
                await context.Response.WriteAsync("Slack sign-in response received. Return to TODOs from anywhere.");
            }
            finally
            {
                callback.TrySetResult(result);
            }
        });

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (IOException)
        {
            throw new SlackPilotException($"Could not listen at {RedirectUri}. Check whether port {Port} on localhost is available.");
        }
        OpenBrowser(authorizeUrl, onBrowserUnavailable);
        OAuthCallback completed;
        try
        {
            completed = await callback.Task.WaitAsync(TimeSpan.FromMinutes(4), cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new SlackPilotException("Slack sign-in did not finish within four minutes.");
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }

        if (completed.Code is null)
            throw new SlackPilotException("Slack authorization was declined or failed in the browser.");
        return await slack.ExchangeCodeAsync(clientId, completed.Code, request.Verifier, cancellationToken);
    }

    private static string RandomSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static void OpenBrowser(Uri url, Action<Uri>? onBrowserUnavailable)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            if (process is not null)
            {
                Console.WriteLine("Complete Slack authorization in your browser.");
                return;
            }
        }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }

        if (onBrowserUnavailable is not null)
            onBrowserUnavailable(url);
        else
            Console.WriteLine($"Open this Slack authorization URL in your browser: {url}");
    }
}

internal sealed record PkceRequest(string Verifier, string State)
{
    internal Uri AuthorizeUrl(string clientId)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = clientId,
            ["scope"] = "",
            ["user_scope"] = DesktopOAuth.Scopes,
            ["redirect_uri"] = DesktopOAuth.RedirectUri,
            ["state"] = State,
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
            ["code_challenge_method"] = "S256"
        };
        return new Uri(QueryHelpers.AddQueryString("https://slack.com/oauth/v2/authorize", parameters));
    }

    internal OAuthCallback? ReadCallback(IQueryCollection query)
    {
        string? returnedState = SingleValue(query, "state");
        if (returnedState is null || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(returnedState), Encoding.UTF8.GetBytes(State)))
            return null;

        string? code = SingleValue(query, "code");
        string? error = SingleValue(query, "error");
        if ((query.ContainsKey("code") && code is null) || (query.ContainsKey("error") && error is null))
            return null;
        return (code is null) != (error is null) ? new OAuthCallback(code) : null;
    }

    private static string? SingleValue(IQueryCollection query, string key) =>
        query.TryGetValue(key, out StringValues values) && values.Count == 1 && !string.IsNullOrWhiteSpace(values[0])
            ? values[0] : null;
}

internal sealed record OAuthCallback(string? Code);
