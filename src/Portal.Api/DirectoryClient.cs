using System.Net;

namespace Portal.Api;

internal sealed class DirectoryClient(HttpClient client)
{
    public async Task<bool> IsListed(string requester, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            $"people/{Uri.EscapeDataString(requester)}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        if (response.StatusCode == HttpStatusCode.NoContent)
            return true;

        throw new HttpRequestException("Unexpected directory status.", null, response.StatusCode);
    }
}
