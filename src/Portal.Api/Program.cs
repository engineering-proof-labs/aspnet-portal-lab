using Microsoft.EntityFrameworkCore;
using Portal.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions["requestId"] = context.HttpContext.TraceIdentifier;
});
builder.Services.AddOpenApi();
builder.Services.AddDbContext<PortalDb>(options => options.UseSqlite(
    builder.Configuration.GetConnectionString("Portal") ?? "Data Source=portal.db;Foreign Keys=True"));
builder.Services.AddHttpClient<DirectoryClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Directory:BaseUrl"] ?? "http://127.0.0.1:5199/");
    client.Timeout = TimeSpan.FromSeconds(2);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
  .RemoveAllLoggers();

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Request-Id"] = context.TraceIdentifier;
        return Task.CompletedTask;
    });
    await next();
});
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapOpenApi();
app.MapPortal();
app.Run();

public partial class Program;
