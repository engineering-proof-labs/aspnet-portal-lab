using Microsoft.EntityFrameworkCore;

namespace Portal.Api;

public sealed class PortalDb(DbContextOptions<PortalDb> options) : DbContext(options)
{
    public DbSet<CatalogApp> Catalog => Set<CatalogApp>();
    public DbSet<AccessRequest> Requests => Set<AccessRequest>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var catalog = model.Entity<CatalogApp>();
        catalog.Property(app => app.Name).IsRequired();
        catalog.HasData(new CatalogApp(1, "Finance Console"), new CatalogApp(2, "Support Desk"));

        var requests = model.Entity<AccessRequest>();
        requests.Property(request => request.Requester).IsRequired();
        requests.Property(request => request.Status).HasConversion<string>().IsConcurrencyToken();
        requests.HasOne<CatalogApp>().WithMany().HasForeignKey(request => request.AppId)
            .OnDelete(DeleteBehavior.Restrict);
        requests.HasIndex(request => new { request.Status, request.Id });
        requests.ToTable(table => table.HasCheckConstraint("CK_Requests_Status",
            "Status IN ('Pending', 'Approved', 'Rejected')"));
    }
}

public sealed record CatalogApp(int Id, string Name);

public sealed class AccessRequest
{
    public int Id { get; set; }
    public int AppId { get; init; }
    public required string Requester { get; init; }
    public RequestStatus Status { get; private set; }

    // There is only one transition per request. The stored state is also the concurrency token.
    public bool TryDecide(RequestStatus decision)
    {
        if (Status != RequestStatus.Pending || decision is not (RequestStatus.Approved or RequestStatus.Rejected))
            return false;

        Status = decision;
        return true;
    }
}

public enum RequestStatus
{
    Pending,
    Approved,
    Rejected
}
