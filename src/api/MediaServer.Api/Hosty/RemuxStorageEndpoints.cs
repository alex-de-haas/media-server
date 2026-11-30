using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HostySdk.App;
using MediaServer.Api.Remux;
using Microsoft.Data.Sqlite;

namespace MediaServer.Api.Hosty;

internal static class RemuxStorageEndpoints
{
    internal const string Path = "/api/storage/v1";
    private const string Kind = "storage-maintenance";
    private const int MaximumBodyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void MapRemuxStorageEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup(Path).ExcludeFromDescription();
        group.MapPost("/preview", PreviewAsync);
        group.MapPost("/apply", ApplyAsync);
    }

    private static Task<IResult> PreviewAsync(HttpContext context, IHttpClientFactory clients, HostyOptions hosty,
        RemuxStorageMaintenance owner, CancellationToken ct) => ExecuteAsync("preview", context, clients, hosty, owner, ct);

    private static Task<IResult> ApplyAsync(HttpContext context, IHttpClientFactory clients, HostyOptions hosty,
        RemuxStorageMaintenance owner, CancellationToken ct) => ExecuteAsync("apply", context, clients, hosty, owner, ct);

    private static async Task<IResult> ExecuteAsync(string operation, HttpContext context, IHttpClientFactory clients,
        HostyOptions hosty, RemuxStorageMaintenance owner, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var request = context.Request;
            if (!hosty.IsCoreManaged || !AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var auth) ||
                !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                auth.Parameter is not { Length: > 17 and <= 8192 } token || !token.StartsWith("hosty_provider.2.", StringComparison.Ordinal)
                || request.Headers.ContainsKey("Cookie") || request.QueryString.HasValue)
                return Error("token_invalid", "An exact Core-mediated storage credential is required.", 401);

            if (request.ContentLength > MaximumBodyBytes) return Error("budget_exceeded", "Storage requests are limited to 16 KiB.", 413);
            var bytes = await ReadBoundedAsync(request.Body, MaximumBodyBytes, ct);
            var input = JsonSerializer.Deserialize<RemuxStorageInput>(bytes, Json);
            if (input is null || !RemuxStorageMaintenance.IsGroupMode(input.GroupId, input.Mode))
                return Error("storage_group_protected", "Choose an available media cleanup group and mode.", 409);
            if (string.IsNullOrEmpty(hosty.InstallationId) || input.InstallationId != hosty.InstallationId)
                return Error("storage_installation_changed", "The installed application changed. Preview again.", 409);

            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            async Task<RemuxStorageActor> AuthorizeAsync(CancellationToken cancellation)
            {
                // HostySdk.App 0.20 supports the v2 protocol, but its kind allowlist predates
                // storage-maintenance. Use the same exact-byte protocol over the registered Core client.
                var client = clients.CreateClient(CoreIdentityValidator.HttpClientName);
                using var authorization = new HttpRequestMessage(HttpMethod.Post,
                    $"/api/internal/apps/{Uri.EscapeDataString(hosty.AppId)}/provider/introspect-v2");
                authorization.Headers.Authorization = new("Bearer", hosty.ServiceToken);
                authorization.Content = JsonContent.Create(new
                {
                    token, kind = Kind, key = "default", operation, method = "POST", path = "/" + operation, bodyHash = digest,
                });
                using var response = await client.SendAsync(authorization, HttpCompletionOption.ResponseHeadersRead, cancellation);
                if (!response.IsSuccessStatusCode)
                    throw (int)response.StatusCode is 401 or 403 or 404 or 409
                        ? new RemuxStorageException("permission_denied", "Core could not confirm the current storage authority.", 403)
                        : new RemuxStorageException("storage_owner_unavailable", "Core storage authority is temporarily unavailable.", 503);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
                var invocation = JsonSerializer.Deserialize<HostyMediatedProviderInvocation>(
                    await ReadBoundedAsync(stream, 32 * 1024, cancellation), Json);
                if (invocation is not { Version: 2, Kind: Kind, Key: "default", HostRole: "host.admin" }
                    || invocation.Operation != operation || string.IsNullOrWhiteSpace(invocation.UserId)
                    || string.IsNullOrWhiteSpace(invocation.PrincipalId)
                    || invocation.ResourceIds is not [var group, var mode, { Length: > 0 }]
                    || group != input.GroupId || mode != input.Mode)
                    throw new RemuxStorageException("permission_denied", "An administrator must review this exact media storage group.", 403);
                return new(invocation.UserId, invocation.PrincipalId);
            }

            var actor = await AuthorizeAsync(ct);
            if (operation == "preview") return Results.Json(await owner.PreviewAsync(input, actor, ct));
            return Results.Json(await owner.ApplyAsync(input, actor, async cancellation =>
            {
                if (await AuthorizeAsync(cancellation) != actor)
                    throw new RemuxStorageException("permission_denied", "The original storage authority changed.", 403);
            }, ct));
        }
        catch (RemuxStorageException error) { return Error(error.Code, error.Message, error.Status); }
        catch (JsonException) { return Error("storage_request_invalid", "The cleanup request or response was invalid.", 400); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or SqliteException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Error("storage_owner_unavailable", "The media storage operation could not finish. Retry with the same request ID.", 503);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream source, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await source.ReadAsync(buffer, ct);
            if (count == 0) return output.ToArray();
            if (output.Length + count > limit)
                throw new RemuxStorageException("budget_exceeded", "The storage request or response exceeds its byte limit.", 413);
            output.Write(buffer, 0, count);
        }
    }

    private static IResult Error(string code, string message, int status)
        => Results.Json(new { error = new { code, message } }, statusCode: status);
}
