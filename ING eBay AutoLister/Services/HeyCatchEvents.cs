using System.Net.Http.Json;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Server-side business events for HeyCatch, over plain HTTP because this backend is not Node
/// (https://heycatch.ai/agents.md, "Backend not on Node"). Registered only in the hosted build,
/// so tests and the desktop app never send anything. A failed send never fails the request.
/// </summary>
public sealed class HeyCatchEvents(ILogger<HeyCatchEvents> log)
{
    private const string ProjectKey = "hck_pk_rAb4YfNcriywNZ_M1Op0QXH3KQ2EcNNR";
    // HeyCatch's public ingest token, as published in their install guide. Not a secret.
    private const string IngestToken = "phc_oiDt6uXiBiEA2aT43SMzMAFE9D4gMVkRP3BtvYRsmHqe";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public async Task TrackAsync(string eventName, string userId, string? sessionId)
    {
        try
        {
            var properties = new Dictionary<string, object>
            {
                ["heycatch_project_key"]        = ProjectKey,
                ["$groups"]                     = new { project = ProjectKey },
                ["$lib"]                        = "heycatch-python", // HeyCatch's marker for "a server sent this"
                ["heycatch_custom_user_event"]  = true,
            };
            if (!string.IsNullOrWhiteSpace(sessionId)) properties["$session_id"] = sessionId;

            using var response = await Http.PostAsJsonAsync("https://in.heycatch.ai/capture/", new
            {
                api_key     = IngestToken,
                @event      = eventName,
                distinct_id = userId,
                timestamp   = DateTime.UtcNow.ToString("o"),
                properties,
            });
            if (!response.IsSuccessStatusCode)
                log.LogWarning("HeyCatch refused {Event}: {Status}", eventName, (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            log.LogWarning("HeyCatch send of {Event} failed: {Message}", eventName, ex.Message);
        }
    }
}
