using System.Security.Claims;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Hosty;
using Microsoft.AspNetCore.Mvc;

namespace MediaServer.Api.Native.Playback;

public sealed record ViewingQuestion(
    Guid ItemId, Guid MediaSourceId, long PositionTicks, string Question,
    Guid? SubtitleStreamId = null, string? PreviousQuestion = null, string? PreviousAnswer = null);

public sealed record ViewingAnswer(string Answer, IReadOnlyList<string> Sources);

internal static class ViewingAssistantEndpoints
{
    internal const string RatePolicy = "viewing-assistant";

    internal static void MapViewingAssistant(this RouteGroupBuilder group)
    {
        // WebSocket frames have their own protocol outside the generated REST client.
        group.MapMethods("/playback/live", ["GET", "CONNECT"], ViewingVoice.ConnectAsync)
            .ExcludeFromDescription().RequireAuthorization().RequireRateLimiting(RatePolicy);
        group.MapPost("/playback/ask", AskAsync)
            .WithName("askAboutPlayback")
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024))
            .RequireAuthorization().RequireRateLimiting(RatePolicy)
            .Produces<ViewingAnswer>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    internal static async Task<IResult> AskAsync(
        ViewingQuestion body, ClaimsPrincipal principal, MediaServerDbContext database,
        MediaServerSettings settings, ViewingContextReader reader, ViewingAssistantClient client,
        CancellationToken cancellationToken)
    {
        if (await principal.ResolveAppUserIdAsync(database, cancellationToken) is not { } viewer)
            return Results.Unauthorized();
        if (!settings.ViewingAssistantEnabled)
            return Results.NotFound();
        if (body.PositionTicks < 0 || string.IsNullOrWhiteSpace(body.Question) || body.Question.Length > 500 ||
            body.PreviousQuestion?.Length > 500 || body.PreviousAnswer?.Length > 1000)
            return Results.BadRequest();

        var context = await reader.ReadAsync(viewer, body, cancellationToken);
        if (context is null) return Results.NotFound();
        if (context.Sources.Count == 0) return Results.UnprocessableEntity();

        try
        {
            var answer = await client.AnswerAsync(body, context, cancellationToken);
            return answer is null ? Results.UnprocessableEntity() : Results.Ok(answer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or IOException)
        {
            // Neither provider error bodies nor the question belong in a playback diagnostic.
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
