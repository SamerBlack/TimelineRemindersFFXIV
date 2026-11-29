using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MitigationTimeline;

// Talks to the FFLogs API (version 2) with the user's own API key.
// Only public logs are read; nothing about the user or their character is sent.
// Every call is asynchronous so the game never waits on the internet.
public sealed class FflogsClient : IDisposable
{
    private const string TokenUrl = "https://www.fflogs.com/oauth/token";
    private const string ApiUrl = "https://www.fflogs.com/api/v2/client";

    private readonly Configuration config;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private string? token;
    private DateTime tokenExpires;
    private string tokenFor = string.Empty;   // which key the token belongs to

    public FflogsClient(Configuration config)
    {
        this.config = config;
    }

    public void Dispose() => http.Dispose();

    public bool HasKey => config.FflogsClientId.Length > 0 && config.FflogsClientSecret.Length > 0;

    // Signs in with the API key (client credentials) and keeps the token until it expires
    private async Task<string> GetTokenAsync()
    {
        if (!HasKey)
            throw new InvalidOperationException("Enter your FFLogs Client ID and Client Secret first.");

        var key = config.FflogsClientId + ":" + config.FflogsClientSecret;
        if (token != null && tokenFor == key && DateTime.UtcNow < tokenExpires)
            return token;

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(key)));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
        });

        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "FFLogs didn't accept the Client ID or Client Secret. Check them and try again."
                : $"FFLogs sign-in failed ({(int)response.StatusCode}).");

        using var json = JsonDocument.Parse(body);
        token = json.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("FFLogs didn't send a sign-in token.");
        var lifetime = json.RootElement.TryGetProperty("expires_in", out var expires) ? expires.GetDouble() : 3600;
        tokenExpires = DateTime.UtcNow.AddSeconds(Math.Max(60, lifetime - 60));
        tokenFor = key;
        return token;
    }

    // Runs a GraphQL query and returns its "data" part. FFLogs server hiccups are retried twice.
    public async Task<JsonElement> QueryAsync(string query, object? variables = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await QueryOnceAsync(query, variables).ConfigureAwait(false);
            }
            catch (FflogsServerException) when (attempt < 3)
            {
                await Task.Delay(1500 * attempt).ConfigureAwait(false);
            }
        }
    }

    // A temporary problem on FFLogs' side (worth trying again)
    public sealed class FflogsServerException(string message) : InvalidOperationException(message);

    private async Task<JsonElement> QueryOnceAsync(string query, object? variables)
    {
        var accessToken = await GetTokenAsync().ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }),
            Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        if ((int)response.StatusCode == 429)
            throw new InvalidOperationException("FFLogs says too many requests this hour. Try again later.");
        if ((int)response.StatusCode >= 500)
            throw new FflogsServerException($"FFLogs had a server problem ({(int)response.StatusCode}).");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"FFLogs request failed ({(int)response.StatusCode}).");

        using var json = JsonDocument.Parse(body);
        if (json.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            var messages = new List<string>();
            foreach (var error in errors.EnumerateArray())
                messages.Add(error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : error.ToString());
            var text = "FFLogs: " + string.Join("; ", messages);
            if (text.Contains("server error", StringComparison.OrdinalIgnoreCase))
                throw new FflogsServerException(text);
            throw new InvalidOperationException(text);
        }

        return json.RootElement.GetProperty("data").Clone();
    }

    // Checks the key works, and reports how much of this hour's allowance is used
    public async Task<string> TestAsync()
    {
        var data = await QueryAsync("{ rateLimitData { limitPerHour pointsSpentThisHour pointsResetIn } }")
            .ConfigureAwait(false);
        var limits = data.GetProperty("rateLimitData");
        var limit = limits.GetProperty("limitPerHour").GetDouble();
        var spent = limits.GetProperty("pointsSpentThisHour").GetDouble();
        return $"Connected. {spent:0} of {limit:0} points used this hour.";
    }
}
