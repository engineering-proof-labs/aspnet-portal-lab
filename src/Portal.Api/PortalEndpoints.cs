using Microsoft.EntityFrameworkCore;

namespace Portal.Api;

internal static class PortalEndpoints
{
    public static void MapPortal(this WebApplication app)
    {
        app.MapGet("/apps", (PortalDb db, CancellationToken ct) =>
            db.Catalog.AsNoTracking().OrderBy(item => item.Id).ToListAsync(ct));

        var requests = app.MapGroup("/requests");
        requests.MapPost("/", Create).Produces<RequestView>(201).ProducesProblem(400).ProducesProblem(404);
        requests.MapGet("/", List).Produces<RequestPage>().ProducesProblem(400);
        requests.MapGet("/{id:int}", Get).WithName("GetRequest").Produces<RequestView>().ProducesProblem(404);
        requests.MapPost("/{id:int}/decision", Decide).Produces<RequestView>()
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(422).ProducesProblem(503);
    }

    private static async Task<IResult> Create(CreateRequest input, PortalDb db, CancellationToken ct)
    {
        var requester = input.Requester?.Trim();
        if (input.AppId < 1 || requester is null || requester.Length is < 1 or > 80 ||
            !requester.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return Results.Problem(statusCode: 400, title: "Invalid access request",
                detail: "Use a positive appId and a requester of 1–80 ASCII letters, digits, hyphens or underscores.");
        }

        if (!await db.Catalog.AnyAsync(item => item.Id == input.AppId, ct))
            return Results.Problem(statusCode: 404, title: "Application not found");

        var request = new AccessRequest { AppId = input.AppId, Requester = requester };
        db.Requests.Add(request);
        await db.SaveChangesAsync(ct);
        return Results.CreatedAtRoute("GetRequest", new { id = request.Id }, RequestView.From(request));
    }

    private static async Task<IResult> Get(int id, PortalDb db, CancellationToken ct)
    {
        var request = await db.Requests.AsNoTracking().SingleOrDefaultAsync(request => request.Id == id, ct);
        return request is null
            ? Results.Problem(statusCode: 404, title: "Access request not found")
            : Results.Ok(RequestView.From(request));
    }

    private static async Task<IResult> List(string? status, int? afterId, int? limit, PortalDb db, CancellationToken ct)
    {
        var size = limit ?? 20;
        var filter = ParseStatus(status);
        if (afterId < 1 || size is < 1 or > 50 || (status is not null && filter is null))
            return Results.Problem(statusCode: 400, title: "Invalid list parameters");

        var query = db.Requests.AsNoTracking();
        if (filter is { } state)
            query = query.Where(request => request.Status == state);
        if (afterId is { } cursor)
            query = query.Where(request => request.Id > cursor);

        var rows = await query.OrderBy(request => request.Id).Take(size + 1).ToListAsync(ct);
        return Results.Ok(new RequestPage(rows.Take(size).Select(RequestView.From).ToArray(),
            rows.Count > size ? rows[size - 1].Id : null));
    }

    private static async Task<IResult> Decide(int id, DecideRequest input, PortalDb db,
        DirectoryClient directory, ILogger<DirectoryClient> logger, HttpContext context, CancellationToken ct)
    {
        var status = ParseStatus(input.Status);
        if (status is not (RequestStatus.Approved or RequestStatus.Rejected))
        {
            return Results.Problem(statusCode: 400, title: "Invalid decision",
                detail: "Use approved or rejected.");
        }

        var request = await db.Requests.FindAsync([id], ct);
        if (request is null)
            return Results.Problem(statusCode: 404, title: "Access request not found");

        if (!request.TryDecide(status.Value))
            return DecisionConflict();

        if (status == RequestStatus.Approved)
        {
            try
            {
                if (!await directory.IsListed(request.Requester, ct))
                    return Results.Problem(statusCode: 422, title: "Requester not found in directory");
            }
            catch (Exception error) when (error is HttpRequestException ||
                (error is OperationCanceledException && !ct.IsCancellationRequested))
            {
                var upstream = error as HttpRequestException;
                var cause = upstream?.StatusCode is { } code ? $"HTTP {(int)code}"
                    : upstream?.HttpRequestError.ToString() ?? "Timeout";
                logger.LogWarning("Directory lookup failed ({Cause}) for request {AccessRequestId}, HTTP request {RequestId}",
                    cause, id, context.TraceIdentifier);
                return Results.Problem(statusCode: 503, title: "Directory unavailable");
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return DecisionConflict();
        }

        return Results.Ok(RequestView.From(request));
    }

    private static IResult DecisionConflict() =>
        Results.Problem(statusCode: 409, title: "Access request already decided");

    private static RequestStatus? ParseStatus(string? status) => status switch
    {
        "pending" => RequestStatus.Pending,
        "approved" => RequestStatus.Approved,
        "rejected" => RequestStatus.Rejected,
        _ => null
    };
}

internal sealed record CreateRequest(int AppId, string? Requester);
internal sealed record DecideRequest(string? Status);

internal sealed record RequestView(int Id, int AppId, string Requester, string Status)
{
    public static RequestView From(AccessRequest request) =>
        new(request.Id, request.AppId, request.Requester, request.Status.ToString().ToLowerInvariant());
}

internal sealed record RequestPage(RequestView[] Items, int? NextAfterId);
