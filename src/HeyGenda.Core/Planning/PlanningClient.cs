using System.Text.Json.Nodes;
using HeyGenda.Core.Cloud;

namespace HeyGenda.Core.Planning;

/// <summary>A planning failure with the server's code and, for some codes, the extra fields of the error envelope.</summary>
public sealed class PlanningException(string code, string message, string? question = null, string? resetsAt = null, TimeSpan? retryAfter = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Question { get; } = question;
    public string? ResetsAt { get; } = resetsAt;
    /// <summary>When to try again: the Retry-After header, else the envelope's retry_after_seconds (429/503 answers).</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>The planning view of a failed API call: the code, the envelope's extra fields and Retry-After.</summary>
    public static PlanningException From(CloudApiException e)
    {
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var seconds = e.Error?["retry_after_seconds"] is JsonValue r && r.TryGetValue<int>(out var n) && n >= 0 ? TimeSpan.FromSeconds(n) : (TimeSpan?)null;
        return new PlanningException(e.Code, e.Message, S(e.Error?["question"]), S(e.Error?["resets_at"]), e.RetryAfter ?? seconds);
    }
}

/// <summary>
/// Plan for me over the cloud API: needs a signed-in account. The space is the synced one, or the personal space when
/// Cloud Sync is off. Only the user's typed request and the shown plan are sent.
/// </summary>
public sealed class PlanningClient(CloudAccount account, CloudSyncEngine? sync)
{
    public Task<bool> IsSignedInAsync(CancellationToken ct) => account.IsSignedInAsync(ct);

    private async Task<string> TenantAsync(CancellationToken ct) =>
        (sync is null ? null : await sync.TenantAsync(ct).ConfigureAwait(false)) ?? (await account.PersonalSpaceAsync(ct).ConfigureAwait(false)).Id;

    public Task<JsonObject> GenerateAsync(JsonObject body, CancellationToken ct) => Guarded(async () =>
        (JsonObject)(await account.Api.CallAsync(HttpMethod.Post, "/v1/planning/generate", body, await TenantAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false))["plan"]!);

    /// <summary>GET /v1/planning/quota: whether the space's plan includes Plan for me (quota.entitled).</summary>
    public Task<JsonObject> QuotaAsync(CancellationToken ct) => Guarded(async () =>
        await account.Api.CallAsync(HttpMethod.Get, "/v1/planning/quota", null, await TenantAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false));

    public Task<JsonObject> UsageAsync(CancellationToken ct) => Guarded(async () =>
        await account.Api.CallAsync(HttpMethod.Get, "/v1/planning/usage", null, await TenantAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false));

    private static async Task<T> Guarded<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (CloudApiException e)
        {
            throw PlanningException.From(e);
        }
    }
}
