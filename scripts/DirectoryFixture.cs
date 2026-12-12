#:sdk Microsoft.NET.Sdk.Web
var builder = WebApplication.CreateBuilder(args);
var failureFile = builder.Configuration["failure-file"]
    ?? throw new ArgumentException("Supply --failure-file.");
var app = builder.Build();
app.MapGet("/people/{requester}", (string requester) =>
{
    if (File.Exists(failureFile))
        return Results.StatusCode(503);

    return requester == "alex" ? Results.NoContent() : Results.NotFound();
});
app.Run();
