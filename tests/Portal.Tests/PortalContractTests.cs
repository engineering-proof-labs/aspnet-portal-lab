using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Portal.Api;

namespace Portal.Tests;

public sealed class PortalContractTests : IAsyncLifetime
{
    private readonly string database = Path.Combine(Path.GetTempPath(), $"portal-{Guid.NewGuid():N}.db");
    private PortalHost host = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        host = new PortalHost(database);
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PortalDb>().Database.MigrateAsync();
        client = host.CreateClient();
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await host.DisposeAsync();
        File.Delete(database);
    }

    [Fact]
    public async Task MigratedCatalogAndOpenApiAreServed()
    {
        var apps = await client.GetFromJsonAsync<JsonArray>("/apps");
        Assert.Equal(2, apps!.Count);
        Assert.Equal("Finance Console", apps[0]!["name"]!.GetValue<string>());
        var spec = await client.GetFromJsonAsync<JsonObject>("/openapi/v1.json");
        Assert.NotNull(spec!["paths"]!["/requests/{id}/decision"]!["post"]!["responses"]!["503"]);
    }

    [Fact]
    public async Task ReadAndPageRequestsByStatusWithoutRepeatingRows()
    {
        var first = await Create();
        var second = await Create();
        var third = await Create();
        using var rejected = await Decide(second, "rejected");
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal("rejected", await Status(second));

        var page = (await client.GetFromJsonAsync<JsonObject>("/requests?status=pending&limit=1"))!;
        Assert.Equal(first, Assert.Single(page["items"]!.AsArray())!["id"]!.GetValue<int>());
        Assert.Equal(first, page["nextAfterId"]!.GetValue<int>());
        var next = (await client.GetFromJsonAsync<JsonObject>($"/requests?status=pending&limit=1&afterId={first}"))!;
        Assert.Equal(third, Assert.Single(next["items"]!.AsArray())!["id"]!.GetValue<int>());
        Assert.Null(next["nextAfterId"]);

        using var conflict = await Decide(second, "approved");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("rejected", await Status(second));
    }

    [Fact]
    public async Task InvalidInputAndMissingRecordsReturnStructuredErrors()
    {
        using var invalid = await client.PostAsJsonAsync("/requests", new { appId = 1, requester = " " });
        using var unknownApp = await client.PostAsJsonAsync("/requests", new { appId = 999, requester = "alex" });
        using var absent = await client.GetAsync("/requests/999");
        using var invalidPage = await client.GetAsync("/requests?limit=51");
        using var invalidType = await client.GetAsync("/requests?limit=NaN");
        using var invalidDecision = await Decide(await Create(), "pending");
        foreach (var (response, expected) in new[]
        {
            (invalid, 400), (unknownApp, 404), (absent, 404), (invalidPage, 400), (invalidType, 400),
            (invalidDecision, 400)
        })
        {
            Assert.Equal(expected, (int)response.StatusCode);
            var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(expected, problem["status"]!.GetValue<int>());
            Assert.Equal(response.Headers.GetValues("X-Request-Id").Single(), problem["requestId"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task DatabaseRejectsAnOrphanEvenWhenTheApiIsBypassed()
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDb>();
        db.Requests.Add(new AccessRequest { AppId = 999, Requester = "alex" });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(787, Assert.IsType<SqliteException>(error.InnerException).SqliteExtendedErrorCode);
        Assert.Equal(0, await db.Requests.CountAsync());
    }

    [Fact]
    public async Task ApprovalLosingAConcurrentDecisionCannotOverwriteIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Directory.Respond = async (_, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct);
            return HttpStatusCode.NoContent;
        };

        var id = await Create();
        var approval = Decide(id, "approved");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var rejection = await Decide(id, "rejected");
            Assert.Equal(HttpStatusCode.OK, rejection.StatusCode);
        }
        finally
        {
            release.TrySetResult();
        }

        using var conflict = await approval;
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("rejected", await Status(id));
    }

    [Fact]
    public async Task DirectoryFailureIsCorrelatedAndRetryCanApplyTheDecision()
    {
        var id = await Create();
        host.Directory.Respond = (_, _) => Task.FromResult(HttpStatusCode.ServiceUnavailable);
        using var failure = await Decide(id, "approved");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        var problem = (await failure.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("Directory unavailable", problem["title"]!.GetValue<string>());
        Assert.Equal(failure.Headers.GetValues("X-Request-Id").Single(), problem["requestId"]!.GetValue<string>());
        Assert.Equal("pending", await Status(id));

        host.Directory.Respond = (_, _) => Task.FromResult(HttpStatusCode.NoContent);
        using var success = await Decide(id, "approved");
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal("approved", await Status(id));
    }

    [Fact]
    public async Task ADirectoryMissLeavesTheRequestPending()
    {
        var id = await Create();
        host.Directory.Respond = (_, _) => Task.FromResult(HttpStatusCode.NotFound);
        using var failure = await Decide(id, "approved");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failure.StatusCode);
        Assert.Equal("pending", await Status(id));
    }

    private async Task<int> Create()
    {
        using var response = await client.PostAsJsonAsync("/requests", new { appId = 1, requester = "alex" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(1, body["appId"]!.GetValue<int>());
        Assert.Equal("alex", body["requester"]!.GetValue<string>());
        Assert.Equal("pending", body["status"]!.GetValue<string>());
        var id = body["id"]!.GetValue<int>();
        Assert.EndsWith($"/requests/{id}", response.Headers.Location!.ToString());
        return id;
    }

    private Task<HttpResponseMessage> Decide(int id, string status) =>
        client.PostAsJsonAsync($"/requests/{id}/decision", new { status });

    private async Task<string> Status(int id) =>
        (await client.GetFromJsonAsync<JsonObject>($"/requests/{id}"))!["status"]!.GetValue<string>();

    private sealed class PortalHost(string path) : WebApplicationFactory<Program>
    {
        public DirectoryFixture Directory { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Portal", $"Data Source={path};Foreign Keys=True;Pooling=False");
            builder.ConfigureServices(services => services.AddHttpClient("DirectoryClient")
                .ConfigurePrimaryHttpMessageHandler(() => Directory));
        }
    }

    private sealed class DirectoryFixture : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpStatusCode>> Respond { get; set; } =
            (_, _) => Task.FromResult(HttpStatusCode.NoContent);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/people/alex", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(await Respond(request, ct));
        }
    }
}
