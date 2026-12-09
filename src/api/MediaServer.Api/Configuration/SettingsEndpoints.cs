using MediaServer.Api.Hosty;
using MediaServer.Api.Discovery;

namespace MediaServer.Api.Configuration;

/// <summary>Operator-editable application settings under <c>/api/settings</c> (Host identity).</summary>
public sealed record AppSettingsResponse(IReadOnlyList<string> CustomReleaseGroups);

/// <summary>Full replace of the editable settings (the UI sends the whole list back).</summary>
public sealed record UpdateAppSettingsRequest(IReadOnlyList<string>? CustomReleaseGroups);

public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/settings").RequireAuthorization();

        // Any signed-in user may read the configured groups (they only affect name parsing).
        group.MapGet("/", async (AppSettingsService settings, CancellationToken cancellationToken) =>
            Results.Ok(new AppSettingsResponse(await settings.GetCustomReleaseGroupsAsync(cancellationToken))));

        // Mutating the parser configuration is an admin-only management action.
        group.MapPut("/", async (UpdateAppSettingsRequest? request, AppSettingsService settings, CancellationToken cancellationToken) =>
        {
            var saved = await settings.UpdateCustomReleaseGroupsAsync(request?.CustomReleaseGroups, cancellationToken);
            return Results.Ok(new AppSettingsResponse(saved));
        }).RequireAuthorization(AppRoles.AdminPolicy);

        var indexers = group.MapGroup("/indexers").RequireAuthorization(AppRoles.AdminPolicy);
        indexers.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (InvalidJackettSettingsException error) { return Results.Problem(error.Message, statusCode: 400); }
            catch (ContentSourceException error) { return Results.Problem(error.Message, statusCode: 502); }
            catch (CoreSecretsUnavailableException)
            {
                return Results.Problem("The saved Jackett API key is unavailable. Check Hosty or enter the key again.", statusCode: 503);
            }
        });
        indexers.MapGet("/", async (JackettSettingsService settings, CancellationToken ct) =>
            Results.Ok(await settings.ReadAsync(ct)));
        indexers.MapPost("/discover", async (DiscoverJackettRequest request, JackettSettingsService settings, CancellationToken ct) =>
            Results.Ok(await settings.DiscoverAsync(request, ct)));
        indexers.MapPut("/", async (SaveJackettRequest request, JackettSettingsService settings, CancellationToken ct) =>
            Results.Ok(await settings.SaveAsync(request, ct)));
    }
}
