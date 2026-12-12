# ASP.NET Portal Support Lab

A small ASP.NET Core API for tracking access requests to fictional corporate applications. An operator can approve or reject a pending request. Approval checks a separate directory over HTTP. The support exercise follows a failed approval from the HTTP response to the matching application log and verifies that the request remains pending until a successful retry.

## Run and verify

Use the .NET 10 SDK (tested with 10.0.301) and PowerShell 7.3 or later. The app uses EF Core and a local SQLite file, and restores its tools and packages from NuGet. Run from the repository root.

```powershell
dotnet build
dotnet test
pwsh -File scripts/demo.ps1
```

The demo applies the versioned migration to a new database in a temporary directory, starts the API and fictional directory on loopback, and creates a request. It makes the directory return HTTP 503, then checks the API problem response and finds the directory's status in the log using the same request ID. A read confirms the request is still pending. The script restores the fixture, repeats the approval and restarts the API. A read of the original request confirms that the decision survived. The script prints the directory containing the database and logs and stops its processes.

The regression suite applies the same migrations to fresh on-disk SQLite files. It exercises the assembled API, checks the database rejection of an invalid foreign key, and holds one approval at the directory boundary while a competing rejection commits. The late approval returns 409 and the persisted rejection wins.

## Run the API manually

In one terminal, start the fixture. The path is a switch owned by the fixture. Leave the file absent for normal operation.

```powershell
$port = 5199
$marker = Join-Path ([IO.Path]::GetTempPath()) "portal-directory-$port.offline"
dotnet run --file scripts/DirectoryFixture.cs -- --urls http://127.0.0.1:$port --failure-file $marker
```

In another terminal, migrate a local file and start the API.

```powershell
$env:ConnectionStrings__Portal = "Data Source=$(Join-Path $PWD portal.db);Foreign Keys=True"
dotnet tool restore
dotnet ef database update --project src/Portal.Api --connection $env:ConnectionStrings__Portal
dotnet run --project src/Portal.Api --no-launch-profile -- --urls http://127.0.0.1:5180
```

In a third terminal, send requests to the API.

```powershell
$base = 'http://127.0.0.1:5180'
Invoke-RestMethod "$base/apps"
$created = Invoke-RestMethod "$base/requests" -Method Post -ContentType 'application/json' `
    -Body '{"appId":1,"requester":"alex"}'
Invoke-RestMethod "$base/requests/$($created.id)"
Invoke-RestMethod "$base/requests?status=pending&limit=2"
Invoke-RestMethod "$base/requests/$($created.id)/decision" -Method Post -ContentType 'application/json' `
    -Body '{"status":"approved"}'
```

The generated OpenAPI document is available at `/openapi/v1.json`.

## HTTP contract

| Method and path | Result |
| --- | --- |
| `GET /apps` | 200 with the migration-seeded catalog, ordered by ID. |
| `POST /requests` | 201 with the request and a `Location` header. Invalid input returns 400 and an unknown app returns 404. |
| `GET /requests/{id}` | 200 with the persisted request, or 404. |
| `GET /requests` | 200 with `items` and `nextAfterId`, or 400 for invalid parameters. |
| `POST /requests/{id}/decision` | 200 with the final state. Invalid input returns 400, a missing request returns 404, a decision conflict returns 409, a directory miss returns 422, and directory failure returns 503. |

Each request has an integer `id`, foreign key `appId`, fictional `requester` and `status`. The requester is trimmed and must contain 1–80 ASCII letters, digits, hyphens or underscores. State starts at `pending` and can become `approved` or `rejected` once. Rejecting requires no directory call. The SQLite update includes the originally observed state in its predicate, so a concurrent terminal decision cannot be overwritten.

List results use ascending IDs. Pass `nextAfterId` as `afterId` with the same optional `status` filter to fetch the next page. `limit` defaults to 20 and accepts 1–50. A request can leave a filtered result set if its status changes between pages.

Errors use Problem Details. Match the `X-Request-Id` header with the problem body's `requestId` and the application log. Directory lookup has a two-second deadline. A missing requester returns 422, while a transport failure, timeout or unexpected upstream status returns 503. The lookup is read-only and happens before any database write. Review the request with GET before attempting to retry an uncertain result.

## Boundaries

This lab uses synthetic data, an unauthenticated loopback API and a local directory fixture. Approval records a decision and does not provision an account. The storage contract has been exercised with a single SQLite database file. The demo does not measure capacity, availability or performance on a hosted database.
