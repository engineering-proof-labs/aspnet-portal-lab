using Portal.Api;

namespace Portal.Tests;

public sealed class AccessRequestTests
{
    [Theory]
    [InlineData(RequestStatus.Approved, RequestStatus.Rejected)]
    [InlineData(RequestStatus.Rejected, RequestStatus.Approved)]
    public void PendingCanBecomeTerminalOnce(RequestStatus decision, RequestStatus secondDecision)
    {
        var request = new AccessRequest { AppId = 1, Requester = "alex" };
        Assert.False(request.TryDecide(RequestStatus.Pending));
        Assert.Equal(RequestStatus.Pending, request.Status);

        Assert.True(request.TryDecide(decision));
        Assert.False(request.TryDecide(secondDecision));
        Assert.Equal(decision, request.Status);
    }
}
