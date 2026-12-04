using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using CoCern.Contracts;
using CoCern.Contracts.Dashboard;
using CoCern.Core;
using CoCern.Storage;

namespace CoCern.Host.Dashboard;

internal static class DashboardTaskCaptures
{
    private const int MaxImageBytes = 2 * 1024 * 1024;
    private const int MaxRequestBytes = MaxImageBytes * 4 / 3 + 64 * 1024;

    internal static async Task<IResult> HandleAsync(HttpContext context, DashboardSecurity security, RepositoryCatalog repositories,
        IRelayApplication application, [Microsoft.AspNetCore.Mvc.FromServices] SqliteStore store)
    {
        var query = context.Request.Query;
        bool HasId(string key) => query[key].Count == 1 && query[key][0] is { Length: > 0 and <= RelayLimits.MaxIdentifierLength } value && !value.Any(char.IsControl);
        if (!HasId("repositoryId") || !HasId("boardId") || !HasId("taskId")) return Results.BadRequest();
        var repository = repositories.Find(query["repositoryId"][0]!);
        var board = query["boardId"][0]!;
        var task = query["taskId"][0]!;
        var caller = security.Caller(context.User, DateTimeOffset.UtcNow);
        if (repository is null || caller?.MayAccess(repository) != true) return Results.StatusCode(403);
        var writing = HttpMethods.IsPost(context.Request.Method);
        if (writing && (!caller.IsAdministrator || !DashboardSecurity.SameOrigin(context))) return Results.StatusCode(403);
        var ct = context.RequestAborted;
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId = task, section = "brief" });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, ct);
        if (!reply.Ok) return reply.Code == RelayErrorCodes.NotFound ? Results.NotFound() : Results.StatusCode(403);
        context.Response.Headers.CacheControl = "no-store";
        if (writing) return await UploadAsync(context, store, repository, board, task, caller.PrincipalId);
        if (!query.ContainsKey("id")) return Results.Ok(await store.ListCapturesAsync(repository, board, task, ct));
        if (query["id"].Count != 1 || query["id"][0] is not { Length: 64 } id || !id.All(char.IsAsciiHexDigit)) return Results.BadRequest();
        var image = await store.CaptureImageAsync(repository, board, task, id, ct);
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return image is null ? Results.NotFound() : Results.File(image, "image/png");
    }

    private static async Task<IResult> UploadAsync(HttpContext context, SqliteStore store, string repository, string board, string task, string author)
    {
        var ct = context.RequestAborted;
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        if (context.Request.ContentLength > MaxRequestBytes) return Results.StatusCode(413);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxRequestBytes + 1);
        CaptureUpload? capture;
        try
        {
            var length = await context.Request.Body.ReadAtLeastAsync(buffer.AsMemory(0, MaxRequestBytes + 1), MaxRequestBytes + 1, false, ct);
            if (length > MaxRequestBytes) return Results.StatusCode(413);
            capture = JsonSerializer.Deserialize<CaptureUpload>(buffer.AsSpan(0, length), JsonSerializerOptions.Web);
        }
        catch (JsonException) { return Results.BadRequest(); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        if (capture?.Png is not { Length: >= 45 and <= MaxImageBytes } png || capture.Pins is not { Length: >= 1 and <= 16 } pins ||
            !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8)) != 13 || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            !png.AsSpan(png.Length - 8, 4).SequenceEqual("IEND"u8)) return Results.BadRequest();
        var width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        var height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || (long)width * height > 16_777_216 ||
            pins.Any(p => p is null || p.X < 0 || p.Y < 0 || p.Width <= 0 || p.Height <= 0 ||
                (long)p.X + p.Width > width || (long)p.Y + p.Height > height ||
                string.IsNullOrWhiteSpace(p.Note) || p.Note.Length > 512)) return Results.BadRequest();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(png));
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(pins));
        var id = Convert.ToHexStringLower(hash.GetHashAndReset());
        return await store.SaveCaptureAsync(repository, board, task, id, author, capture, ct)
            ? Results.Ok(new { id }) : Results.Conflict(new { error = "This task already has 16 captures." });
    }
}
