using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace MatAi.Web.Api;

/// <summary>
/// The files of the chat. <c>POST /chat/api/files</c> (multipart, one or several files, with the anti-forgery header of the page) keeps them until a question names
/// them: <c>{"files":[…],"refused":[{"name","reason"}]}</c>; <c>POST /chat/api/files/delete {"id"}</c> takes one back that was not sent. <c>GET /chat/files/{id}</c> is
/// the download, <c>/view</c> shows a picture in the browser (any other file is a download there too) and <c>/thumb</c> its small one: only for the person whose file
/// it is, and for an administrator the files of an automation's run. A file never runs in MatAi's origin: SVG and HTML are downloads, every answer is sandboxed
/// (<see cref="SecurityHeadersMiddleware"/>).
/// </summary>
public static class ChatFileEndpoints
{
    /// <summary>The largest upload: every file of a question at its cap, and the lines between them.</summary>
    private const long MaxRequestBytes = (ChatFileService.MaxPerMessage * ChatFileService.MaxFileBytes) + (1024 * 1024);

    public sealed record FileBody(long Id);

    public static void MapChatFileUpload(this RouteGroupBuilder api)
    {
        api.MapPost("/files", UploadAsync).RequireRateLimiting(RateLimits.Upload).WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        api.MapPost("/files/delete", async (HttpContext http, ChatFileService files, CancellationToken ct) =>
        {
            FileBody? body;
            try
            {
                body = await http.Request.ReadFromJsonAsync<FileBody>(ct);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                body = null;
            }

            return body is not null && await files.DeleteUnsentAsync(http.User.GetUserId()!.Value, body.Id, ct) ? Results.NoContent() : Results.NotFound();
        });
    }

    public static void MapChatFiles(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/chat/files/{id:long}").RequireAuthorization();
        files.MapGet(string.Empty, async (long id, HttpContext http, ChatFileService store, CancellationToken ct) => await FindAsync(http, store, id, ct) is { } file ? Send(http, store, file, inline: false) : Results.NotFound());
        files.MapGet("/view", async (long id, HttpContext http, ChatFileService store, CancellationToken ct) => await FindAsync(http, store, id, ct) is { } file
            ? Send(http, store, file, inline: file.Kind == ChatFileKind.Image && FileTypes.IsRaster(file.MediaType))
            : Results.NotFound());
        files.MapGet("/thumb", async (long id, HttpContext http, ChatFileService store, CancellationToken ct) =>
        {
            if (await FindAsync(http, store, id, ct) is not { } file || store.OpenThumb(file) is not { } thumb)
            {
                return Results.NotFound();
            }

            Cache(http);
            return Results.Stream(thumb.Stream, thumb.MediaType);
        });
    }

    /// <summary>Reads the parts as they come (nothing is buffered by the framework); each file is kept or refused on its own.</summary>
    private static async Task<IResult> UploadAsync(HttpContext http, ChatFileService files, Core.Configuration.SystemConfigService config, CancellationToken ct)
    {
        if (!(await config.GetAsync(ct)).ChatEnabled)
        {
            return Problem("The chat is switched off.");
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 100 } boundary)
        {
            return Problem("Send the files as a form.");
        }

        var userId = http.User.GetUserId()!.Value;
        var kept = new JsonArray();
        var refused = new JsonArray();
        var reader = new MultipartReader(boundary, http.Request.Body);
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (section.AsFileSection() is not { } part || part.FileStream is null)
                {
                    continue;
                }

                var name = part.FileName;
                if (kept.Count + refused.Count >= ChatFileService.MaxPerMessage)
                {
                    refused.Add(Refused(name, $"Attach at most {ChatFileService.MaxPerMessage} files at once."));
                    continue;
                }

                var (file, error) = await files.SaveAsync(userId, name, part.FileStream, new FileOrigin(ChatFileSource.Upload, Hint: section.ContentType), ct);
                if (file is null)
                {
                    refused.Add(Refused(name, error ?? "The file could not be stored."));
                }
                else
                {
                    kept.Add(ChatFileService.Describe(file));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or BadHttpRequestException && !ct.IsCancellationRequested)
        {
            if (kept.Count + refused.Count == 0)
            {
                return ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
                    ? Results.Json(new { error = "The upload is too large." }, statusCode: StatusCodes.Status413PayloadTooLarge)
                    : Problem("The upload broke off. Try it again.");
            }

            refused.Add(Refused(string.Empty, "The upload broke off. Try it again."));
        }

        return kept.Count + refused.Count == 0 ? Problem("There is no file in the form.") : Results.Json(new JsonObject { ["files"] = kept, ["refused"] = refused });
    }

    private static Task<ChatFile?> FindAsync(HttpContext http, ChatFileService files, long id, CancellationToken ct)
        => files.GetAsync(http.User.GetUserId()!.Value, id, http.User.IsAdmin(), ct);

    private static IResult Send(HttpContext http, ChatFileService files, ChatFile file, bool inline)
    {
        if (files.Open(file) is not { } stream)
        {
            return Results.NotFound();
        }

        Cache(http);
        if (inline)
        {
            var name = new ContentDispositionHeaderValue("inline");
            name.SetHttpFileName(file.Name);
            http.Response.Headers.ContentDisposition = name.ToString();
            return Results.Stream(stream, file.MediaType, enableRangeProcessing: true);
        }

        // What a browser could run is only bytes to it.
        var active = file.MediaType is "text/html" or "image/svg+xml" or "application/xml" or "text/javascript";
        return Results.Stream(stream, active ? "application/octet-stream" : file.MediaType, file.Name, enableRangeProcessing: true);
    }

    /// <summary>A file never changes; only the person's own browser may keep it.</summary>
    private static void Cache(HttpContext http) => http.Response.Headers.CacheControl = "private, max-age=3600";

    private static JsonObject Refused(string name, string reason) => new() { ["name"] = FileTypes.CleanName(name), ["reason"] = reason };

    private static IResult Problem(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);
}
