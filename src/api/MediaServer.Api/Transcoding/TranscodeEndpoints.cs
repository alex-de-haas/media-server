using MediaServer.Api.Hosty;
using MediaServer.Api.Probe;

namespace MediaServer.Api.Transcoding;

/// <summary>Internal transcode endpoints under <c>/api/transcode</c>, behind Host identity.</summary>
public static class TranscodeEndpoints
{
    public static void MapTranscodeEndpoints(this IEndpointRouteBuilder routes)
    {
        // Transcoding is an admin operation (re-encodes library files, consumes host resources, exposes
        // input/output paths), so the whole surface is admin-only — matching the UI gating.
        var group = routes.MapGroup("/api/transcode").RequireAuthorization(AppRoles.AdminPolicy);

        // Whether the engine dependency is attached at all. The Media tab itself stays available without it
        // — it lists a title's versions and picks which one plays, neither of which needs an engine — but
        // the conversion controls have nothing to talk to, so the UI hides them rather than offering an
        // action that can only fail.
        //
        // The tooling rides along: the Dolby Vision conversion is offered only when the engine carries the
        // tools for it, and an engine without them refuses the job rather than copying silently.
        group.MapGet("/availability", async (ITranscodeEngine engine, CancellationToken cancellationToken) =>
        {
            var available = engine is not DisabledTranscodeEngine;
            var tooling = available ? await engine.GetToolingAsync(cancellationToken) : TranscodeTooling.None;
            return Results.Ok(new
            {
                available,
                dolbyVisionConversion = tooling.DolbyVisionConversion,
                videoPartJoining = tooling.VideoPartJoining,
                blurayImport = tooling.BlurayImport,
                explicitVideoSelection = tooling.ExplicitVideoSelection,
                encoderQualityOptions = tooling.EncoderQualityOptions,
            });
        });

        // Every language tag a track edit may carry — the canonical forms plus the spellings that fold onto
        // them, because a client validating against the canonical set alone would refuse values this service
        // accepts. Served rather than duplicated in the web bundle: the two copies would drift, and the half
        // that drifts is the one that lets an operator submit a value this service then refuses — after they
        // have filled in the whole dialog.
        group.MapGet("/destinations", (TranscodeService service) => Results.Ok(service.OutputDestinations));
        group.MapGet("/{id:guid}/output", async (Guid id, TranscodeService service, CancellationToken ct) =>
        {
            try
            {
                var path = await service.ExportFileAsync(id, ct);
                return path is null ? Results.NotFound() :
                    Results.File(path, "video/x-matroska", Path.GetFileName(path), enableRangeProcessing: true);
            }
            catch (TranscodeRequestException exception) { return Results.Problem(exception.Message, statusCode: 409); }
        });

        group.MapPost("/{id:guid}/download", async (Guid id, TranscodeService service, ExportDownloadTokens tokens, CancellationToken ct) =>
        {
            var path = await service.ExportFileAsync(id, ct);
            return path is null ? Results.NotFound() : Results.Ok(new { token = tokens.Mint(id) });
        });
        group.MapMethods("/{id:guid}/download", ["GET", "HEAD"], async (
            Guid id, string? token, HttpContext context, ExportDownloadTokens tokens, TranscodeService service, CancellationToken ct) =>
        {
            if (!tokens.Validate(token, id, context.Request.Method)) return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            var path = await service.ExportFileAsync(id, ct);
            return path is null ? Results.NotFound() : Results.File(path, "video/x-matroska", Path.GetFileName(path), enableRangeProcessing: true);
        }).AllowAnonymous();

        group.MapGet("/languages", () => Results.Ok(LanguageTags.Accepted));

        group.MapGet("/", async (TranscodeService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.ListAsync(cancellationToken)));

        group.MapPost("/", async (CreateTranscodeRequest request, TranscodeService service, CancellationToken cancellationToken) =>
        {
            try
            {
                var job = await service.CreateAsync(request, cancellationToken);
                return Results.Created($"/api/transcode/{job.Id}", job);
            }
            catch (TranscodeVersionNameException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest,
                    extensions: new Dictionary<string, object?> { ["error"] = "invalid_version_name" });
            }
            catch (TranscodeConflictException exception)
            {
                // Concurrent state (the title is mid-move), not a bad request — 409 like the move-locking surface.
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (TranscodeRequestException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        // Writing a version's own tracks out as files beside it — the inverse of the merge the endpoint above
        // composes. Its own route rather than a mode of that one: it shares no field with a conversion, and
        // folding two disjoint request shapes into one body would make every field on both conditionally
        // valid.
        group.MapGet("/bluray/{sourceId:guid}", async (Guid sourceId, string? playlistId, VideoPartJoinService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.InspectBlurayAsync(sourceId, playlistId, ct)); }
            catch (TranscodeRequestException ex) { return Results.Problem(ex.Message, statusCode: 400); }
        });
        group.MapPost("/bluray", async (CreateBlurayRequest request, VideoPartJoinService service, CancellationToken ct) =>
        {
            try { var job = await service.CreateBlurayAsync(request, ct); return Results.Created($"/api/transcode/{job.Id}", job); }
            catch (Library.LibraryFileBusyException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (TranscodeConflictException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (TranscodeRequestException ex) { return Results.Problem(ex.Message, statusCode: 400); }
        });

        group.MapPost("/join", async (CreateJoinRequest request, VideoPartJoinService service, CancellationToken ct) =>
        {
            try
            {
                var job = await service.CreateAsync(request, ct);
                return Results.Created($"/api/transcode/{job.Id}", job);
            }
            catch (TranscodeConflictException exception) { return Results.Problem(exception.Message, statusCode: 409); }
            catch (TranscodeRequestException exception) { return Results.Problem(exception.Message, statusCode: 400); }
        });

        group.MapPost("/extract", async (CreateExtractionRequest request, TrackExtractionService service, CancellationToken cancellationToken) =>
        {
            try
            {
                var job = await service.CreateAsync(request, cancellationToken);
                return Results.Created($"/api/transcode/{job.Id}", job);
            }
            catch (TranscodeConflictException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (TranscodeRequestException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        group.MapPost("/{id:guid}/cancel", async (Guid id, TranscodeService service, CancellationToken cancellationToken) =>
        {
            try { return await service.CancelAsync(id, cancellationToken) ? Results.NoContent() : Results.NotFound(); }
            catch (Library.LibraryFileBusyException exception) { return Results.Problem(exception.Message, statusCode: 409); }
        });

        group.MapDelete("/{id:guid}", async (Guid id, bool? deleteOutput, TranscodeService service, CancellationToken cancellationToken) =>
        {
            try { return await service.RemoveAsync(id, deleteOutput ?? false, cancellationToken) ? Results.NoContent() : Results.NotFound(); }
            catch (Library.LibraryFileBusyException exception) { return Results.Problem(exception.Message, statusCode: 409); }
            catch (TranscodeRequestException exception) { return Results.Problem(exception.Message, statusCode: 409); }
        });
    }
}
